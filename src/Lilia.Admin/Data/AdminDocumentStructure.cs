using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>The last document-level compile or check recorded for a document: kind, passed or not, and the category.</summary>
public sealed record CompileOutcome(DateTime At, string? EventType, bool Success, string? Category, string? Token);

/// <summary>Where a document came from when it was imported: how, the file's format, the importer's own score.</summary>
public sealed record DocumentOrigin(string Via, string? Format, int? ImporterScore);

/// <summary>A document's settings and structure, for its owner's page: no title and no text.</summary>
public sealed record DocumentSummary(
    Guid Id, DateTime CreatedAt, DateTime UpdatedAt, bool Deleted, bool Playground,
    string? DocumentClass, string Engine, string? PdfEngine, string Language, string PaperSize, int Columns,
    StructureCounts Counts, IReadOnlyList<StructureFlag> DocumentFlags,
    DocumentOrigin? Import, ImportReviewLink? Review, CompileOutcome? LastCompile)
{
    /// <summary>The settings in one line: <c>report · pdflatex · fr · a4</c>.</summary>
    public string Settings => string.Join(" · ", new[]
    {
        DocumentClass ?? "no class set", Engine + (PdfEngine is { } p ? $" (PDF: {p})" : ""), Language, PaperSize,
        Columns > 1 ? $"{Columns} columns" : null,
    }.Where(s => s is not null));
}

/// <summary>One document's structure page: the summary, its owner (masked) and the outline.</summary>
public sealed record DocumentStructure(DocumentSummary Summary, string OwnerId, string OwnerMasked, IReadOnlyList<OutlineBlock> Outline);

/// <summary>
/// The structure of each document a person created (3 Dec 2026, the owner: "an admin page or section for the structure of
/// each created document per user"). Read-only from production's database through the console's own context factory, like
/// the rest of the console, and from the import reviews' file for the review's link. Never a title, a block's text or a
/// file name: <see cref="DocumentStructureAnalyzer"/> turns blocks into types, numbers and fixed flag names, and the
/// settings shown are values picked from a list (class, engine, language, paper).
/// </summary>
public sealed class AdminDocumentStructure(IDbContextFactory<LiliaDbContext> factory, ImportReviews reviews)
{
    /// <summary>The documents a page lists at most (the newest changed first).</summary>
    public const int Limit = 100;

