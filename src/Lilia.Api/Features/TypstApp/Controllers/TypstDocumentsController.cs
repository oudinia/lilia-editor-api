using System.Text;
using Lilia.Api.Features.Platform.Contracts;
using Lilia.Api.Features.TypstApp.Contracts;
using Lilia.Api.Features.TypstApp.Services;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lilia.Api.Features.TypstApp.Controllers;

/// <summary>
/// <c>api/typst/documents</c> (12 Dec 2026, Lilia for Typst PoC 1; the contract: oudinia/lilia-app#4). Exists only with
/// <c>Features:TypstApp</c> on (404 otherwise, before sign-in). Rights as <c>BlocksController</c>: the owner or a
/// collaborator (or the document's team), read to see, write to change; a LaTeX document is "not found" here.
/// </summary>
[ApiController]
[Route("api/typst/documents")]
[Authorize]
[FeatureGate(TypstAppSetting.Name)]
public sealed class TypstDocumentsController : ControllerBase
{
    private readonly TypstDocumentStore _store;
    private readonly TypstLiveWorker _worker;
    private readonly TypstSandbox _sandbox;
    private readonly IAuditService _audit;

    public TypstDocumentsController(TypstDocumentStore store, TypstLiveWorker worker, TypstSandbox sandbox, IAuditService audit)
    {
        _store = store;
        _worker = worker;
        _sandbox = sandbox;
        _audit = audit;
    }

