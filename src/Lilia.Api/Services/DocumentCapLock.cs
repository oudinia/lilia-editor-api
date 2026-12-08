using System.Text.Json;
using Lilia.Api.Mcp;
using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Engines;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Services;

/// <summary>
/// A document over one of its owner's per-document caps (the owner, 7–8 Dec 2026, launch-bot #312: "We can import, we
/// can show, but we cannot let the person edit everything… watermark and lock, not refusal"). An import over Free's 30
/// blocks, 5 equations or 3 figures and tables is kept whole; then, while it is over any of them:
///
/// <list type="bullet">
/// <item>it reads in full in the editor and every compile of it carries <see cref="WatermarkText"/>;</item>
/// <item>editing, adding and reordering blocks, the check and the clean exports (LaTeX, Word, zip, HTML, Markdown, LML,
/// EPUB, Typst, Overleaf) are refused as plan limits (402 <c>PLAN_DOCUMENT_CAP</c>), naming the cap; the PDF export works,
/// watermarked;</item>
/// <item>removing blocks works, in the editor and with the connector's <c>remove_block</c>; once it is within every cap
/// it is an ordinary document again.</item>
/// </list>
///
/// <para>Nothing is stored: the state is the connector's own rule (<see cref="ConnectorCredits.CapExceeded"/> over
/// <see cref="ConnectorCredits.TypesAsync"/>) on the blocks as they are, under the owner's plan, so a removal or a
/// change of plan takes effect on the next request. The plans' rules apply only with <c>Connector:MonthlyCredits</c>
/// and <c>Entitlements:Enforce</c> on; staff, Pro and Beta have no caps, so their documents never lock. One owner and
/// plan read and one projection of the block types per check, and only for an owner whose plan has caps.</para>
///
/// <para><b>Only new documents</b> (the owner, 8 Dec 2026, on decision 1 of API #784: "Only new imports"). A document
/// created before <c>Connector:CapLockSince</c> (UTC, <see cref="DefaultSince"/> by default: everything that existed when
/// this reached production) is never locked or watermarked, whatever it holds, and its saves are never refused for the
/// caps. Lilia's own documents (playground, templates, help, opened examples) neither. For a newer document:</para>
/// <list type="bullet">
/// <item>made over a cap by an import (finalize writes its blocks directly): cap-locked as above;</item>
/// <item>edited (a block service, Studio or version write: the editor's saves, Ask Lilia, the connector): a change that
/// would take it from within every cap to over one is refused before it is saved (<see cref="EnsureChangeWithinCapsAsync"/>,
/// <see cref="DocumentCapPassedException"/>), so editing never makes a locked document.</item>
/// </list>
/// </summary>
public sealed class DocumentCapLock(LiliaDbContext db, ConnectorAllowance? allowance = null, IConfiguration? config = null) : IDocumentWatermark
{
    /// <summary>The setting: documents created from this moment (UTC) are subject to the caps.</summary>
    public const string SinceKey = "Connector:CapLockSince";

    /// <summary>The cutoff when the setting is absent: the day the cap lock for new documents reached production.</summary>
    public static readonly DateTime DefaultSince = new(2026, 12, 9, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>Documents created before this are exempt from the per-document caps.</summary>
    public DateTime Since => config?[SinceKey] is { Length: > 0 } text
        && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out var at)
        ? at : DefaultSince;

    /// <summary>Whether the caps apply to a document: made since the cutoff, and the author's own.</summary>
    public bool Applies(DateTime createdAt, bool lilias) => !lilias && DateTime.SpecifyKind(createdAt, DateTimeKind.Utc) >= Since;

    private static bool Lilias(Document d) => d.IsPlayground || d.IsTemplate || d.IsHelpContent || d.ExampleSlug != null;

    /// <summary>The owner and whether the caps apply, for one document; null when it is gone or exempt.</summary>
    private async Task<string?> SubjectOwnerAsync(Guid documentId, CancellationToken ct)
    {
        var doc = await db.Documents.AsNoTracking().Where(d => d.Id == documentId)
            .Select(d => new { d.OwnerId, d.CreatedAt, Lilias = d.IsPlayground || d.IsTemplate || d.IsHelpContent || d.ExampleSlug != null })
            .FirstOrDefaultAsync(ct);
        return doc is not null && Applies(doc.CreatedAt, doc.Lilias) ? doc.OwnerId : null;
    }

    /// <summary>The watermark's text, diagonal and light grey on every page (the owner's words, 8 Dec 2026).</summary>
    public const string WatermarkText = "Lilia Free preview: over the free plan's limits";

    /// <summary>What a locked document refuses: the verb its message uses.</summary>
    public enum Refused { Edit, Check, Export }

    /// <summary>The document's cap lock, or null when it is within its owner's caps (or they have none, or it is gone).</summary>
    public async Task<CapLockDto?> OfAsync(Guid documentId, CancellationToken ct = default)
    {
        if (allowance is null) return null;
        if (await SubjectOwnerAsync(documentId, ct) is not { } ownerId || await RulesAsync(ownerId, ct) is not { } rules) return null;
        return Of(rules, await ConnectorCredits.TypesAsync(db, documentId, ct));
    }