    /// <summary>Every document the person owns, live and in the Trash, newest changed first.</summary>
    public async Task<IReadOnlyList<DocumentSummary>> ForUserAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var docs = await db.Documents.IgnoreQueryFilters().Where(d => d.OwnerId == userId)
            .OrderByDescending(d => d.UpdatedAt).Take(Limit).Select(DocumentRowProjection).ToListAsync(ct);
        return await SummariesAsync(db, docs, ct);
    }

    /// <summary>One document's structure, or null.</summary>
    public async Task<DocumentStructure?> DocumentAsync(Guid id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var doc = await db.Documents.IgnoreQueryFilters().Where(d => d.Id == id).Select(DocumentRowProjection).FirstOrDefaultAsync(ct);
        if (doc is null) return null;
        var email = await db.Users.Where(u => u.Id == doc.OwnerId).Select(u => u.Email).FirstOrDefaultAsync(ct);
        var outline = new List<OutlineBlock>();
        var summary = (await SummariesAsync(db, [doc], ct, outline)).Single();
        return new DocumentStructure(summary, doc.OwnerId, AdminEmails.Mask(email), outline);
    }

    private sealed record DocRow(
        Guid Id, string OwnerId, DateTime CreatedAt, DateTime UpdatedAt, bool Deleted, bool Playground,
        string? DocumentClass, string Engine, string? PdfEngine, string Language, string PaperSize, int Columns);

    private static readonly System.Linq.Expressions.Expression<Func<Lilia.Core.Entities.Document, DocRow>> DocumentRowProjection = d =>
        new DocRow(d.Id, d.OwnerId, d.CreatedAt, d.UpdatedAt, d.DeletedAt != null, d.IsPlayground,
            d.LatexDocumentClass, d.LatexEngine, d.PdfEngine, d.Language, d.PaperSize, d.Columns);

    private async Task<IReadOnlyList<DocumentSummary>> SummariesAsync(LiliaDbContext db, IReadOnlyList<DocRow> docs, CancellationToken ct,
        List<OutlineBlock>? outline = null)
    {
        if (docs.Count == 0) return [];
        var ids = docs.Select(d => d.Id).ToList();

        // The blocks' content is read to count and check, here, in memory; only the analysis leaves this method.
        var blocks = (await db.Blocks.Where(b => ids.Contains(b.DocumentId)).OrderBy(b => b.SortOrder)
                .Select(b => new { b.Id, b.DocumentId, b.Type, b.Depth, b.Content }).ToListAsync(ct))
            .ToLookup(b => b.DocumentId);
        var bibliography = await db.BibliographyEntries.Where(e => ids.Contains(e.DocumentId))
            .GroupBy(e => e.DocumentId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.N, ct);

        // Imports: the review session (an upload through the review screen) or the import job (direct), newest first.
        var sessions = (await db.ImportReviewSessions.Where(s => s.DocumentId != null && ids.Contains(s.DocumentId.Value))
                .Select(s => new { DocumentId = s.DocumentId!.Value, s.SourceFormat, s.QualityScore, s.CreatedAt }).ToListAsync(ct))
            .GroupBy(s => s.DocumentId).ToDictionary(g => g.Key, g => g.OrderByDescending(s => s.CreatedAt).First());
        var jobs = (await db.Jobs.Where(j => j.DocumentId != null && ids.Contains(j.DocumentId.Value) && j.JobType.ToUpper().StartsWith("IMPORT"))
                .Select(j => new { DocumentId = j.DocumentId!.Value, j.SourceFormat, j.CreatedAt }).ToListAsync(ct))
            .GroupBy(j => j.DocumentId).ToDictionary(g => g.Key, g => g.OrderByDescending(j => j.CreatedAt).First());
        var reviewLinks = await reviews.ForDocumentsAsync(ids, ct);

        // The last document-level compile or check (block checks carry a block id): the Compiles page's source.
        var compiles = (await db.LaTeXCompilationEvents
                .Where(e => e.DocumentId != null && ids.Contains(e.DocumentId.Value) && e.BlockId == null)
                .GroupBy(e => e.DocumentId)
                .Select(g => g.OrderByDescending(e => e.OccurredAt)
                    .Select(e => new { DocumentId = e.DocumentId!.Value, e.OccurredAt, e.EventType, e.Success, e.ErrorCategory, e.ErrorToken }).First())
                .ToListAsync(ct))
            .ToDictionary(e => e.DocumentId);

        var result = new List<DocumentSummary>();
        foreach (var d in docs)
        {
            var analysis = DocumentStructureAnalyzer.Analyze(
                blocks[d.Id].Select(b => (b.Id, b.Type, b.Depth, b.Content.RootElement)), d.DocumentClass);
            var counts = analysis.Counts with { BibliographyItems = analysis.Counts.BibliographyItems + bibliography.GetValueOrDefault(d.Id) };
            outline?.AddRange(analysis.Outline);

            reviewLinks.TryGetValue(d.Id.ToString(), out var review);
            DocumentOrigin? origin = sessions.TryGetValue(d.Id, out var s) ? new DocumentOrigin("upload", s.SourceFormat, s.QualityScore)
                : jobs.TryGetValue(d.Id, out var j) ? new DocumentOrigin("upload", j.SourceFormat, null)
                : review is not null ? new DocumentOrigin(review.Via, review.SourceFormat, review.ImporterScore)
                : null;
            CompileOutcome? last = compiles.TryGetValue(d.Id, out var c)
                ? new CompileOutcome(c.OccurredAt, c.EventType, c.Success, c.ErrorCategory, CommandToken(c.ErrorToken))
                : null;

            result.Add(new DocumentSummary(d.Id, d.CreatedAt, d.UpdatedAt, d.Deleted, d.Playground,
                DocumentStructureAnalyzer.Token(d.DocumentClass), DocumentStructureAnalyzer.Token(d.Engine) ?? "pdflatex",
                DocumentStructureAnalyzer.Token(d.PdfEngine), DocumentStructureAnalyzer.Token(d.Language) ?? "auto",
                DocumentStructureAnalyzer.Token(d.PaperSize) ?? "a4", d.Columns, counts, analysis.DocumentFlags, origin, review, last));
        }
        return result;
    }

    /// <summary>A compile's token only when it is a bare command (<c>\foo</c>), as the document page shows it: never quoted text.</summary>
    private static string? CommandToken(string? token) =>
        token is { Length: > 1 and <= 41 } t && t[0] == '\\' && t[1..].All(ch => char.IsAsciiLetter(ch) || ch == '@') ? t : null;
}
