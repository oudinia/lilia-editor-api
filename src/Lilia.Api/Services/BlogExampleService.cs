using Lilia.Core.Entities;
using Lilia.Import.Interfaces;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Services;

/// <summary>What opening an example gave: the document, and whether this call made it.</summary>
public sealed record BlogExampleOpened(Guid Id, string Title, string Slug, bool Created);

public interface IBlogExampleService
{
    /// <summary>
    /// The signed-in reader's copy of a blog example: the one they already have (out of the Trash), or a new one.
    /// Null when no example has this slug.
    /// </summary>
    Task<BlogExampleOpened?> OpenAsync(string userId, string? slug, CancellationToken ct = default);
}

/// <summary>
/// "Open in Lilia" on the blog (29 Nov 2026): a reader's own copy of one of <see cref="BlogExamples"/>.
///
/// <para>The example's LaTeX is read the way a LaTeX text import reads it (<see cref="PastedText.ParseAsync"/>, then
/// <see cref="IImportReviewService.ApplyLatexSourceAsync"/> for the preamble and page setup: the same two steps as
/// <c>JobService</c>'s text import, which the connector's <c>import_document</c> uses), so the copy is what importing
/// the same file would make. It is not an import job, though: no row in <c>jobs</c>, so it uses none of the month's
/// imports, and it does not ask the plan for room, because the document carries <see cref="Document.ExampleSlug"/> and
/// <see cref="EntitlementService"/> leaves those out of the count. A reader with 3 of Free's 3 documents can still open
/// the example a post links to.</para>
///
/// <para>One live copy per reader and example: the second open returns the first copy, and two opens at once (a
/// double click, a page loaded twice) end on the same document, by the unique index on (owner, slug). A copy in the
/// Trash is not live, so opening the example again makes a fresh one.</para>
/// </summary>
public class BlogExampleService : IBlogExampleService
{
    private readonly LiliaDbContext _context;
    private readonly ILatexParser _latexParser;
    private readonly ILmlTextParser _lmlParser;
    private readonly IImportReviewService _review;
    private readonly ILogger<BlogExampleService> _logger;

    public BlogExampleService(LiliaDbContext context, ILatexParser latexParser, ILmlTextParser lmlParser,
        IImportReviewService review, ILogger<BlogExampleService> logger)
    {
        _context = context;
        _latexParser = latexParser;
        _lmlParser = lmlParser;
        _review = review;
        _logger = logger;
    }

    public async Task<BlogExampleOpened?> OpenAsync(string userId, string? slug, CancellationToken ct = default)
    {
        if (BlogExamples.Find(slug) is not { } example) return null;
        if (await ExistingAsync(userId, example, ct) is { } already) return already;

        // Read first, then create, as the text import does: nothing is saved if the reading fails.
        var source = BlogExamples.Latex(example);
        var pasted = PastedText.WithLeadingH1AsTitle(
            await PastedText.ParseAsync(source, "LATEX", _latexParser, _lmlParser, autoDetectEquations: true,
                (ex, why) => _logger.LogWarning(ex, "[BlogExample] {Slug}: {Why}", example.Slug, why)), source);

        var now = DateTime.UtcNow;
        var document = new Document
        {
            Id = Guid.NewGuid(),
            OwnerId = userId,
            // The example's title from the list, whatever the file's \title says: the post names it that way.
            Title = example.Title,
            ExampleSlug = example.Slug,
            CreatedAt = now,
            UpdatedAt = now,
        };
        _context.Documents.Add(document);
        var sortOrder = 0;
        var blocks = pasted.TitleBlock is { } title ? new[] { title }.Concat(pasted.Blocks) : pasted.Blocks;
        foreach (var block in blocks)
            _context.Blocks.Add(new Block
            {
                Id = Guid.NewGuid(),
                DocumentId = document.Id,
                Type = block.Type,
                Content = PastedText.ContentJson(block),
                SortOrder = sortOrder++,
                Depth = block.Depth,
                CreatedAt = now,
                UpdatedAt = now,
            });

        try
        {
            // The document and its blocks in one write: all of it, or (another open got there first) none.
            await _context.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation })
        {
            _context.ChangeTracker.Clear();
            if (await ExistingAsync(userId, example, ct) is { } winner) return winner;
            throw;
        }

        try
        {
            // The preamble (packages, \newcommand) and the page setup the source asks for, as an import keeps them.
            await _review.ApplyLatexSourceAsync(document.Id, userId, source, $"blog example {example.Slug}", ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Half an example would be returned as "the copy" on every later open: take it back, so the next open starts again.
            _logger.LogError(ex, "[BlogExample] {Slug}: the preamble could not be applied to {DocumentId}; the copy was removed", example.Slug, document.Id);
            _context.ChangeTracker.Clear();
            await _context.Documents.IgnoreQueryFilters().Where(d => d.Id == document.Id).ExecuteDeleteAsync(CancellationToken.None);
            throw;
        }

        _logger.LogInformation("[BlogExample] {Slug} opened as {DocumentId} ({Blocks} blocks)", example.Slug, document.Id, sortOrder);
        return new BlogExampleOpened(document.Id, document.Title, example.Slug, Created: true);
    }

    private async Task<BlogExampleOpened?> ExistingAsync(string userId, BlogExample example, CancellationToken ct)
    {
        // Out of the Trash only: the query filter leaves trashed documents out.
        var existing = await _context.Documents.AsNoTracking()
            .Where(d => d.OwnerId == userId && d.ExampleSlug == example.Slug)
            .Select(d => new { d.Id, d.Title })
            .FirstOrDefaultAsync(ct);
        return existing is null ? null : new BlogExampleOpened(existing.Id, existing.Title, example.Slug, Created: false);
    }
}
