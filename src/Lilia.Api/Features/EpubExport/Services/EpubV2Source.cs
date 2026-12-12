using System.Runtime.CompilerServices;
using System.Text.Json;
using Lilia.Core.Entities;
using Lilia.Core.Interfaces;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>The document's own settings the export needs (never its blocks: those are streamed).</summary>
public sealed record EpubV2SourceDocument(
    Guid Id, string Title, string? Language, string? CustomPreamble, string? LabelNumbers, int? HeadingNumbering,
    bool ChapterClass, DateTime UpdatedAt)
{
    // Piece 2 (3 Dec 2026): what a TikZ or raw-LaTeX picture is compiled with, as the TikZ figures' own compile reads it.
    public string? OwnerId { get; init; }
    public string? LatexEngine { get; init; }
    public string? LatexPackages { get; init; }
    public string? LatexDocumentClass { get; init; }
    public string? Look { get; init; }
    /// <summary>The publisher profile, whose BibTeX style decides the references' order in the PDF, and so in the book
    /// (12 Dec 2026).</summary>
    public string? PublisherProfile { get; init; }

    /// <summary>Who pays for the pictures' compiles (the TikZ drafts' per-person budget): the person exporting.</summary>
    public string BudgetKey { get; init; } = "epub-export";
}

/// <summary>One block as read from the database; the reader disposes <see cref="Content"/> once it is written.</summary>
public sealed record EpubV2SourceBlock(Guid Id, string Type, JsonDocument Content, string? ContentHash);

public sealed record EpubV2Image(byte[] Data, string MediaType);

/// <summary>
/// Where the export reads a document from. Blocks are streamed in order, one at a time, and may be read twice (the
/// outline pass, then the writing pass); nothing holds the whole document.
/// </summary>
public interface IEpubV2DocumentSource
{
    EpubV2SourceDocument Document { get; }
    IAsyncEnumerable<EpubV2SourceBlock> BlocksAsync(CancellationToken ct = default);
    Task<IReadOnlyList<BibliographyEntry>> BibliographyAsync(CancellationToken ct = default);

    /// <summary>The picture behind a figure's src, only when it is an asset of this document (no URL is ever fetched,
    /// as in the Word export); null otherwise.</summary>
    Task<EpubV2Image?> ImageAsync(string src, CancellationToken ct = default);
}

/// <summary>The document as stored: blocks streamed from Postgres ordered by position, assets read from storage.</summary>
public sealed class EpubV2DbDocumentSource : IEpubV2DocumentSource
{
    private const long MaxImageBytes = 10L * 1024 * 1024;
    private readonly LiliaDbContext _db;
    private readonly IStorageService _storage;
    private readonly List<(string? Url, string StorageKey, string FileType, long FileSize)> _assets;

    public EpubV2SourceDocument Document { get; }

    private EpubV2DbDocumentSource(LiliaDbContext db, IStorageService storage, EpubV2SourceDocument document,
        List<(string?, string, string, long)> assets)
    {
        _db = db;
        _storage = storage;
        Document = document;
        _assets = assets;
    }

    /// <summary>Null when the document doesn't exist.</summary>
    public static async Task<EpubV2DbDocumentSource?> OpenAsync(LiliaDbContext db, IStorageService storage, Guid documentId, CancellationToken ct = default,
        string? requestedBy = null)
    {
        var doc = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == documentId, ct);
        if (doc is null) return null;
        // The asset index (names and keys, never the bytes): read before the blocks stream holds the connection.
        var assets = (await db.Assets.AsNoTracking().Where(a => a.DocumentId == documentId)
                .Select(a => new { a.Url, a.StorageKey, a.FileType, a.FileSize }).ToListAsync(ct))
            .Select(a => (a.Url, a.StorageKey, a.FileType, a.FileSize)).ToList();
        var source = new EpubV2SourceDocument(doc.Id, string.IsNullOrWhiteSpace(doc.Title) ? "Untitled" : doc.Title, doc.Language,
            doc.CustomPreamble, doc.LabelNumbers, doc.HeadingNumbering, Lilia.Api.Services.DocumentExportService.IsChapterClass(doc), doc.UpdatedAt)
        {
            OwnerId = doc.OwnerId, LatexEngine = doc.LatexEngine, LatexPackages = doc.LatexPackages,
            LatexDocumentClass = doc.LatexDocumentClass, Look = doc.Look, PublisherProfile = doc.PublisherProfile,
            BudgetKey = string.IsNullOrEmpty(requestedBy) ? "epub-export" : requestedBy,
        };
        return new EpubV2DbDocumentSource(db, storage, source, assets);
    }

    public async IAsyncEnumerable<EpubV2SourceBlock> BlocksAsync([EnumeratorCancellation] CancellationToken ct = default)
    {
        var id = Document.Id;
        var rows = _db.Blocks.AsNoTracking().Where(b => b.DocumentId == id)
            .OrderBy(b => b.SortOrder).ThenBy(b => b.CreatedAt)
            .Select(b => new { b.Id, b.Type, b.Content, b.ContentHash })
            .AsAsyncEnumerable();
        await foreach (var b in rows.WithCancellation(ct))
            yield return new EpubV2SourceBlock(b.Id, b.Type, b.Content, b.ContentHash);
    }

    public async Task<IReadOnlyList<BibliographyEntry>> BibliographyAsync(CancellationToken ct = default) =>
        await _db.BibliographyEntries.AsNoTracking().Where(e => e.DocumentId == Document.Id).ToListAsync(ct);

    public async Task<EpubV2Image?> ImageAsync(string src, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(src)) return null;
        var match = _assets.FirstOrDefault(a => a.Url == src);
        if (match.StorageKey is null)
            match = _assets.FirstOrDefault(a => !string.IsNullOrEmpty(a.StorageKey) && src.Contains(a.StorageKey, StringComparison.Ordinal));
        if (string.IsNullOrEmpty(match.StorageKey) || match.FileSize > MaxImageBytes) return null;
        await using var stream = await _storage.DownloadAsync(match.StorageKey);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, ct);
        if (buffer.Length == 0 || buffer.Length > MaxImageBytes) return null;
        return new EpubV2Image(buffer.ToArray(), string.IsNullOrWhiteSpace(match.FileType) ? "image/png" : match.FileType);
    }
}
