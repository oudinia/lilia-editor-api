using System.Text.Json;
using Lilia.Core.Entities;
using Lilia.Import.Interfaces;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Services;

/// <summary>
/// Database-first LaTeX import pipeline. See plan doc
/// /home/oussama/.claude/plans/valiant-waddling-otter.md and
/// lilia-docs/docs/guidelines/import-export-db-first.md.
///
/// Flow: read raw source from DB → parse → bulk COPY block reviews →
/// bulk COPY diagnostics → SQL aggregate for QualityScore → decide
/// auto-finalize → optionally run INSERT...SELECT finalize. No loop-
/// and-SaveChanges on the hot path.
/// </summary>
public interface ILatexImportJobExecutor
{
    Task RunAsync(Guid jobId, Guid sessionId, CancellationToken ct = default);
}

public class LatexImportJobExecutor : ILatexImportJobExecutor
{
    private readonly LiliaDbContext _context;
    private readonly ILatexParser _latexParser;
    private readonly BulkInsertHelper _bulk;
    private readonly IImportReviewService _reviewService;
    private readonly IImportProgressService _progressService;
    private readonly ILatexCatalogService _catalog;
    private readonly IConfiguration _config;
    private readonly ILogger<LatexImportJobExecutor> _logger;

    public LatexImportJobExecutor(
        LiliaDbContext context,
        ILatexParser latexParser,
        BulkInsertHelper bulk,
        IImportReviewService reviewService,
        IImportProgressService progressService,
        ILatexCatalogService catalog,
        IConfiguration config,
        ILogger<LatexImportJobExecutor> logger)
    {
        _context = context;
        _latexParser = latexParser;
        _bulk = bulk;
        _reviewService = reviewService;
        _progressService = progressService;
        _catalog = catalog;
        _config = config;
        _logger = logger;
    }

    /// <summary>
    /// Job states that mean "this work is already accounted for". Re-running
    /// from one of these would parse the source a second time and bulk-insert a
    /// second set of blocks — the document would silently double.
    ///
    /// <para>PROCESSING is deliberately NOT here. It is indistinguishable from
    /// a run that died mid-flight, and re-running a crashed import is the entire
    /// point of putting it on a durable queue. Duplicate work is the lesser risk
    /// than work that never completes and never reports why.</para>
    /// </summary>
    private static readonly string[] TerminalStatuses =
        [JobStatus.Completed, JobStatus.Cancelled];

    /// <summary>
    /// Whether a job in this status should refuse a fresh run.
    ///
    /// <para>Exposed and pure so the decision can be tested without a database —
    /// the EF in-memory provider cannot map <c>LiliaDbContext</c> at all
    /// (<c>AiChat.Messages</c> is a <c>JsonDocument</c>), so anything touching a
    /// DbSet needs Docker. The rule is worth pinning on its own regardless: it
    /// is what stands between a retried message and a duplicated document.</para>
    /// </summary>
    public static bool IsAlreadyDone(string? status) =>
        status is not null && TerminalStatuses.Contains(status);