    private string? UserId() => User.FindFirst("sub")?.Value
        ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    [HttpPost]
    public async Task<ActionResult<TypstDocumentCreated>> Create([FromBody] CreateTypstDocumentRequest? body, CancellationToken ct)
    {
        if (UserId() is not { } userId) return Unauthorized();
        if (await _store.CheckNewDocumentAsync(userId, ct) is { } limit) return Limit(limit);
        var id = await _store.CreateAsync(userId, body?.Title, Lilia.Api.Services.TypstCompileService.ExpectedVersion, ct);
        return CreatedAtAction(nameof(Get), new { id }, new TypstDocumentCreated(id));
    }

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TypstDocumentListItem>>> List(CancellationToken ct)
    {
        if (UserId() is not { } userId) return Unauthorized();
        return Ok(await _store.ListAsync(userId, ct));
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<TypstDocumentDto>> Get(Guid id, CancellationToken ct)
    {
        if (await Denied(id, Permissions.Read, ct) is { } no) return no;
        return await _store.GetAsync(id, ct) is { } doc ? Ok(doc) : NotFound();
    }

    /// <summary>
    /// Renames the document (13 Dec 2026, Typst beta P2): <c>{"title": "…"}</c>, trimmed, 1 to 255 characters. Edit
    /// rights (the owner or an editor). 200 with <c>{id, title, updatedAt}</c>; 400 for an empty or too long title.
    /// </summary>
    [HttpPatch("{id:guid}")]
    public async Task<ActionResult<TypstDocumentListItem>> Rename(Guid id, [FromBody] RenameTypstDocumentRequest? body, CancellationToken ct)
    {
        if (await Denied(id, Permissions.Write, ct) is { } no) return no;
        var title = body?.Title?.Replace('\n', ' ').Replace('\r', ' ').Trim() ?? "";
        if (title.Length == 0) return BadRequest(new { error = "title is required" });
        if (title.Length > RenameTypstDocumentRequest.MaxTitleLength)
            return BadRequest(new { error = $"a title holds at most {RenameTypstDocumentRequest.MaxTitleLength} characters" });
        return await _store.RenameAsync(id, title, ct) is { } renamed ? Ok(renamed) : NotFound();
    }

    /// <summary>
    /// Puts the document in the Trash (13 Dec 2026, Typst beta P2), as <c>DELETE /api/documents/{id}</c> does a LaTeX one:
    /// restorable for 30 days from the Trash. The owner only (403 for a collaborator). 204.
    /// </summary>
    [HttpDelete("{id:guid}")]
    public async Task<ActionResult> Delete(Guid id, CancellationToken ct)
    {
        if (await Denied(id, Permissions.Read, ct) is { } no) return no;
        if (!await _store.IsOwnerAsync(id, UserId()!, ct)) return Forbid();
        if (!await _store.TrashAsync(id, UserId()!, ct)) return NotFound();
        await _audit.LogAsync("document.delete", "Document", id.ToString(), new { app = DocumentApps.Typst });
        return NoContent();
    }

    [HttpPost("{id:guid}/blocks")]
    public async Task<ActionResult<TypstBlockPlaced>> AddBlock(Guid id, [FromBody] CreateTypstBlockRequest body, CancellationToken ct)
    {
        if (await Denied(id, Permissions.Write, ct) is { } no) return no;
        var kind = string.IsNullOrWhiteSpace(body.Kind) ? "paragraph" : body.Kind.Trim();
        if (!TypstDocumentStore.Kinds.Contains(kind))
            return BadRequest(new { error = $"kind must be one of: {string.Join(", ", TypstDocumentStore.Kinds)}" });
        var source = body.Source ?? "";
        if (TypstDocumentStore.SourceTooLong(source))
            return BadRequest(new { code = TypstLimitCodes.BlockTooLong, error = TypstDocumentStore.SourceTooLongMessage, limit = TypstDocumentStore.MaxSourceLength });
        if (await _store.CheckNewBlockAsync(id, source.Length, ct) is { } limit) return Limit(limit);
        var block = await _store.AddBlockAsync(id, body.AfterBlockId, kind, source, UserId()!, ct);
        if (block is null) return NotFound(new { error = "afterBlockId is not a block of this document" });
        _worker.RequestCompile(id, null);
        await AnnounceAsync(block);
        return Ok(Placed(block));
    }

    /// <summary>The block after <c>afterBlockId</c> (null: first), its Typst unchanged (13 Dec 2026, blocks reordered).</summary>
    [HttpPost("{id:guid}/blocks/{blockId:guid}/move")]
    public async Task<ActionResult<TypstBlockPlaced>> MoveBlock(Guid id, Guid blockId, [FromBody] MoveTypstBlockRequest body, CancellationToken ct)
    {
        if (await Denied(id, Permissions.Write, ct) is { } no) return no;
        if (body.AfterBlockId == blockId) return BadRequest(new { error = "a block can't go after itself" });
        var block = await _store.MoveBlockAsync(id, blockId, body.AfterBlockId, ct);
        if (block is null) return NotFound(new { error = "the block or afterBlockId is not a block of this document" });
        // Already there: nothing changed, nothing to announce; the answer still says the current revision and order.
        if (_store.LastStructureChange is null) return Ok(Placed(block));
        _worker.RequestCompile(id, null);
        await AnnounceAsync(block);
        return Ok(Placed(block));
    }

    /// <summary>
    /// 200 with the structure after the delete (14 Dec 2026; 204 before): the web's <c>deleteBlock</c> checks only
    /// <c>response.ok</c> and reads no body, so a body changes nothing for a tab that ignores it.
    /// </summary>
    [HttpDelete("{id:guid}/blocks/{blockId:guid}")]
    public async Task<ActionResult<TypstBlockDeleted>> DeleteBlock(Guid id, Guid blockId, CancellationToken ct)
    {
        if (await Denied(id, Permissions.Write, ct) is { } no) return no;
        if (!await _store.DeleteBlockAsync(id, blockId, ct)) return NotFound();
        _worker.RequestCompile(id, null);
        await AnnounceAsync(null);
        var s = _store.Structure!;
        return Ok(new TypstBlockDeleted(s.StructureRev, s.Order));
    }

    /// <summary>
    /// The PDF: a one-off <c>typst compile</c> of the joined file, in the same sandbox and with the same Typst as the preview.
    /// Only the download button asks for it (the live preview comes over the hub), so it is always an export: one wallet
    /// (the owner, 15 Dec 2026) charges it as a PDF export at the plan's price, not again for the same text within a day
    /// (the joined file's hash is its version), and gives it back when no PDF comes out.
    /// </summary>
    [HttpGet("{id:guid}/pdf")]
    public async Task<ActionResult> Pdf(Guid id, CancellationToken ct)
    {
        Lilia.Api.Features.Steps.Activity.WebActivityMiddleware.Name(HttpContext, "export typst pdf");
        if (await Denied(id, Permissions.Read, ct) is { } no) return no;
        if (await _store.JoinAsync(id, ct) is not { } joined) return NotFound();
        var userId = UserId();
        var version = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(joined.Map.Text)));
        var (refusal, charge) = await ExportCharging.BeginAsync(HttpContext, userId, "export.pdf",
            CreditWallet.ReuseKey(id, version, "export.pdf"));
        if (refusal is not null) return (ActionResult)refusal;
        TypstOnceResult result;
        try
        {
            result = await _sandbox.CompileOnceAsync(joined.Map.Text, "pdf", TimeSpan.FromSeconds(60), ct);
        }
        catch
        {
            await ExportCharging.EndAsync(HttpContext, userId, charge, given: false);
            throw;
        }
        await ExportCharging.EndAsync(HttpContext, userId, charge, given: result.Output is not null);
        if (result.Code == TypstLimitCodes.CapUnavailable)
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new { code = result.Code, error = result.Failure });
        if (result.Output is null)
            return UnprocessableEntity(new
            {
                code = result.Code,
                error = result.Failure,
                diagnostics = TypstWatchOutput.Place(result.Diagnostics, joined.Map),
            });
        return File(result.Output, "application/pdf", FileName(joined.Title, "pdf"));
    }

    /// <summary>The joined <c>.typ</c>: the setup and every block, in order, one empty line between blocks.</summary>
    [HttpGet("{id:guid}/typ")]
    public async Task<ActionResult> Typ(Guid id, CancellationToken ct)
    {
        // The Typst source: a download with no price in the plans (like LML), named for the [Activity] line only.
        Lilia.Api.Features.Steps.Activity.WebActivityMiddleware.Name(HttpContext, "export typst typ");
        if (await Denied(id, Permissions.Read, ct) is { } no) return no;
        if (await _store.JoinAsync(id, ct) is not { } joined) return NotFound();
        return File(new UTF8Encoding(false).GetBytes(joined.Map.Text), "text/plain; charset=utf-8", FileName(joined.Title, "typ"));
    }

    /// <summary>A Beta limit (13 Dec 2026): 422 with its code, the sentence to show and the limit.</summary>
    private UnprocessableEntityObjectResult Limit(TypstLimitError limit) =>
        UnprocessableEntity(new { code = limit.Code, error = limit.Message, limit = limit.Limit });

    /// <summary>401 without a user, 404 for no such Typst document, 403 without the right; null when allowed.</summary>
    private async Task<ActionResult?> Denied(Guid id, string permission, CancellationToken ct)
    {
        if (UserId() is not { } userId) return Unauthorized();
        if (!await _store.IsTypstAsync(id, ct)) return NotFound();
        return await _store.CanAsync(id, userId, permission, ct) ? null : Forbid();
    }

    private static string FileName(string title, string ext)
    {
        var safe = new string(title.Select(c => char.IsLetterOrDigit(c) || c is ' ' or '-' or '_' ? c : '_').ToArray()).Trim();
        return $"{(safe.Length == 0 ? "document" : safe[..Math.Min(safe.Length, 80)])}.{ext}";
    }

    /// <summary>An add's or a move's answer: the block, and the structure revision and order it left (<see cref="TypstDocumentStore.Structure"/>).</summary>
    private TypstBlockPlaced Placed(TypstBlockDto block) =>
        TypstBlockPlaced.From(block, _store.Structure!.StructureRev, _store.Structure.Order);

    /// <summary>
    /// The add, move or delete just committed, to the document's viewers on the hub (13 Dec 2026, review of #829: another
    /// open tab kept its old list until reloaded). <paramref name="block"/>: the added or moved block; null for a delete.
    /// </summary>
    private Task AnnounceAsync(TypstBlockDto? block) =>
        _store.LastStructureChange is { } c
            ? _worker.SendToViewersAsync(c.DocId, TypstHubEvents.StructureChanged,
                new TypstStructureChanged(c.DocId, c.StructureRev, c.Change, c.BlockId, block, c.Order, c.Rekeyed))
            : Task.CompletedTask;
}
