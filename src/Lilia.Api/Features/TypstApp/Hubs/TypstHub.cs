using Lilia.Api.Features.TypstApp.Contracts;
using Lilia.Api.Features.TypstApp.Services;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace Lilia.Api.Features.TypstApp.Hubs;

/// <summary>
/// <c>/hubs/typst</c> (12 Dec 2026, Lilia for Typst PoC 1): edits up, pages and diagnostics down. Signed in as for
/// <c>DocumentHub</c> (the token in <c>?access_token=</c>, read for every <c>/hubs</c> path in Program.cs, development
/// sign-in included), and the person must be able to read the document to join, write it to edit, as
/// <c>BlocksController</c> checks. Mapped only with <c>Features:TypstApp</c> on; each method refuses otherwise too.
///
/// <para><b>An edit is committed to Postgres first</b> (Oussama's rule): the guarded update
/// (<see cref="TypstDocumentStore.CommitEditAsync"/>), then <c>TypstEditAck</c> with the measured <c>commitMs</c>, or
/// <c>TypstEditConflict</c> with the stored rev and source when <c>baseRev</c> was not the block's. Only after the commit
/// is the joined file rewritten and compiled (<see cref="TypstLiveWorker"/>), whose <c>TypstCompiled</c> follows.</para>
///
/// <para><b>Message size</b> (13 Dec 2026, the audit's B5): SignalR refuses a message over 32 KB by default, far below a
/// block's limit; this hub takes <see cref="MaximumReceiveMessageSize"/> (set in <c>TypstAppRegistration</c>), which
/// holds a block at <see cref="TypstDocumentStore.MaxSourceBytes"/> with room for the envelope.</para>
/// </summary>
[Authorize]
public class TypstHub : Hub
{
    /// <summary>The largest message this hub takes from a client: 256 KB.</summary>
    public const int MaximumReceiveMessageSize = 256 * 1024;

    private readonly TypstDocumentStore _store;
    private readonly TypstLiveWorker _worker;
    private readonly IConfiguration _config;
    private readonly ILogger<TypstHub> _logger;

    public TypstHub(TypstDocumentStore store, TypstLiveWorker worker, IConfiguration config, ILogger<TypstHub> logger)
    {
        _store = store;
        _worker = worker;
        _config = config;
        _logger = logger;
    }

    private string UserId()
    {
        if (!TypstAppSetting.IsOn(_config)) throw new HubException("Not found.");
        return Context.User?.FindFirst("sub")?.Value
            ?? Context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
            ?? throw new HubException("Sign in first.");
    }

    public async Task JoinTypstDocument(string docId)
    {
        var userId = UserId();
        if (!Guid.TryParse(docId, out var id) || !await _store.CanAsync(id, userId, Permissions.Read))
            throw new HubException("You cannot open this document.");
        try
        {
            await _worker.JoinAsync(id, Context.ConnectionId, userId, Context.ConnectionAborted);
        }
        catch (TypstLimitException limit)
        {
            throw new HubException($"{limit.Error.Code}: {limit.Error.Message}");
        }
    }

    public Task LeaveTypstDocument(string docId)
    {
        UserId();
        if (Guid.TryParse(docId, out var id)) _worker.Leave(id, Context.ConnectionId);
        return Task.CompletedTask;
    }

    public async Task EditTypstBlock(string docId, string blockId, int baseRev, string source, string? clientEditId)
    {
        var userId = UserId();
        if (!Guid.TryParse(docId, out var doc) || !Guid.TryParse(blockId, out var block))
            throw new HubException("Unknown document or block.");
        source ??= "";
        if (TypstDocumentStore.SourceTooLong(source))
            throw new HubException($"{TypstLimitCodes.BlockTooLong}: {TypstDocumentStore.SourceTooLongMessage}");
        if (!await _store.CanAsync(doc, userId, Permissions.Write))
            throw new HubException("You cannot edit this document.");
        if (await _store.CheckEditAsync(doc, block, source.Length) is { } limit)
            throw new HubException($"{limit.Code}: {limit.Message}");

        var commit = await _store.CommitEditAsync(doc, block, baseRev, source, userId);
        switch (commit.Outcome)
        {
            case TypstCommitOutcome.Committed:
                await Clients.Caller.SendAsync(TypstHubEvents.EditAck, new TypstEditAck(block, commit.Rev, clientEditId, commit.CommitMs));
                _worker.RequestCompile(doc, clientEditId, edited: true, userId);
                break;
            case TypstCommitOutcome.Conflict:
                await Clients.Caller.SendAsync(TypstHubEvents.EditConflict, new TypstEditConflict(block, commit.Rev, commit.Source ?? ""));
                break;
            default:
                throw new HubException("This block no longer exists.");
        }
    }

    public override Task OnDisconnectedAsync(Exception? exception)
    {
        _worker.LeaveAll(Context.ConnectionId);
        return base.OnDisconnectedAsync(exception);
    }
}
