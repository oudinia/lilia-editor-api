using System.Runtime.CompilerServices;
using Lilia.Core.Entities;
using Lilia.Api.Hubs;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Lilia.Api.Services;

/// <summary>
/// Every save that changes a document's blocks or title tells the editors that have it open
/// (1 Dec 2026, the owner: "We must keep fixing this type of error. This is critical.").
///
/// <para>Before, an open editor heard about a change only from the apps over MCP and the bulk PDF
/// import (<c>DocumentChangedExternally</c> on the document's room); Ask Lilia's writes, another tab,
/// another person, a version restored elsewhere, Studio's cards or the table tool changed the document
/// on the server while the editor went on showing the old one until a reload, a return to the tab, or
/// its own next save (a 409, then a merge). Rather than one call per writer, the database says it:
/// a save that adds, changes or removes a block, or moves a document's version or title, sends
/// <c>DocumentChangedExternally</c> after it lands, once per document.</para>
///
/// <para>The tab that made the change says so (<see cref="OriginHeader"/>) and ignores its own
/// message. The MCP tools send their own, richer one (the app's name, Undo), and so does the bulk
/// import, which runs outside a request: neither is sent twice. A failure to send never fails the save.</para>
/// </summary>
public sealed class DocumentChangeNotifier(
    IHttpContextAccessor http,
    IHubContext<DocumentHub> hub,
    ILogger<DocumentChangeNotifier> logger) : SaveChangesInterceptor
{
    /// <summary>The editor tab a request comes from (the web sends its tab id on every API call).</summary>
    public const string OriginHeader = "X-Lilia-Tab";
    public const string Message = "DocumentChangedExternally";

    // The documents each context's save in progress changes, kept until it has landed.
    private readonly ConditionalWeakTable<DbContext, HashSet<Guid>> _pending = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Collect(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        Collect(eventData.Context);
        return ValueTask.FromResult(result);
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        _ = PublishAsync(eventData.Context);
        return result;
    }

    public override async ValueTask<int> SavedChangesAsync(
        SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await PublishAsync(eventData.Context);
        return result;
    }

    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        if (eventData.Context is not null) _pending.Remove(eventData.Context);
    }

    public override Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        if (eventData.Context is not null) _pending.Remove(eventData.Context);
        return Task.CompletedTask;
    }

    /// <summary>The documents a save changes: a block added, changed or removed; a version or title moved.</summary>
    public static HashSet<Guid> ChangedDocuments(DbContext context)
    {
        var ids = new HashSet<Guid>();
        foreach (var e in context.ChangeTracker.Entries<Block>())
        {
            if (e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                ids.Add(e.Entity.DocumentId);
        }
        foreach (var e in context.ChangeTracker.Entries<Document>())
        {
            if (e.State != EntityState.Modified) continue;
            if (e.Property(d => d.Version).IsModified || e.Property(d => d.Title).IsModified) ids.Add(e.Entity.Id);
        }
        return ids;
    }

    private void Collect(DbContext? context)
    {
        if (context is null || !Applies(http.HttpContext)) return;
        var ids = ChangedDocuments(context);
        if (ids.Count == 0) return;
        var pending = _pending.GetOrCreateValue(context);
        lock (pending) pending.UnionWith(ids);
    }

    /// <summary>
    /// Inside a request, except the MCP endpoint (its tools send their own message, with the app's name
    /// and Undo). Outside a request (the bulk import, background jobs) the writer sends its own or none.
    /// </summary>
    public static bool Applies(HttpContext? context) =>
        context is not null && !context.Request.Path.StartsWithSegments("/api/mcp");

    private async Task PublishAsync(DbContext? context)
    {
        if (context is null || !_pending.TryGetValue(context, out var pending)) return;
        _pending.Remove(context);
        Guid[] ids;
        lock (pending) ids = pending.ToArray();
        if (ids.Length == 0) return;

        var request = http.HttpContext;
        var payload = Payload(request);
        foreach (var id in ids)
        {
            try
            {
                await hub.Clients.Group($"doc-{id}").SendAsync(Message, payload);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Live] could not tell the editors of {DocId} about a change", id);
            }
        }
    }

    /// <summary>What the editors are told: who changed it (Ask Lilia, or a person), and from which tab.</summary>
    public static object Payload(HttpContext? request)
    {
        var path = request?.Request.Path.Value ?? "";
        var ask = path.StartsWith("/api/ai", StringComparison.OrdinalIgnoreCase);
        var user = request?.User;
        var by = user?.FindFirst("sub")?.Value ?? user?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var name = user?.FindFirst("name")?.Value ?? user?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value;
        var origin = request?.Request.Headers[OriginHeader].ToString();
        return new
        {
            source = ask ? "ask" : "editor",
            app = ask ? "Ask Lilia" : (name ?? ""),
            tool = "",
            blockIds = Array.Empty<string>(),
            undoVersionId = (Guid?)null,
            at = DateTime.UtcNow,
            origin = string.IsNullOrEmpty(origin) ? null : origin,
            by,
        };
    }
}