    public async Task RunAsync(Guid jobId, Guid sessionId, CancellationToken ct = default)
    {
        // Idempotency guard. Under the old `_ = Task.Run(...)` call site this was
        // unnecessary: in-process fire-and-forget delivers exactly once. On a
        // durable queue a message can be delivered again — after a restart, or on
        // retry — so the guard is what makes queueing this safe rather than a
        // source of duplicated documents.
        var status = await _context.Jobs
            .Where(j => j.Id == jobId)
            .Select(j => j.Status)
            .FirstOrDefaultAsync(ct);

        if (IsAlreadyDone(status))
        {
            _logger.LogInformation(
                "Import job {JobId} is already {Status} — skipping duplicate delivery.",
                jobId, status);
            return;
        }

        var tracker = _progressService.CreateTracker(jobId.ToString());

        try
        {
            await tracker.ReportReceivingAsync("Loading source from staging realm...");

            // Phase 1 — Load. Single row, single column projected.
            var loaded = await _context.ImportReviewSessions
                .Where(s => s.Id == sessionId)
                .Select(s => new { s.Id, s.RawImportData, s.AutoFinalizeEnabled, s.OwnerId, s.DocumentTitle })
                .FirstOrDefaultAsync(ct);

            if (loaded is null || string.IsNullOrEmpty(loaded.RawImportData))
            {
                throw new InvalidOperationException($"Session {sessionId} has no raw import data");
            }

            await MarkJobAsync(jobId, JobStatus.Processing, progress: 10, ct);

            // Phase 2 — Parse. Regex-walk the source once (unavoidable).
            // The parser takes no cancellation token and runs on its own; the import waits for it at most ParseLimit
            // (4 Dec 2026, the tester's 5,000-block stress file: a parse past Wolverine's 60 s message timeout left the
            // job "processing" for ever, see the catch below).
            await tracker.ReportParsingAsync("Parsing LaTeX source...");
            var parseClock = System.Diagnostics.Stopwatch.StartNew();
            var parsing = _latexParser.ParseTextAsync(loaded.RawImportData, new LatexImportOptions
            {
                ExtractDocumentTitle = true,
                ConvertEquationEnvironments = true,
                ConvertDisplayMath = true,
            });
            var limit = ParseLimit(_config);
            if (await Task.WhenAny(parsing, Task.Delay(limit, ct)) != parsing)
            {
                ct.ThrowIfCancellationRequested();
                throw new ImportFailedException(
                    $"Reading this LaTeX took longer than {limit.TotalMinutes:0} minutes and was stopped. " +
                    "Try importing it in parts (a chapter at a time).");
            }
            var parsed = await parsing;
            _logger.LogInformation("[LatexImport] Parsed {Count} elements from {Bytes} characters in {Ms} ms for session {Session}",
                parsed.Elements.Count, loaded.RawImportData.Length, parseClock.ElapsedMilliseconds, sessionId);
            // Never an empty review in silence (4 Dec 2026): a source with text that gives no block is a failure with a reason.
            // An empty document (nothing but commands in its body) still imports as one: exported and imported again, it is.
            var hasText = HasText(loaded.RawImportData);
            if (parsed.Elements.Count == 0 && hasText)
                throw new ImportFailedException(
                    "No content could be read from this LaTeX: no sections, paragraphs or equations were found. " +
                    "Check that the file has its text between \\begin{document} and \\end{document}.");

            tracker.SetTotalBlocks(parsed.Elements.Count);
            await MarkJobAsync(jobId, JobStatus.Processing, progress: 40, ct);

            // Phase 3 — Stage blocks via COPY (zero EF tracking).
            await tracker.ReportConvertingBlocksAsync(0, parsed.Elements.Count);
            var stagedBlocks = await _bulk.BulkInsertBlockReviewsAsync(
                EnumerateBlockReviews(sessionId, parsed),
                ct);
            _logger.LogInformation("[LatexImport] Staged {Count} block reviews for session {Session}", stagedBlocks, sessionId);
            if (stagedBlocks == 0 && hasText)
                throw new ImportFailedException("No blocks could be made from this LaTeX, so there is nothing to review.");

            // Phase 3.5 — Optional rev_* mirror dual-write (FT-IMP-001 §5 #1).
            // Off by default; flip Features:ImportRevDualWrite=true in appsettings
            // or DO App Platform env to enable. Failures are non-fatal — the
            // primary pipeline (ImportBlockReview) is still authoritative, so a
            // broken mirror must not take imports down.
            if (_config.GetValue<bool>("Features:ImportRevDualWrite"))
            {
                try
                {
                    var mirrored = await StageRevMirrorAsync(sessionId, loaded.DocumentTitle, parsed, ct);
                    _logger.LogInformation(
                        "[LatexImport] Mirrored {Count} blocks to rev_* for session {Session}",
                        mirrored, sessionId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex,
                        "[LatexImport] rev_* mirror failed for session {Session} — primary pipeline unaffected",
                        sessionId);
                }
            }

            await MarkJobAsync(jobId, JobStatus.Processing, progress: 60, ct);

            // Phase 4 — Stage diagnostics via COPY.
            var stagedDiagnostics = await _bulk.BulkInsertDiagnosticsAsync(
                EnumerateDiagnostics(sessionId, parsed),
                ct);
            _logger.LogInformation("[LatexImport] Staged {Count} diagnostics for session {Session}", stagedDiagnostics, sessionId);

            // Phase 4.5 — Record catalog usage. Single pass over the raw
            // source to collect (name, kind) counts, then resolve each via
            // the catalog — unknown tokens auto-insert as coverage_level
            // 'unsupported' and usage is bulk-upserted against the session.
            // Failures here are non-fatal — import continues even if the
            // catalog DB side trips.
            try
            {
                await RecordCatalogUsageAsync(sessionId, loaded.RawImportData, KeptSources(parsed), ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "[LatexImport] Catalog usage record failed for session {Session} — import continuing", sessionId);
            }

            await MarkJobAsync(jobId, JobStatus.Processing, progress: 80, ct);

            // Phase 5 — Score. Pure SQL aggregate.
            await _context.Database.ExecuteSqlRawAsync(@"
                UPDATE import_review_sessions SET quality_score = (
                  SELECT GREATEST(0, 100
                    - 30 * COUNT(*) FILTER (WHERE severity = 'error')
                    - 5  * COUNT(*) FILTER (WHERE severity = 'warning'
                                             AND category IN ('missing_asset','preamble_conflict'))
                    - 1  * COUNT(*) FILTER (WHERE severity = 'warning'
                                             AND category NOT IN ('missing_asset','preamble_conflict')))
                  FROM import_diagnostics WHERE session_id = {0})
                WHERE id = {0}", new object[] { sessionId }, ct);

            // Phase 6 — Decide status. Tiny projection.
            var decision = await _context.ImportReviewSessions
                .Where(s => s.Id == sessionId)
                .Select(s => new { s.QualityScore, s.AutoFinalizeEnabled })
                .FirstAsync(ct);

            var errorCount = await _context.ImportDiagnostics
                .CountAsync(d => d.SessionId == sessionId && d.Severity == "error", ct);
            var riskyWarningCount = await _context.ImportDiagnostics
                .CountAsync(d => d.SessionId == sessionId && d.Severity == "warning"
                                 && (d.Category == "missing_asset" || d.Category == "preamble_conflict"), ct);

            var isClean = errorCount == 0 && riskyWarningCount == 0 && stagedBlocks > 0;
            var shouldAutoFinalize = isClean && decision.AutoFinalizeEnabled;
            var newStatus = shouldAutoFinalize ? "auto_finalized" : "pending_review";

            await _context.ImportReviewSessions
                .Where(s => s.Id == sessionId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, newStatus)
                    .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);

            Guid? documentId = null;
            string? documentTitle = null;

            // Phase 7 — Auto-finalize if gate passes. INSERT...SELECT inside FinalizeAsync.
            if (shouldAutoFinalize)
            {
                var title = string.IsNullOrWhiteSpace(parsed.Title) ? loaded.DocumentTitle : DocumentName(parsed.Title);
                // Past a per-document cap of the plan, the document is made whole all the same and opens cap-locked
                // (the owner, 8 Dec 2026, #312: DocumentCapLock).
                var finalized = await _reviewService.FinalizeFromStagingAsync(sessionId, loaded.OwnerId, title, force: true, ct);
                documentId = finalized.Document.Id;
                documentTitle = finalized.Document.Title;
            }

            // Phase 8 — Broadcast completion.
            await MarkJobAsync(jobId, JobStatus.Completed, progress: 100, ct);
            await tracker.ReportCompletedAsync(documentId?.ToString(), documentTitle);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[LatexImport] Job {JobId} failed for session {Session}", jobId, sessionId);
            // The failure is recorded without the message's token (4 Dec 2026). When Wolverine's time for the message ran
            // out, that token was already cancelled: these writes threw too, and the job stayed "processing" and the session
            // "parsing" for ever (the import page waited on "Processing document", then showed an empty review).
            var reason = FailureReason(ex, ct);
            await MarkJobAsync(jobId, JobStatus.Failed, progress: 0, CancellationToken.None, errorMessage: reason);
            await _context.ImportReviewSessions
                .Where(s => s.Id == sessionId)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, "cancelled")
                    .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), CancellationToken.None);
            await tracker.ReportFailedAsync(reason);
            // A failure with its reason is final: thrown again it would only be retried into the same failure.
            if (ex is ImportFailedException) return;
            throw;
        }
    }

    /// <summary>How long the parse may take: <c>Imports:LatexParseSeconds</c>, 10 minutes by default (the message's own
    /// time, <see cref="Lilia.Api.Features.Imports.Handlers.RunImportJobHandler"/>, is longer).</summary>
    internal static TimeSpan ParseLimit(IConfiguration config) =>
        TimeSpan.FromSeconds(Math.Clamp(config.GetValue<int?>("Imports:LatexParseSeconds") ?? 600, 10, 1800));

    /// <summary>
    /// Whether the document's body (between <c>\begin{document}</c> and <c>\end{document}</c>, or the whole source without
    /// them) holds any text once comments, commands and braces are taken out: an import of it that gives no block lost
    /// something. <c>\maketitle</c> alone is no text.
    /// </summary>
    internal static bool HasText(string source)
    {
        var body = source;
        var begin = body.IndexOf(@"\begin{document}", StringComparison.Ordinal);
        if (begin >= 0) body = body[(begin + @"\begin{document}".Length)..];
        var end = body.IndexOf(@"\end{document}", StringComparison.Ordinal);
        if (end >= 0) body = body[..end];
        body = System.Text.RegularExpressions.Regex.Replace(body, @"(?<!\\)%.*", "");
        body = System.Text.RegularExpressions.Regex.Replace(body, @"\\[A-Za-z@]+\*?|[{}\[\]\s~]", "");
        return body.Length > 0;
    }

    /// <summary>The job's error message, in words the import page can show.</summary>
    internal static string FailureReason(Exception ex, CancellationToken ct) => ex switch
    {
        ImportFailedException failed => failed.Message,
        OperationCanceledException when ct.IsCancellationRequested =>
            "The import was stopped before it finished (it ran out of time or the server restarted). Try again; a very large file can be imported in parts.",
        _ => ex.Message,
    };

    /// <summary>
    /// FT-IMP-001 dual-write: insert a RevDocument for the instance and
    /// bulk-COPY a RevBlock per parsed element. Runs only when
    /// Features:ImportRevDualWrite is enabled. The rows mirror the
    /// ImportBlockReview side 1:1 so a future read-side flip can compare
    /// them without special-case migration.
    /// </summary>
    private async Task<int> StageRevMirrorAsync(
        Guid sessionId,
        string documentTitle,
        ImportDocument doc,
        CancellationToken ct)
    {
        var revDocId = Guid.NewGuid();
        _context.RevDocuments.Add(new RevDocument
        {
            Id = revDocId,
            InstanceId = sessionId,
            Title = documentTitle,
            SourceFormat = "tex",
        });
        await _context.SaveChangesAsync(ct);

        return await _bulk.BulkInsertRevBlocksAsync(
            EnumerateRevBlocks(revDocId, doc),
            ct);
    }

    /// <summary>
    /// The document's name from its LaTeX title: plain text, the <c>\thanks</c> notes out and a <c>\\</c>
    /// line break as a space ("Field Report: Water Quality…\\in the Upper Rhône" was the name, as typed).
    /// The title block keeps the title as written.
    /// </summary>
    /// <summary>
    /// An image figure's block: image, caption, label, description, width and subfigures, each written
    /// only when the source had it (26 Oct 2026). It was image and caption only, so references to the
    /// figure printed ??.
    /// </summary>
    internal static Dictionary<string, object> FigureContent(ImportImage img)
    {
        var content = new Dictionary<string, object>
        {
            ["src"] = img.Filename ?? "",
            ["caption"] = img.Caption ?? img.AltText ?? "",
            ["alt"] = img.AltText ?? "",
        };
        if (img.Label is { Length: > 0 } label) content["label"] = label;
        if (img.Width is { } width) content["width"] = width;
        if (img.Span is "page" or "teaser") content["span"] = "page";
        // acmart's teaser (Publishers.TeaserFigure): before \maketitle there, a full-width figure elsewhere.
        if (img.Span == "teaser") content["teaser"] = true;
        if (img.Subfigures.Count > 0)
            content["subfigures"] = img.Subfigures.Select(s => new Dictionary<string, object>
            {
                ["src"] = s.Filename ?? "",
                ["caption"] = s.Caption ?? "",
                ["label"] = s.Label ?? "",
            }).ToList();
        return content;
    }

    /// <summary>A code block, with a listing's caption and label when it had them.</summary>
    private static Dictionary<string, object> CodeContent(ImportCodeBlock c)
    {
        var content = new Dictionary<string, object> { ["code"] = c.Text, ["language"] = c.Language ?? "" };
        if (c.Caption is { Length: > 0 } caption) content["caption"] = caption;
        if (c.Label is { Length: > 0 } label) content["label"] = label;
        return content;
    }

    /// <summary>
    /// A list item: its text, or {text, children} when a list is nested in it, with
    /// childrenOrdered when that list is of the other kind (a bullet list under a numbered
    /// point, API #483).
    /// </summary>
    private static object ListItemContent(ImportListItem item)
    {
        if (item.IsDescription)
            return new Dictionary<string, object> { ["text"] = item.ListMarker ?? "", ["description"] = item.Text };
        // An item's own label, \item[$\blacksquare$] in a bullet or numbered list (a Beamer deck's items, 4 Dec 2026): it
        // was dropped and every item printed the list's default mark.
        var label = string.IsNullOrWhiteSpace(item.ListMarker) ? null : item.ListMarker.Trim();
        if (item.Children.Count == 0 && label is null) return item.Text;
        var content = new Dictionary<string, object> { ["text"] = item.Text };
        if (label is not null) content["label"] = label;
        if (item.Children.Count == 0) return content;
        content["children"] = item.Children.Select(ListItemContent).ToList();
        if (item.Children[0].IsNumbered != item.IsNumbered) content["childrenOrdered"] = item.Children[0].IsNumbered;
        return content;
    }

    // The name is the title's text: "for\\Risk-Aware", "\thanks{Funding…}" and "{*Note…}" were in it (launch-bot #226
    // retest, 19 Nov 2026).
    // A title's inline maths as text first ($200 \times 12$ is "200 × 12"): read as LaTeX, the operator went and the name
    // read "A 200 12 table" (4 Dec 2026, the tester's huge-table.tex).
    internal static string DocumentName(string latexTitle) =>
        Lilia.Engines.LatexText.Plain(System.Text.RegularExpressions.Regex.Replace(latexTitle, @"(?<![\\$])\$(?!\$)([^$\n]+?)(?<![\\$])\$(?!\$)|\\\((.+?)\\\)", // the title rule of #751 (TitleMaths in #752)
           
            m => Lilia.Engines.ProseLatex.PlainForWord("$" + (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value) + "$")))
            is { Length: > 0 } plain ? plain : latexTitle.Trim();

    /// <summary>
    /// The title block a LaTeX preamble implies, or null if it implies none.
    ///
    /// <para>The parser reads <c>\title</c>, <c>\author</c> and <c>\date</c>
    /// into metadata and strips them from the body, and the import element
    /// vocabulary has no title element — so nothing carried them into the
    /// document. Exporting a paper and importing it back returned every
    /// section, both proofs and all its citations, and silently lost the
    /// author (measured 2026-09-10: "El Yadini Salma" absent from the
    /// round trip).</para>
    ///
    /// <para>Lilia keeps a title, author and date in a <c>title</c> block, so
    /// that is the faithful inverse of what the exporter emits. Built only
    /// when the preamble actually said something: a fragment with no
    /// <c>\title</c> should not gain an empty banner.</para>
    /// </summary>
    internal static (string type, object content)? TitleBlockFor(ImportDocument doc)
    {
        // A CV's Personal information block says who it is (#112): a title banner would print the name twice.
        if (doc.Elements.Any(e => e is ImportCvBlock { BlockType: "personalInfo" })) return null;

        var title = doc.Title?.Trim() ?? "";
        // An escaped ampersand is the character in the title editor ("A. Author \& co-authors" showed its backslash,
        // the tester's retest, 4 Dec 2026); the LaTeX export escapes it again (FormatTitleMetaLatex).
        var author = System.Text.RegularExpressions.Regex.Replace(doc.Metadata?.Author?.Trim() ?? "", @"(?<!\\)\\&", "&");
        var date = doc.Metadata?.Date?.Trim() ?? "";

        if (title.Length == 0 && author.Length == 0 && date.Length == 0) return null;

        // A publisher paper's keywords, and ACM's CCS concepts and rights block (Overleaf import,
        // 25 Oct 2026; PublisherFrontMatterReader), only when the paper had them.
        var content = new Dictionary<string, object> { ["title"] = title, ["author"] = author, ["date"] = date };
        // \date{} written empty means no date; an empty date is otherwise \today (launch-bot #143, 17 Nov 2026: a paper
        // without a date printed today's). dateMode "none" keeps it empty in the PDF.
        if (doc.Metadata?.Date is { } written && written.Trim().Length == 0) content["dateMode"] = "none";
        if (doc.Metadata?.Keywords is { Length: > 0 } keywords)
            content["keywords"] = keywords.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (doc.Metadata?.AcmCcs is { Length: > 0 } ccs) content["acmCcs"] = ccs;
        if (doc.Metadata?.AcmRights is { Length: > 0 } rights) content["acmRights"] = rights;
        if (doc.Metadata?.FrontExtra is { Length: > 0 } frontExtra) content["frontExtra"] = frontExtra;
        if (doc.Metadata?.TitleRunning is { Length: > 0 } titleRunning) content["titleRunning"] = titleRunning;
        if (doc.Metadata?.AuthorRunning is { Length: > 0 } authorRunning) content["authorRunning"] = authorRunning;
        return ("title", content);
    }

    // Mirrors EnumerateBlockReviews — same (type, content) mapping, different target shape.
    private static IEnumerable<RevBlock> EnumerateRevBlocks(Guid revDocumentId, ImportDocument doc)
    {
        var elements = doc.Elements;
        var offset = 0;

        if (TitleBlockFor(doc) is { } titleBlock)
        {
            yield return new RevBlock
            {
                Id = Guid.NewGuid(),
                RevDocumentId = revDocumentId,
                Type = titleBlock.type,
                Content = JsonDocument.Parse(JsonSerializer.Serialize(titleBlock.content)),
                SortOrder = 0,
                Depth = 0,
                Status = "kept",
            };
            offset = 1;
        }

        var mapped = MapElements(elements);
        for (var i = 0; i < mapped.Count; i++)
        {
            var (type, content) = mapped[i];
            yield return new RevBlock
            {
                Id = Guid.NewGuid(),
                RevDocumentId = revDocumentId,
                Type = type,
                Content = JsonDocument.Parse(JsonSerializer.Serialize(content)),
                SortOrder = (i + offset) * 100,
                Depth = 0,
                Status = "kept",
            };
        }
    }

    // Yields ImportBlockReview rows lazily — never materialises the full list.
    private static IEnumerable<ImportBlockReview> EnumerateBlockReviews(Guid sessionId, ImportDocument doc)
    {
        var elements = doc.Elements;
        var offset = 0;

        if (TitleBlockFor(doc) is { } titleBlock)
        {
            yield return new ImportBlockReview
            {
                Id = Guid.NewGuid(),
                SessionId = sessionId,
                BlockIndex = 0,
                BlockId = $"blk_{Guid.NewGuid():N}",
                Status = "pending",
                OriginalContent = JsonDocument.Parse(JsonSerializer.Serialize(titleBlock.content)),
                OriginalType = titleBlock.type,
                SortOrder = 0,
                Depth = 0,
            };
            offset = 1;
        }

        var mapped = MapElements(elements);
        for (var i = 0; i < mapped.Count; i++)
        {
            var (type, content) = mapped[i];
            yield return new ImportBlockReview
            {
                Id = Guid.NewGuid(),
                SessionId = sessionId,
                BlockIndex = i + offset,
                BlockId = $"blk_{Guid.NewGuid():N}",
                Status = "pending",
                OriginalContent = JsonDocument.Parse(JsonSerializer.Serialize(content)),
                OriginalType = type,
                SortOrder = (i + offset) * 100,
                Depth = 0,
            };
        }
    }

    private static IEnumerable<ImportDiagnostic> EnumerateDiagnostics(Guid sessionId, ImportDocument doc)
    {
        foreach (var w in doc.Warnings)
        {
            yield return DiagnosticMapper.Map(w, sessionId);
        }
    }

    /// <summary>
    /// Elements to blocks, in order. The items of one list environment become
    /// one list block — mapped one by one, an itemize of two arrived as two
    /// lists of one. (JobService, the DOCX path, groups them its own way.)
    /// </summary>
    internal static List<(string type, object content)> MapElements(IReadOnlyList<ImportElement> elements)
    {
        var blocks = new List<(string type, object content)>(elements.Count);
        for (var i = 0; i < elements.Count; i++)
        {
            // A thebibliography's \bibitem entries: one bibliography block of references written as text, one
            // "@cite[key] text" line each, the form the bibliography block reads (BibliographyText), so \cite{key}
            // resolves. Each entry was an empty paragraph and every citation printed ? (launch-bot #142, 17 Nov 2026).
            // A .bib the source carried itself (filecontents): one bibliography block of its BibTeX, which the PDF prints and the
            // editor reads as the document's references (BibliographyBlocks; TeX SE 770389, 5 Dec 2026).
            if (elements[i] is ImportBibliographyEntry { BibTeX: { Length: > 0 } bibtex })
            {
                blocks.Add(("bibliography", new { title = "References", text = bibtex }));
                continue;
            }
            if (elements[i] is ImportBibliographyEntry)
            {
                var references = new List<string>();
                for (; i < elements.Count && elements[i] is ImportBibliographyEntry { BibTeX: null } entry; i++)
                    if (entry.ReferenceLabel is { Length: > 0 } key)
                        references.Add($"@cite[{key}] {System.Text.RegularExpressions.Regex.Replace(entry.Text, @"\s+", " ").Trim()}");
                i--;
                if (references.Count > 0)
                    blocks.Add(("bibliography", new { title = "References", text = string.Join("\n", references) }));
                continue;
            }
            if (elements[i] is ImportListItem { ListGroup: { } group } first)
            {
                var items = new List<object> { ListItemContent(first) };
                while (i + 1 < elements.Count && elements[i + 1] is ImportListItem { ListGroup: var g } next && g == group)
                {
                    items.Add(ListItemContent(next));
                    i++;
                }
                // A description list: {text: term, description} items, kind "description" (launch-bot #227).
                if (first.IsDescription)
                    blocks.Add(("list", new { items, ordered = false, kind = "description" }));
                else if (first.IsNumbered && first.StartNumber is { } start)
                    blocks.Add(("list", new { items, ordered = true, start }));
                else
                    blocks.Add(("list", new { items, ordered = first.IsNumbered }));
                continue;
            }
            blocks.Add(MapImportElementToBlock(elements[i]));
        }
        return blocks;
    }

    // The one LaTeX element → block mapping: the upload path here and JobService's base64 path
    // (the connector's import_document) both use MapElements.
    private static (string type, object content) MapImportElementToBlock(ImportElement element) => element switch
    {
        ImportHeading h => ("heading", HeadingContent(h)),
        // A paragraph in another language than the document's (\begin{english} in an Arabic book) keeps it: lang, and spanLang
        // for a phrase switched to inside it (4 Dec 2026, the third reader pass); the EPUB writes them as lang.
        ImportParagraph p => ("paragraph", p.Language is null && p.SpanLanguage is null ? (object)new { text = p.Text } : WithLanguage(new Dictionary<string, object> { ["text"] = p.Text }, p)),
        ImportEquation eq => ("equation", EquationBlockContent.From(eq)),
        ImportCodeBlock c => ("code", CodeContent(c)),
        // A cell with a note is {content, note}; group headers and row groups are written when
        // the table has them (ImportTableLayout), so other tables import as before.
        ImportTable t => ("table", ImportTableLayout.WithLayout(t, new Dictionary<string, object>
        {
            ["headers"] = t.HasHeaderRow && t.Rows.Count > 0
                ? ImportTableLayout.Row(t, t.Rows[0])
                : Enumerable.Range(0, t.ColumnCount).Select(i => (object)$"Column {i + 1}").ToArray(),
            ["rows"] = (t.HasHeaderRow ? t.Rows.Skip(1) : t.Rows).Select(r => ImportTableLayout.Row(t, r)).ToArray(),
            ["caption"] = t.Caption ?? "",
            ["label"] = t.Label ?? "",
        })),
        ImportAbstract a => ("abstract", new { text = a.Text }),
        // environment: the source's own name when it declares one (launch-bot #230); the export writes it back.
        ImportTheorem th => ("theorem", th.EnvironmentName is { } env
            ? new { text = th.Text, theoremType = th.EnvironmentType.ToString().ToLowerInvariant(), title = th.Title ?? "", label = th.Label ?? "", environment = env }
            : (object)new { text = th.Text, theoremType = th.EnvironmentType.ToString().ToLowerInvariant(), title = th.Title ?? "", label = th.Label ?? "" }),
        ImportListItem li => ("list", new { items = new[] { li.Text }, ordered = li.IsNumbered }),
        ImportPageBreak => ("pageBreak", new { }),
        // 2026-04-25 fix: carry the parsed \includegraphics filename into
        // content.src so StageZipAssetsAsync can rewrite it to the R2 URL
        // at finalize. Previously src was hard-coded empty, discarding
        // the filename and producing placeholder figure blocks.
        ImportImage img => ("figure", FigureContent(img)),
        // A TikZ picture is a figure whose drawing is source (TikzFigure). Before the passthrough
        // case it derives from, which would make it a code block.
        ImportTikzFigure tikz => ("figure", TikzFigureBlockContent.From(tikz)),
        // A moderncv CV's blocks (#112): before the passthrough they derive from, like TikZ figures.
        ImportCvBlock cv => (cv.BlockType, cv.Content),
        // \appendix: the bare Appendix block, which prints \appendix alone (launch-bot #146, 18 Nov 2026).
        ImportAppendixStart => ("backMatter", new { subType = "appendix", text = "" }),
        // An environment the parser doesn't model (ACM's acks, Elsevier's highlights, LNCS's credits, a
        // user's own): raw LaTeX, which the export writes as is. As a code block it printed as a listing
        // of its own source (26 Oct 2026, the Overleaf test projects).
        ImportLatexPassthrough lp => ("embed", new { engine = "latex", code = lp.LatexCode }),
        // quote / quotation / verse and algorithm floats used to fall through to
        // the empty-paragraph default below: the parser recognised them, and the
        // import threw their whole content away. They map to the blocks the
        // editor and both exporters already have.
        ImportBlockquote bq => ("blockquote", BlockquoteContent(bq)),
        ImportAlgorithm algo => ("algorithm", AlgorithmContent(algo)),
        // \tableofcontents (16 Nov 2026): it was stripped, and every imported document lost its contents.
        ImportTableOfContents => ("tableOfContents", new { title = "Table of Contents" }),
        _ => ("paragraph", new { text = "" }),
    };

    /// <summary>
    /// label and numbered are written only when they say something — absent
    /// means "no label" and "numbered", which is how the editor and the
    /// exporter already read a heading.
    /// </summary>
    private static Dictionary<string, object> HeadingContent(ImportHeading h)
    {
        var content = new Dictionary<string, object> { ["text"] = h.Text, ["level"] = h.Level };
        if (!string.IsNullOrWhiteSpace(h.Label)) content["label"] = h.Label;
        if (!h.Numbered) content["numbered"] = false;
        return WithLanguage(content, h);
    }

    private static Dictionary<string, object> WithLanguage(Dictionary<string, object> content, ImportElement e)
    {
        if (e.Language is { Length: > 0 } lang) content["lang"] = lang;
        if (e.SpanLanguage is { Length: > 0 } span) content["spanLang"] = span;
        return content;
    }

    private static object BlockquoteContent(ImportBlockquote bq) =>
        string.IsNullOrEmpty(bq.Variant)
            ? new { text = bq.Text }
            : new { text = bq.Text, variant = bq.Variant };

    /// <summary>
    /// The editor's algorithm model: a caption, a label and lines of
    /// <c>{ indent, keyword, text, comment }</c>, where keyword is one of the
    /// editor's own ("if", "for", "end" …). The parser's typed lines carry the
    /// algorithmic command kind; nesting becomes the indent.
    /// </summary>
    internal static object AlgorithmContent(ImportAlgorithm algo)
    {
        var lines = new List<object>();
        var indent = 0;
        foreach (var line in algo.Lines)
        {
            var kind = line.Kind.ToLowerInvariant();
            // Closers and else-branches sit at the level of their opener.
            if (kind is "endif" or "endfor" or "endwhile" or "endloop" or "until" or "else" or "elsif")
                indent = Math.Max(0, indent - 1);

            var keyword = kind switch
            {
                "if" => "if",
                "elsif" => "else if",
                "else" => "else",
                "for" => "for",
                "while" => "while",
                "repeat" => "repeat",
                "until" => "until",
                "loop" => "do",
                "return" => "return",
                "require" => "input",
                "ensure" => "output",
                "endif" or "endfor" or "endwhile" or "endloop" => "end",
                _ => "",
            };
            var isComment = kind == "comment";
            lines.Add(new
            {
                indent,
                keyword,
                text = isComment ? "" : line.Text,
                comment = isComment ? line.Text : line.Comment ?? "",
            });

            if (kind is "if" or "elsif" or "else" or "for" or "while" or "repeat" or "loop")
                indent++;
        }

        return new
        {
            caption = algo.Caption ?? "",
            label = algo.Label ?? "",
            lineNumbers = algo.LineNumbers,
            lines,
        };
    }

    private async Task MarkJobAsync(Guid jobId, string status, int progress, CancellationToken ct, string? errorMessage = null)
    {
        await _context.Jobs
            .Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(j => j
                .SetProperty(x => x.Status, status)
                .SetProperty(x => x.Progress, progress)
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow)
                .SetProperty(x => x.CompletedAt, status == JobStatus.Completed || status == JobStatus.Failed ? DateTime.UtcNow : (DateTime?)null)
                .SetProperty(x => x.ErrorMessage, errorMessage), ct);
    }

    // Scan the raw source for commands/environments, resolve each against
    // the in-memory catalog, auto-insert unknowns as unsupported, and bulk-
    // upsert per-session usage counts. Populates latex_token_usage —
    // the fuel for the coverage dashboard + weekly triage.
    // A token inside a source the import keeps verbatim (a drawn or TikZ figure's) is not unsupported: nothing converts it,
    // LaTeX gets it as written (11 Dec 2026, LatexCatalogTokenScanner.SubtractKept). Only the catalog's covered tokens keep
    // those uses in their counts.
    private async Task RecordCatalogUsageAsync(Guid sessionId, string rawSource, IEnumerable<string> keptSources, CancellationToken ct)
    {
        var counts = LatexCatalogTokenScanner.Scan(rawSource);
        LatexCatalogTokenScanner.SubtractKept(counts, keptSources, key =>
            _catalog.LookupToken(key.Name, key.Kind) is not { CoverageLevel: "full" or "partial" or "shimmed" });
        _logger.LogInformation("[LatexImport] Scanner found {Distinct} distinct tokens in {Len} bytes for session {Session}",
            counts.Count, rawSource?.Length ?? 0, sessionId);
        if (counts.Count == 0) return;

        var usages = new List<CatalogTokenUsage>(counts.Count);
        foreach (var (key, count) in counts)
        {
            var (name, kind) = key;
            // Lookup with package=null (kernel scope). The catalog's
            // in-cache lookup falls back to kernel automatically if a
            // package-scoped token is missing; for observability we just
            // need *some* token id to attribute usage to.
            var entry = _catalog.LookupToken(name, kind);
            Guid tokenId;
            if (entry is null)
            {
                tokenId = await _catalog.ReportUnknownAsync(name, kind, packageSlug: null, ct);
            }
            else
            {
                tokenId = entry.Id;
            }
            usages.Add(new CatalogTokenUsage(tokenId, count));
        }

        await _catalog.RecordUsageAsync(sessionId, usages, ct);
        _logger.LogInformation("[LatexImport] Recorded {DistinctTokens} distinct tokens for session {Session}", usages.Count, sessionId);
    }

    /// <summary>The sources the import keeps as written: each drawn or TikZ figure's picture.</summary>
    internal static IEnumerable<string> KeptSources(ImportDocument parsed) =>
        parsed.Elements.OfType<ImportTikzFigure>().Select(f => f.Source);
}

/// <summary>An import that can't go on, with the reason to show the author (4 Dec 2026).</summary>
public sealed class ImportFailedException(string message) : Exception(message);