    /// <summary>The cap lock of a document loaded with its blocks (the editor's document read).</summary>
    public async Task<CapLockDto?> OfAsync(Document document, CancellationToken ct = default) =>
        Applies(document.CreatedAt, Lilias(document)) && await RulesAsync(document.OwnerId, ct) is { } rules
            ? Of(rules, ConnectorCredits.TypesOf(document.Blocks.Select(b => (b.Type, b.Content))))
            : null;

    /// <summary>
    /// The cap locks of a page of documents (the documents list): the owners' plans read once each, and the block types
    /// of the documents whose owner has caps in one query.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, CapLockDto>> OfManyAsync(IEnumerable<Document> documents, CancellationToken ct = default)
    {
        var result = new Dictionary<Guid, CapLockDto>();
        if (allowance is null) return result;
        var capped = new Dictionary<Guid, ConnectorCredits.Rules>();
        foreach (var owner in documents.Where(d => Applies(d.CreatedAt, Lilias(d))).GroupBy(d => d.OwnerId))
            if (await RulesAsync(owner.Key, ct) is { } rules)
                foreach (var d in owner) capped[d.Id] = rules;
        if (capped.Count == 0) return result;
        var ids = capped.Keys.ToList();
        var blocks = await db.Blocks.AsNoTracking().Where(b => ids.Contains(b.DocumentId))
            .Select(b => new { b.DocumentId, b.Type, b.Content }).ToListAsync(ct);
        foreach (var doc in blocks.GroupBy(b => b.DocumentId))
            if (Of(capped[doc.Key], ConnectorCredits.TypesOf(doc.Select(b => (b.Type, b.Content)))) is { } locked)
                result[doc.Key] = locked;
        return result;
    }

    /// <summary>
    /// Refuses a change that would take a document from within every cap to over one (8 Dec 2026, "only new imports":
    /// an edit never makes a locked document). Call it just before the write is saved: the document as it will be is the
    /// stored blocks, with this context's pending block changes applied (added, changed, removed) and the types in
    /// <paramref name="retype"/> (the conversions written with SQL), plus <paramref name="added"/> (a block about to be
    /// added outside the context, checked before the room for it is made). Nothing for an exempt document, an owner without
    /// caps, or a document already over one (a cap-locked import: its own rules apply, and removals must pass).
    /// Throws <see cref="DocumentCapPassedException"/>: 402 <c>PLAN_DOCUMENT_CAP</c>, nothing saved.
    /// </summary>
    public async Task EnsureChangeWithinCapsAsync(Guid documentId, IReadOnlyDictionary<Guid, string>? retype = null,
        IEnumerable<(string Type, JsonDocument Content)>? added = null, CancellationToken ct = default)
    {
        if (allowance is null) return;
        if (await SubjectOwnerAsync(documentId, ct) is not { } ownerId || await RulesAsync(ownerId, ct) is not { } rules) return;
        var stored = await db.Blocks.AsNoTracking().Where(b => b.DocumentId == documentId)
            .Select(b => new { b.Id, b.Type, b.Content }).ToListAsync(ct);
        if (ConnectorCredits.CapExceeded(rules, ConnectorCredits.TypesOf(stored.Select(b => (b.Type, b.Content)))) is not null) return;

        var after = stored.ToDictionary(b => b.Id, b => (b.Type, b.Content));
        db.ChangeTracker.DetectChanges();
        var pending = db.ChangeTracker.Entries<Block>().Where(e => e.Entity.DocumentId == documentId).ToList();
        foreach (var e in pending.Where(e => e.State == EntityState.Deleted)) after.Remove(e.Entity.Id);
        foreach (var e in pending.Where(e => e.State is EntityState.Added or EntityState.Modified))
            after[e.Entity.Id] = (e.Entity.Type, e.Entity.Content);
        if (retype is not null)
            foreach (var (id, type) in retype)
                if (after.TryGetValue(id, out var b)) after[id] = (type, b.Content);
        foreach (var block in added ?? []) after[Guid.NewGuid()] = block;

        if (ConnectorCredits.CapExceeded(rules, ConnectorCredits.TypesOf(after.Values)) is { } passed)
        {
            // Nothing of this change may be saved later in the same request (Ask Lilia runs several tools on one context).
            db.ChangeTracker.Clear();
            throw new DocumentCapPassedException(rules, passed);
        }
    }

    /// <summary>
    /// The editor's refusal of a change past a cap: "The free plan allows 5 equations per document; this change would
    /// make 6. Lilia Pro has no per-document limits."
    /// </summary>
    public static string PassedMessage(ConnectorCredits.Rules rules, ConnectorCredits.PassedCap cap) =>
        $"{(rules.Slug == "free" ? "The free plan" : "Your plan")} allows {cap.Cap} {cap.What} per document; this change would make {cap.Count}. " +
        "Lilia Pro has no per-document limits.";

