using Lilia.Api.Features.Platform.Contracts;

namespace Lilia.Api.Features.TypstApp.Contracts;

/// <summary>
/// Lilia for Typst, proof of concept 1 (12 Dec 2026; issue oudinia/lilia-app#4, design
/// lilia-docs/reports/2026-12-12-typst-architecture-v2.md). Everything of the slice exists only with
/// <c>Features:TypstApp</c> on: the REST routes (a <see cref="FeatureGateAttribute"/> controller), the hub
/// <c>/hubs/typst</c> (mapped only then) and each hub method (refuses otherwise). On for the test copy, off in production.
/// </summary>
public static class TypstAppSetting
{
    public const string Name = "Features:TypstApp";
    public static bool IsOn(IConfiguration config) => FeatureGateAttribute.IsOn(config, Name);
}

// ---- REST (api/typst/documents) -------------------------------------------------------------------------------

public sealed record CreateTypstDocumentRequest(string? Title);

public sealed record TypstDocumentCreated(Guid Id);

public sealed record TypstDocumentListItem(Guid Id, string Title, DateTime UpdatedAt);

/// <summary>A block as the editor holds it. <c>sortKey</c> orders the blocks (byte order); the list comes ordered.</summary>
public sealed record TypstBlockDto(Guid Id, string Kind, string Source, int Rev, string SortKey);

/// <summary>
/// The answer to an add (<c>POST …/blocks</c>) or a move (14 Dec 2026, review of web #835): the block as stored (the
/// fields of <see cref="TypstBlockDto"/>), plus the document's <c>structureRev</c> and <c>order</c> after the change,
/// the same values as the <c>TypstStructureChanged</c> the hub sends for it. The tab that made the change applies its
/// answer like that event, so an answer that arrives before its own echo (or after newer events) is never guessed:
/// ignored when <c>structureRev</c> is not above the revision the tab holds. A move that changed nothing answers the
/// current revision and order (nothing bumped, no event).
/// </summary>
public sealed record TypstBlockPlaced(Guid Id, string Kind, string Source, int Rev, string SortKey, int StructureRev, IReadOnlyList<Guid> Order)
{
    public static TypstBlockPlaced From(TypstBlockDto b, int structureRev, IReadOnlyList<Guid> order) =>
        new(b.Id, b.Kind, b.Source, b.Rev, b.SortKey, structureRev, order);
}

/// <summary>
/// The answer to a delete (14 Dec 2026, review of web #835; 204 with no body before): the document's
/// <c>structureRev</c> and <c>order</c> after it, as the hub's <c>TypstStructureChanged</c> for it.
/// </summary>
public sealed record TypstBlockDeleted(int StructureRev, IReadOnlyList<Guid> Order);

public sealed record TypstDocumentDto(Guid Id, string Title, IReadOnlyList<TypstBlockDto> Blocks, int StructureRev = 0);

/// <summary>
/// <c>PATCH api/typst/documents/{id}</c> (13 Dec 2026): the new title, 1 to <see cref="MaxTitleLength"/> characters once
/// trimmed. Edit rights. Answers the document's <see cref="TypstDocumentListItem"/>.
/// </summary>
public sealed record RenameTypstDocumentRequest(string? Title)
{
    public const int MaxTitleLength = 255;
}

/// <summary><c>afterBlockId</c> null or absent: the block goes first. <c>kind</c> absent: paragraph.</summary>
public sealed record CreateTypstBlockRequest(Guid? AfterBlockId, string? Kind, string? Source);

/// <summary>Move a block after <c>AfterBlockId</c>; null puts it first (13 Dec 2026).</summary>
public sealed record MoveTypstBlockRequest(Guid? AfterBlockId);

// ---- Hub (/hubs/typst), server to client ----------------------------------------------------------------------

/// <summary>The edit is in Postgres at <c>rev</c>. <c>commitMs</c>: the guarded update's time, measured on the server.</summary>
public sealed record TypstEditAck(Guid BlockId, int Rev, string? ClientEditId, double CommitMs);

/// <summary>The edit's <c>baseRev</c> was not the block's rev: nothing was written; this is the block as stored.</summary>
public sealed record TypstEditConflict(Guid BlockId, int Rev, string Source);

/// <summary>One SVG page. <c>index</c> counts from 0; <c>hash</c> changes when the page does.</summary>
public sealed record TypstPage(int Index, string Hash, string Svg);

/// <summary>
/// A compiler message placed on its block: <c>line</c> and <c>column</c> count from 1 within the block's source.
/// <c>blockId</c> is null for a message outside every block (the document's setup, or a message with no place).
/// <c>severity</c>: "error" or "warning".
/// </summary>
public sealed record TypstDiagnostic(Guid? BlockId, int Line, int Column, string Severity, string Message);

/// <summary>
/// The result of a compile. <c>pages</c> holds only the pages whose hash changed since the last
/// <c>TypstCompiled</c> this connection received (all of them on joining); <c>pageCount</c> is the document's page
/// count, so the browser drops pages at <c>index &gt;= pageCount</c>. On an error Typst writes no pages: the last good
/// ones stay and the diagnostics say why. <c>clientEditId</c>: the newest edit this compile includes, null when
/// none (joining, a block added or removed). <c>compileMs</c>: from writing <c>main.typ</c> to having the new pages.
/// </summary>
public sealed record TypstCompiled(
    Guid DocId,
    string? ClientEditId,
    double CompileMs,
    int PageCount,
    IReadOnlyList<TypstPage> Pages,
    IReadOnlyList<TypstDiagnostic> Diagnostics);

/// <summary>
/// A block was added, moved or deleted (13 Dec 2026, review of #829: another open tab kept its old block list until it
/// was reloaded). Sent to every connection that joined the document (<c>JoinTypstDocument</c>), the one whose tab made
/// the change included, after the change is committed.
/// <list type="bullet">
/// <item><c>structureRev</c>: the document's structure revision after the change (<c>GET</c> gives the current one as
/// <c>structureRev</c>). Each add, move or delete adds one; an event at or below the revision a tab holds is old news.</item>
/// <item><c>change</c>: "added", "moved" or "deleted"; <c>blockId</c>: the block it concerns.</item>
/// <item><c>block</c>: that block as stored (source, rev, new sortKey) for "added" and "moved"; null for "deleted".</item>
/// <item><c>order</c>: the id of every block of the document, in order, after the change: the truth for the list.</item>
/// <item><c>rekeyed</c>: other blocks got new sort keys too (a tie or a key too long was met); <c>sortKey</c>s a tab
/// holds are then stale. Order by <c>order</c>, never by a held <c>sortKey</c>.</item>
/// </list>
/// </summary>
public sealed record TypstStructureChanged(
    Guid DocId,
    int StructureRev,
    string Change,
    Guid BlockId,
    TypstBlockDto? Block,
    IReadOnlyList<Guid> Order,
    bool Rekeyed);

/// <summary>The hub's server-to-client method names.</summary>
public static class TypstHubEvents
{
    public const string EditAck = "TypstEditAck";
    public const string EditConflict = "TypstEditConflict";
    public const string Compiled = "TypstCompiled";
    public const string StructureChanged = "TypstStructureChanged";
}