    /// <summary>Refuses with the cap's message when the document is cap-locked (402 <c>PLAN_DOCUMENT_CAP</c>).</summary>
    public async Task EnsureNotLockedAsync(Guid documentId, Refused what, CancellationToken ct = default)
    {
        if (await OfAsync(documentId, ct) is { } locked) throw new DocumentCapLockedException(locked, Message(locked, what));
    }

    /// <summary>The watermark of a cap-locked document's compiles; null for every other document.</summary>
    public async Task<string?> TextForAsync(Guid documentId, CancellationToken ct = default) =>
        await OfAsync(documentId, ct) is null ? null : WatermarkText;

    /// <summary>
    /// The editor's refusal (the owner's wording, 8 Dec 2026): "This document has 6 equations; the free plan allows 5 per
    /// document. Remove blocks to edit it again, or upgrade to Lilia Pro."
    /// </summary>
    public static string Message(CapLockDto locked, Refused what) =>
        $"{Has(locked)} " + what switch
        {
            Refused.Check => "Remove blocks to check it again, or upgrade to Lilia Pro.",
            Refused.Export => "Remove blocks to export it in this format, or upgrade to Lilia Pro. Its PDF export works, with a watermark.",
            _ => "Remove blocks to edit it again, or upgrade to Lilia Pro.",
        };

    /// <summary>
    /// The connector's refusal: the same facts, without "upgrade" (no promotion in an app's replies, the owner's rule of
    /// 7 Dec 2026, API #774); the plans page follows, as on every plan limit there.
    /// </summary>
    public static string ConnectorMessage(CapLockDto locked, Refused what) =>
        $"{Has(locked)} " + what switch
        {
            Refused.Check => "It can't be checked until blocks are removed (remove_block); its PDF export works, with a watermark.",
            Refused.Export => "This format waits until blocks are removed (remove_block); the PDF export works, with a watermark.",
            _ => "It is read-only until blocks are removed (remove_block), which still works.",
        } + $" Lilia Pro has no per-document limits. {LiliaMcpAccountTools.PricingSentence}";

    /// <summary>What the connector's import says of a document it kept over a cap.</summary>
    public static string ImportNote(CapLockDto locked) =>
        $"Imported whole, but over the free plan's per-document limits: {Has(locked)} Until blocks are removed (remove_block) " +
        "it is read-only, can't be checked or exported except as a PDF, and its PDF carries a watermark. " +
        "Lilia Pro has no per-document limits.";

    /// <summary>"This document has 6 equations; the free plan allows 5 per document."</summary>
    public static string Has(CapLockDto locked) =>
        $"This document has {locked.Count} {Counted(locked.What, locked.Count)}; the free plan allows {locked.Cap} per document.";

    private static string Counted(string what, int count) => count != 1 ? what : what switch
    {
        "blocks" => "block",
        "equations" => "equation",
        "figures and tables" => "figure or table",
        _ => what,
    };

    private async Task<ConnectorCredits.Rules?> RulesAsync(string ownerId, CancellationToken ct) =>
        allowance is not null && await allowance.RulesAsync(ownerId, ct) is { HasCaps: true } rules ? rules : null;

    private static CapLockDto? Of(ConnectorCredits.Rules rules, IReadOnlyCollection<string> types) =>
        ConnectorCredits.CapExceeded(rules, types) is { } cap ? new CapLockDto(cap.Key, cap.What, cap.Cap, cap.Count) : null;
}

/// <summary>
/// A request a cap-locked document refuses (<see cref="DocumentCapLock"/>): a plan limit, so the API answers 402
/// <c>PLAN_DOCUMENT_CAP</c> (the cap's key maps to it) with the message.
/// </summary>
public sealed class DocumentCapLockedException(CapLockDto locked, string message)
    : QuotaExceededException(locked.Key, locked.Cap, locked.Count, null, message)
{
    public CapLockDto Lock { get; } = locked;
}

/// <summary>
/// A change refused because it would take a new document past a per-document cap of its owner's plan (8 Dec 2026, "only
/// new imports"): nothing was saved. 402 <c>PLAN_DOCUMENT_CAP</c> with <see cref="Exception.Message"/>;
/// <see cref="Passed"/> is the cap, for the editor's answer and the connector's own wording.
/// </summary>
public sealed class DocumentCapPassedException(ConnectorCredits.Rules rules, ConnectorCredits.PassedCap cap)
    : QuotaExceededException(cap.Key, cap.Cap, cap.Count, null, DocumentCapLock.PassedMessage(rules, cap))
{
    public CapLockDto Passed { get; } = new(cap.Key, cap.What, cap.Cap, cap.Count);

    /// <summary>The connector's words for it (<see cref="ConnectorCredits.CapPassed"/>'s).</summary>
    public string ConnectorPassed { get; } = $"{cap.Cap} {cap.What} a document (this one would have {cap.Count})";
}
