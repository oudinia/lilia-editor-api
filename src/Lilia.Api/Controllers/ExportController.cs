using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text;
using Lilia.Api.Filters;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Core.Interfaces;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Lilia.Engines;

namespace Lilia.Api.Controllers;

[ApiController]
[Route("api/documents/{docId:guid}/export")]
[Authorize]
public class ExportController : ControllerBase
{
    /// <summary>
    /// Accessible PDFs being compiled, by document version and options (10 Nov 2026): a 20-page paper takes about
    /// 150 s, and Cloudflare cuts a response at about 125 s, so the browser saw an error and the compile, tied to the
    /// request, was stopped and never kept. The compile now runs apart from the request; the endpoint answers 202
    /// while it runs, and every ask for the same PDF waits on the same compile.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Task<(byte[] Pdf, string Engine)>> AccessibleRunning = new();

    /// <summary>The seconds the browser is asked to wait before asking again for an accessible PDF still compiling.</summary>
    internal const int AccessibleRetryAfterSeconds = 15;

    /// <summary>
    /// PDF downloads being compiled (4 Dec 2026, War and Peace: a 500 "Process timed out after 60s" after a minute). A
    /// download (<c>download=true</c>, the Export dialog's) compiles apart from the request, as the accessible PDF does:
    /// 202 with Retry-After while it runs past <c>Export:PdfWaitSeconds</c> (60 s), the PDF once it is done. A failed one
    /// is kept two minutes, so the next ask gets its error instead of starting the compile again. The preview (no
    /// <c>download</c>) is unchanged.
    /// </summary>
    private static readonly ConcurrentDictionary<string, Task<(byte[] Pdf, string Engine, IReadOnlyList<string> Problems)>> DownloadRunning = new();

    internal const int DownloadRetryAfterSeconds = 10;

    private readonly ILaTeXExportService _latexExportService;
    private readonly IDocumentExportService _documentExportService;
    private readonly IDocumentService _documentService;
    private readonly IRenderService _renderService;
    private readonly LiliaDbContext _dbContext;
    private readonly IStorageService _storageService;
    private readonly IEntitlementService _entitlements;
    private readonly ILogger<ExportController> _logger;

    public ExportController(
        ILaTeXExportService latexExportService,
        IDocumentExportService documentExportService,
        IDocumentService documentService,
        IRenderService renderService,
        LiliaDbContext dbContext,
        IStorageService storageService,
        IEntitlementService entitlements,
        ILogger<ExportController> logger)
    {
        _entitlements = entitlements;
        _latexExportService = latexExportService;
        _documentExportService = documentExportService;
        _documentService = documentService;
        _renderService = renderService;
        _dbContext = dbContext;
        _storageService = storageService;
        _logger = logger;
    }

    /// <summary>
    /// Export document as LaTeX. Three response modes via ?mode= query:
    ///   - <c>zip</c> (default): full project zip with main.tex, references.bib (if any), README.txt.
    ///                           Suits multi-file Overleaf workflows.
    ///   - <c>tex</c>: just main.tex as a downloadable single file. Suits single-file power users
    ///                 who don't want the zip wrapper for a doc with no extra assets.
    ///   - <c>preview</c>: just main.tex inline (text/plain), no Content-Disposition.
    ///                     Browser shows it as text. Suits in-app preview / "view source" UIs.
    ///
    /// All other LaTeXExportOptions still apply (structure, bibliographyStyle, etc.) for the
    /// zip mode; tex/preview always emit a single-file rendering regardless of the structure
    /// option.
    /// </summary>
    // A document over its owner's per-document caps (8 Dec 2026, #312): its clean exports and checks are refused (402
    // PLAN_DOCUMENT_CAP); the PDF export works, watermarked. The source view (mode=preview) is a view, not an export.
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Export, ExceptQuery = "mode=preview")]
    [HttpGet("latex")]
    [Lilia.Api.Filters.RecordsExport("latex")]
    public async Task<IActionResult> ExportLatex(
        Guid docId,
        [FromQuery] LaTeXExportOptions options,
        [FromQuery] string? mode = null,
        [FromQuery] bool texWhenAlone = false)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { error = "No valid authentication token provided" });

        var document = await _documentService.GetDocumentAsync(docId, userId);
        if (document == null)
            return NotFound();

        var sanitizedTitle = SanitizeFilename(document.Title);
        var modeNorm = (mode ?? "zip").Trim().ToLowerInvariant();

        if (modeNorm == "tex" || modeNorm == "preview")
        {
            _logger.LogInformation("[Export] LaTeX {Mode} export for document {DocId} by user {UserId}", modeNorm, docId, userId);

            // Load blocks + bibliography to call the in-memory helper (no zip step).
            var docWithBlocks = await _dbContext.Documents
                .AsNoTracking()
                .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
                .Include(d => d.BibliographyEntries)
                .FirstOrDefaultAsync(d => d.Id == docId);
            if (docWithBlocks == null) return NotFound();

            var texContent = _latexExportService.BuildSingleFileLatex(
                docWithBlocks,
                docWithBlocks.Blocks.OrderBy(b => b.SortOrder).ToList(),
                docWithBlocks.BibliographyEntries?.ToList() ?? new(),
                options);

            var bytes = System.Text.Encoding.UTF8.GetBytes(texContent);

            if (modeNorm == "preview")
            {
                // Inline render in the browser. No Content-Disposition so
                // the response is shown as text rather than downloaded.
                return File(bytes, "text/plain; charset=utf-8");
            }

            // Direct .tex download.
            return File(bytes, "application/x-tex", $"{sanitizedTitle}.tex");
        }

        if (modeNorm != "zip")
        {
            return BadRequest(new { error = $"Unknown mode '{mode}'. Allowed: zip (default), tex, preview." });
        }

        _logger.LogInformation("[Export] LaTeX zip export for document {DocId} by user {UserId}", docId, userId);

        try
        {
            if (options.Submission) options.SubmittedBy = userId;
            var zipStream = await _latexExportService.ExportToZipAsync(docId, options);
            // "Single file" (the bot's Level 3 notes, 12 Nov 2026): when the project is main.tex alone (no
            // figures, no bibliography file; the README doesn't count), send the .tex itself, not a zip of it.
            // Opt-in (texWhenAlone, sent by the export dialog): other callers, the connector among them, keep the zip.
            if (texWhenAlone && !options.Submission && string.Equals(options.Structure, "single", StringComparison.OrdinalIgnoreCase)
                && SoleMainTex(zipStream) is { } tex)
            {
                return File(tex, "application/x-tex", $"{sanitizedTitle}.tex");
            }
            var name = !options.Submission ? $"{sanitizedTitle}.zip"
                : LaTeXExportService.TapsZipName(options.TapsAcronym, options.TapsPaperId) ?? $"{sanitizedTitle}-submission.zip";
            return File(zipStream, "application/zip", name);
        }
        catch (SubmissionFigureException ex)
        {
            // A submission never ships a framed "Missing figure": say which images to upload again.
            return UnprocessableEntity(new { error = "missing_figures", message = ex.Message, figures = ex.Figures });
        }
    }

    /// <summary>
    /// The publisher compliance check (publisher templates step 7): what a document with a publisher
    /// profile or class still lacks or overrides, as error / warning / info findings. Read from the
    /// document and the LaTeX the export writes; nothing is compiled. The export page shows it before a
    /// submission ZIP and asks for confirmation when there are errors.
    /// </summary>
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Check)]
    [HttpGet("publisher-check")]
    [RequireDocumentAccess(Permissions.Read)]
    public async Task<IActionResult> PublisherCheck(Guid docId)
    {
        var doc = await _dbContext.Documents
            .AsNoTracking()
            .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
            .Include(d => d.BibliographyEntries)
            .FirstOrDefaultAsync(d => d.Id == docId);
        if (doc == null) return NotFound();
        var blocks = doc.Blocks.OrderBy(b => b.SortOrder).ToList();
        var tex = _latexExportService.BuildSingleFileLatex(doc, blocks, doc.BibliographyEntries?.ToList() ?? new(), new LaTeXExportOptions());
        var cls = Lilia.Engines.Publishers.PublisherClasses.Canonical(LaTeXPreambleBuilder.ResolveClassName(doc));
        var installed = cls is null ? null : await Lilia.Engines.Publishers.PublisherClassVersions.InstalledAsync(cls);
        return Ok(Lilia.Engines.Publishers.PublisherCompliance.Check(doc, blocks, tex, installed));
    }

    /// <summary>
    /// The IEEE PDF check (publisher templates phase 3, 25 Oct 2026): compiles the document with
    /// pdfLaTeX, as Export PDF does, and reads the PDF against IEEE Xplore's PDF specification (version,
    /// fonts embedded, no security, image resolution; links and bookmarks are off for IEEE by
    /// construction). A compile, so seconds, not instant: the export page asks for it on a click.
    /// </summary>
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Check)]
    [HttpGet("pdf-check")]
    [RequireDocumentAccess(Permissions.Read)]
    public async Task<IActionResult> PdfCheck(Guid docId, CancellationToken ct)
    {
        var document = await _dbContext.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == docId, ct);
        if (document == null) return NotFound();
        try
        {
            var (pdf, _) = await _documentExportService.ExportToPdfWithEngineAsync(docId, "pdflatex", null, false);
            if (pdf == null || pdf.Length < 100 || !pdf.AsSpan(0, 4).SequenceEqual("%PDF"u8))
                return UnprocessableEntity(new { error = "no_pdf", message = "The document did not compile to a PDF; fix what the preview shows, then check again." });
            var facts = await IeeePdfCheck.ReadAsync(pdf, ct);
            var report = IeeePdfCheck.Judge(facts, document.PublisherProfile);
            return Ok(new
            {
                report.Profile, report.Status, report.Findings, report.GuidelinesUrl,
                spec = IeeePdfCheck.Spec,
                pdf = new { facts.Version, facts.Pages, facts.PageSize, fonts = facts.Fonts.Count, images = facts.Images.Count },
            });
        }
        catch (TaggedPdfUnavailableException notTaggable)
        {
            return UnprocessableEntity(new { message = notTaggable.Message, error = "accessible_pdf_unavailable" });
        }
        catch (Lilia.Engines.TexSafety.UnsafeLatexException unsafeLatex)
        {
            return UnprocessableEntity(new { error = "unsafe_latex", message = unsafeLatex.Message });
        }
    }

    /// <summary>
    /// Export document as a DOCX file. Free has 3 Word exports a calendar month (the owner, 4 Dec 2026): past them, 402
    /// <c>PLAN_EXPORT_LIMIT</c> with the date the next one is available; Pro and above and staff have no limit.
    /// </summary>
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Export)]
    [HttpGet("docx")]
    [Lilia.Api.Filters.RecordsExport("docx")]
    public async Task<IActionResult> ExportDocx(Guid docId)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { error = "No valid authentication token provided" });

        var document = await _documentService.GetDocumentAsync(docId, userId);
        if (document == null)
            return NotFound();

        await _entitlements.EnsureCanExportWordAsync(userId);

        _logger.LogInformation("[Export] DOCX export for document {DocId} by user {UserId}", docId, userId);

        var docxBytes = await _documentExportService.ExportToDocxAsync(docId);

        var sanitizedTitle = SanitizeFilename(document.Title);
        return File(docxBytes, "application/vnd.openxmlformats-officedocument.wordprocessingml.document", $"{sanitizedTitle}.docx");
    }

    /// <summary>
    /// Export document as a PDF file. Optional engine query param:
    /// "auto" (default — Typst with pdflatex fallback), "typst", or "pdflatex".
    /// <c>look</c> (a theme id) and <c>printSafe=true</c> (white paper, dark grounds to their light
    /// pair) change the look of this export only; the document keeps its own.
    /// <c>accessible=true</c>: the accessible PDF, tagged for screen readers: Typst's PDF/UA-1 for a document that
    /// compiles with Typst and has no maths (launch-bot #259, 19 Nov 2026), else LaTeX's PDF/UA-2 (TaggedPdf). The LaTeX
    /// one can take minutes, so its compile outlives the request: 202 with Retry-After while it runs, the PDF once it is done.
    /// </summary>
    [HttpGet("pdf")]
    [Lilia.Api.Filters.RecordsExport("pdf")]
    public async Task<IActionResult> ExportPdf(
        Guid docId,
        [FromQuery] string engine = "auto",
        [FromQuery] string? look = null,
        [FromQuery] bool printSafe = false,
        [FromQuery] bool accessible = false)
    {
        // An engine of its own, so the cache and the browser's copy keep it apart from the usual PDF.
        if (accessible) engine = "tagged";
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { error = "No valid authentication token provided" });

        var document = await _documentService.GetDocumentAsync(docId, userId);
        if (document == null)
            return NotFound();

        if (!string.IsNullOrWhiteSpace(look) && Lilia.Engines.Themes.ThemeAvailability.WhyUnavailable(look, document.LatexDocumentClass) is { } whyNot)
            return BadRequest(new { message = whyNot, error = "invalid_look" });
        // A theme this class cannot use (Exposition on article, Carnet or Gazette on beamer) is
        // refused as PUT refuses it, never printed as Classic in its place.
        if (!string.IsNullOrWhiteSpace(look) && Lilia.Engines.Themes.ThemeLock.WhyNot(document.LatexDocumentClass, look) is { } wrongClass)
            return BadRequest(new { message = wrongClass, error = "invalid_look" });

        // The version as an ETag (18 Oct): a browser or phone that already has this PDF gets 304 and
        // keeps its copy. Revalidated on every use (no-cache), private to the user.
        string? outputKey = null;
        if (HttpContext.RequestServices.GetService<DocumentVersions>() is { } versions
            && await versions.OfAsync(docId) is { } version)
        {
            // Watermarked (a document over its owner's per-document caps, 8 Dec 2026, #312) or clean: two PDFs of one
            // version, two ETags, so a copy of one is never kept for the other.
            var watermarked = HttpContext.RequestServices.GetService<DocumentCapLock>() is { } capLock
                && await capLock.OfAsync(docId, HttpContext.RequestAborted) is not null;
            outputKey = DocumentVersions.OutputKey(version, "pdf", engine, look, printSafe ? "print-safe" : null,
                watermarked ? "watermark" : null);
            var etag = "\"" + outputKey[..32] + "\"";
            Response.Headers.ETag = etag;
            Response.Headers.CacheControl = "private, no-cache";
            if (Request.Headers.IfNoneMatch.Any(v => v == etag))
            {
                Lilia.Core.Diagnostics.Timing.Mark("pdf.not modified");
                return StatusCode(StatusCodes.Status304NotModified);
            }
        }

        _logger.LogInformation("[Export] PDF export for document {DocId} by user {UserId} (engine={Engine}, look={Look}, printSafe={PrintSafe})",
            docId, userId, engine, look ?? "document", printSafe);

        // The compile stops when the browser goes away (the preview asks again after each edit), waits
        // for a slot at most a minute, and its place in line can be read with the preview's ticket
        // (CompileSlots, GET /api/compile/place).
        using var compileRequest = Lilia.Engines.CompileSlots.ForRequest(
            HttpContext.RequestAborted, CompileController.TicketOf(userId, Request.Headers[CompileController.TicketHeader]));
        try
        {
            (byte[] Pdf, string Engine) compiled;
            IReadOnlyList<string> problems = [];
            if (accessible)
            {
                var job = AccessibleJob(outputKey ?? $"{docId}|{engine}|{look}|{printSafe}", docId, engine, look, printSafe);
                var wait = TimeSpan.FromSeconds(HttpContext.RequestServices.GetService<IConfiguration>()?
                    .GetValue("Export:AccessibleWaitSeconds", 90d) ?? 90d);
                if (await Task.WhenAny(job, Task.Delay(wait, HttpContext.RequestAborted)) != job)
                {
                    Response.Headers.RetryAfter = AccessibleRetryAfterSeconds.ToString();
                    return StatusCode(StatusCodes.Status202Accepted, new
                    {
                        status = "preparing",
                        message = "Your accessible PDF is still being prepared. It takes longer than the usual PDF.",
                        retryAfterSeconds = AccessibleRetryAfterSeconds,
                    });
                }
                compiled = await job;
            }
            else if (bool.TryParse(Request.Query["download"], out var download) && download)
            {
                var job = DownloadJob(outputKey ?? $"{docId}|{engine}|{look}|{printSafe}|{userId}", docId, engine, look, printSafe);
                var wait = TimeSpan.FromSeconds(HttpContext.RequestServices.GetService<IConfiguration>()?
                    .GetValue("Export:PdfWaitSeconds", 60d) ?? 60d);
                if (await Task.WhenAny(job, Task.Delay(wait, HttpContext.RequestAborted)) != job)
                {
                    Response.Headers.RetryAfter = DownloadRetryAfterSeconds.ToString();
                    return StatusCode(StatusCodes.Status202Accepted, new
                    {
                        status = "preparing",
                        message = "Your PDF is still being made. A long document takes a few minutes.",
                        retryAfterSeconds = DownloadRetryAfterSeconds,
                    });
                }
                var made = await job;
                compiled = (made.Pdf, made.Engine);
                problems = made.Problems;
            }
            else
            {
                // The live preview of a very large document (4 Dec 2026, the tester's War and Peace, 12,044 blocks): a compile of
                // two minutes and more ran in the request and Cloudflare cut it at 100 s (524), after every edit. Above
                // Export:PreviewMaxBlocks (5,000) the preview says so at once; Export → PDF (download=true) runs as a job.
                var limit = HttpContext.RequestServices.GetService<IConfiguration>()?.GetValue("Export:PreviewMaxBlocks", 5000) ?? 5000;
                if (limit > 0 && HttpContext.RequestServices.GetService<Lilia.Infrastructure.Data.LiliaDbContext>() is { } db
                    && await db.Blocks.CountAsync(b => b.DocumentId == docId) is var blocks && blocks > limit)
                    return UnprocessableEntity(new
                    {
                        error = "too_large_to_preview",
                        message = $"This document has {blocks:N0} blocks, more than the live preview compiles ({limit:N0}). Use Export → PDF: it is made in the background.",
                        blocks,
                        limit,
                    });
                var made = await _documentExportService.ExportToPdfWithProblemsAsync(docId, engine, look, printSafe);
                compiled = (made.Pdf, made.Engine);
                problems = made.Problems;
            }
            var (pdfBytes, engineUsed) = compiled;
            if (pdfBytes == null || pdfBytes.Length < 100 || !pdfBytes.AsSpan(0, 4).SequenceEqual("%PDF"u8))
            {
                _logger.LogError("[Export] PDF for document {DocId} is empty or invalid ({Length} bytes) — tolerant compile produced no output", docId, pdfBytes?.Length ?? 0);
                return StatusCode(500, new { message = "LaTeX produced an empty PDF. The document body is likely unsupported (e.g. pure TikZ with vendor-custom .sty).", error = "PDF compilation produced empty output" });
            }
            // Hidden engine signal — used by E2E to assert the transparent
            // Typst path is taken when the document is in its supported set.
            // Users never see this; the editor surfaces a data-engine attr.
            Response.Headers["X-Render-Engine"] = engineUsed;
            // The errors LaTeX went past to make this PDF (#103, 14 Nov 2026): the preview says some text may be
            // missing, with LaTeX's lines. The lines are URL-encoded, one a line, so a header can carry them.
            if (problems.Count > 0)
            {
                Response.Headers["X-Compile-Problems"] = problems.Count(p => p.StartsWith('!')).ToString(System.Globalization.CultureInfo.InvariantCulture);
                Response.Headers["X-Compile-Problem-Lines"] = Uri.EscapeDataString(string.Join("\n", problems.Take(8)));
            }
            var sanitizedTitle = SanitizeFilename(document.Title);
            return File(pdfBytes, "application/pdf", $"{sanitizedTitle}.pdf");
        }
        catch (TaggedPdfUnavailableException notTaggable)
        {
            // About the document, not a server failure: the reason, as pdf-check gives it. It was a 500 with the same
            // message, logged as an error (launch-bot #257, 19 Nov 2026).
            _logger.LogInformation("[Export] Accessible PDF of {DocId} refused: {Reason}", docId, notTaggable.Message);
            return UnprocessableEntity(new { message = notTaggable.Message, error = "accessible_pdf_unavailable" });
        }
        catch (Lilia.Engines.TexSafety.UnsafeLatexException unsafeLatex)
        {
            // Refused by the sandbox's guard: about the document, not a server failure (18 Oct).
            _logger.LogInformation("[Export] PDF of {DocId} refused: {Reason}", docId, unsafeLatex.Message);
            return UnprocessableEntity(new { message = unsafeLatex.Message, error = "unsafe_latex" });
        }
        catch (LatexCompileException failed)
        {
            // LaTeX stopped on an error in the document and made no PDF: about the document, not a server failure, so 422
            // with LaTeX's own lines, which the preview shows. It was a 500 (TeX SE 770380, 5 Dec 2026: an unclosed \textit).
            _logger.LogInformation("[Export] PDF of {DocId} did not compile: {Reason}", docId, failed.Message);
            return UnprocessableEntity(new { message = failed.Message, error = "latex_compile_failed" });
        }
        catch (Lilia.Engines.CompileBusyException busy)
        {
            // Every slot stayed taken for a minute: the preview tries again by itself.
            _logger.LogWarning("[Export] PDF of {DocId} not compiled: {Running} compiling, {Waiting} waiting", docId, busy.Running, busy.Waiting);
            Response.Headers.RetryAfter = CompileController.RetryAfterSeconds.ToString();
            return StatusCode(StatusCodes.Status503ServiceUnavailable,
                new { message = busy.Message, error = "compile_busy", retryAfterSeconds = CompileController.RetryAfterSeconds });
        }
        catch (TimeoutException slow)
        {
            // A LaTeX pass ran past its time (DocumentExportService.PassTimeoutSeconds): said as that, not as a server
            // failure (4 Dec 2026, a 500 "Process timed out after 60s").
            _logger.LogWarning("[Export] PDF of {DocId} stopped: {Reason}", docId, slow.Message);
            return StatusCode(StatusCodes.Status504GatewayTimeout, new
            {
                message = "The PDF took too long to make and was stopped: LaTeX couldn't finish a document this long in time. " +
                          "Export it as LaTeX or EPUB, or export a part of it.",
                error = "pdf_timed_out",
            });
        }
        catch (OperationCanceledException) when (HttpContext.RequestAborted.IsCancellationRequested)
        {
            // Nobody is waiting for this PDF any more; its compile was stopped.
            _logger.LogInformation("[Export] PDF of {DocId} abandoned by the browser", docId);
            return StatusCode(499);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[Export] PDF compilation failed for document {DocId}", docId);
            // Return a JSON body so the frontend can display the error message
            // (PdfPreview.tsx reads response.json().message)
            return StatusCode(500, new { message = ex.Message, error = "PDF compilation failed" });
        }
    }

    /// <summary>
    /// Export document as Markdown.
    /// </summary>
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Export)]
    [HttpGet("markdown")]
    [Lilia.Api.Filters.RecordsExport("markdown")]
    public async Task<IActionResult> ExportMarkdown(Guid docId)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var document = await _documentService.GetDocumentAsync(docId, userId);
        if (document == null) return NotFound();

        var markdown = await _renderService.RenderToMarkdownAsync(docId);
        var bytes = Encoding.UTF8.GetBytes(markdown);
        return File(bytes, "text/markdown", $"{SanitizeFilename(document.Title)}.md");
    }

    /// <summary>
    /// Export document as LML (Lilia Markup Language) source.
    /// </summary>
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Export)]
    [HttpGet("lml")]
    [Lilia.Api.Filters.RecordsExport("lml")]
    public async Task<IActionResult> ExportLml(Guid docId)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var document = await _documentService.GetDocumentAsync(docId, userId);
        if (document == null) return NotFound();

        var lml = await _renderService.RenderToLmlAsync(docId);
        var bytes = Encoding.UTF8.GetBytes(lml);
        return File(bytes, "text/plain", $"{SanitizeFilename(document.Title)}.lml");
    }

    /// <summary>
    /// Export document as HTML — either a single .html file or a .zip bundle with images.
    /// </summary>
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Export)]
    [HttpGet("html")]
    [Lilia.Api.Filters.RecordsExport("html")]
    public async Task<IActionResult> ExportHtml(Guid docId, [FromQuery] bool bundleImages = false)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var document = await _documentService.GetDocumentAsync(docId, userId);
        if (document == null) return NotFound();

        var html = await _renderService.RenderToHtmlAsync(docId);
        var title = SanitizeFilename(document.Title);
        var htmlDocument = BuildHtmlExportWrapper(document, html);

        if (!bundleImages)
        {
            var bytes = Encoding.UTF8.GetBytes(htmlDocument);
            return File(bytes, "text/html", $"{title}.html");
        }

        // Build a ZIP: document.html + images/*
        var assets = await _dbContext.Assets
            .Where(a => a.DocumentId == docId)
            .ToListAsync();

        var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var htmlWithLocalImages = htmlDocument;
            foreach (var asset in assets)
            {
                var localPath = $"images/{asset.Id}{System.IO.Path.GetExtension(asset.FileName)}";
                // Rewrite references in the HTML to point to the bundled file
                if (!string.IsNullOrEmpty(asset.Url))
                {
                    htmlWithLocalImages = htmlWithLocalImages.Replace(asset.Url, localPath);
                }
                htmlWithLocalImages = htmlWithLocalImages.Replace($"/api/documents/{docId}/assets/{asset.Id}", localPath);

                // Add asset bytes to ZIP
                try
                {
                    await using var assetStream = await _storageService.DownloadAsync(asset.StorageKey);
                    var entry = archive.CreateEntry(localPath, CompressionLevel.Optimal);
                    await using var entryStream = entry.Open();
                    await assetStream.CopyToAsync(entryStream);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "[Export] Failed to bundle asset {AssetId} for document {DocId}", asset.Id, docId);
                }
            }

            var htmlEntry = archive.CreateEntry("document.html", CompressionLevel.Optimal);
            await using var htmlStream = htmlEntry.Open();
            await htmlStream.WriteAsync(Encoding.UTF8.GetBytes(htmlWithLocalImages));
        }
        ms.Position = 0;
        return File(ms, "application/zip", $"{title}.zip");
    }

    private string? GetUserId()
    {
        return User.FindFirst("sub")?.Value
            ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
    }

    // Strip OS-unsafe filename chars regardless of host platform.
    // Path.GetInvalidFileNameChars() returns only `/` and `\0` on Linux,
    // which is too lenient for filenames we send back to the browser
    // (the user may be on Windows / Android / iOS). Replace anything
    // in the cross-platform unsafe set + control chars + collapse
    // whitespace.
    private static readonly char[] InvalidFilenameChars =
        new[] { '<', '>', ':', '"', '/', '\\', '|', '?', '*', '\0' }
        .Concat(Enumerable.Range(1, 31).Select(c => (char)c))
        .ToArray();

    /// <summary>
    /// main.tex's bytes when the zip holds nothing else that compiling needs (a README aside); null
    /// otherwise. Leaves the stream at its start so the zip can still be sent.
    /// </summary>
    internal static byte[]? SoleMainTex(Stream zip)
    {
        if (!zip.CanSeek) return null;
        zip.Position = 0;
        byte[]? tex = null;
        using (var archive = new ZipArchive(zip, ZipArchiveMode.Read, leaveOpen: true))
        {
            var files = archive.Entries.Where(e => !e.FullName.EndsWith('/')).ToList(); // folders aren't files
            var others = files.Where(e => e.FullName is not "main.tex" and not "README.txt").ToList();
            var main = files.FirstOrDefault(e => e.FullName == "main.tex");
            if (main is not null && others.Count == 0)
            {
                using var ms = new MemoryStream();
                using (var s = main.Open()) s.CopyTo(ms);
                tex = ms.ToArray();
            }
        }
        zip.Position = 0;
        return tex;
    }

    private static string SanitizeFilename(string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return "document";
        var sanitized = new string(title
            .Select(c => InvalidFilenameChars.Contains(c) ? '_' : c)
            .ToArray());
        sanitized = System.Text.RegularExpressions.Regex.Replace(sanitized, @"\s+", "_");
        sanitized = sanitized.Trim('_', '.');
        return string.IsNullOrWhiteSpace(sanitized) ? "document" : sanitized;
    }

    /// <summary>
    /// Wrap the rendered block HTML in a complete HTML document with a
    /// visible title heading and minimum readable styling (LILIA-140).
    ///
    /// Before this change the wrapper emitted only <code>&lt;title&gt;</code>
    /// (browser-tab text) plus the raw blocks — no &lt;h1&gt;, no CSS,
    /// no margins. Users opening the export saw an unstyled wall of
    /// edge-to-edge text with no visible title and reported it as an
    /// "empty document". The fix is purely the wrapper; per-block HTML
    /// continues to come from <see cref="RenderService.RenderToHtmlAsync"/>.
    /// </summary>
    private static string BuildHtmlExportWrapper(Lilia.Core.DTOs.DocumentDto doc, string body)
    {
        // The browser tab's title is plain text: its maths as characters ("A 200 × 12 table", 4 Dec 2026), not "$200 \times 12$".
        var encodedTitle = System.Net.WebUtility.HtmlEncode(Lilia.Engines.TitleMaths.Plain(doc.Title ?? "Untitled"));
        // Sparse, opinion-light CSS — just enough to make the file
        // legible standalone. Anyone wanting branded styling should
        // open it in their own template; we don't impose tokens here
        // because the export is meant to be portable.
        var css = """
            :root { color-scheme: light dark; }
            body { font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, "Helvetica Neue", Arial, sans-serif; max-width: 760px; margin: 2.5rem auto; padding: 0 1.5rem; line-height: 1.6; color: #222; }
            h1.lilia-doc-title { font-size: 2rem; font-weight: 700; margin: 0 0 1.5rem; line-height: 1.25; }
            h2, h3, h4, h5, h6 { line-height: 1.3; }
            p { margin: 0.6em 0; }
            pre, code { font-family: "SFMono-Regular", Consolas, "Liberation Mono", monospace; font-size: 0.95em; }
            pre { background: #f5f5f5; padding: 0.75em 1em; border-radius: 4px; overflow-x: auto; }
            blockquote { border-left: 3px solid #ccc; padding-left: 1em; color: #555; margin: 0.8em 0; }
            figure { margin: 1.2em 0; text-align: center; }
            figure img { max-width: 100%; height: auto; }
            figcaption { font-size: 0.9em; color: #666; margin-top: 0.4em; }
            table { border-collapse: collapse; margin: 0.8em 0; }
            table th, table td { border: 1px solid #ccc; padding: 0.4em 0.7em; }
            .lilia-preview { max-width: none; }
            @media (prefers-color-scheme: dark) { body { background: #1a1a1a; color: #e0e0e0; } pre { background: #2a2a2a; } figcaption, blockquote { color: #aaa; } }
            """;
        // Equations used to arrive as literal "$a^2 + b^2 = c^2.$" because the
        // page carried no maths renderer of any kind. KaTeX now travels inside
        // the file — but only when there is something to typeset, since the
        // self-contained bundle weighs about 627 KB.
        // A document with a title block already renders its own title. Adding
        // one unconditionally printed it twice, one above the other, on every
        // export of a document that had one.
        // The document's name as that heading keeps its inline maths, by the rule every export reads a title with
        // (TitleMaths, API #751): set as the body's inline maths is, for KaTeX (4 Dec 2026). "Costs $5" stays text.
        var titleParts = Lilia.Engines.TitleMaths.Split(doc.Title ?? "Untitled");
        var headingTitle = string.Concat(titleParts.Select(p =>
        {
            var encoded = System.Net.WebUtility.HtmlEncode(p.Text);
            return p.IsMaths ? "<span class=\"inline-math\" data-latex=\"" + encoded + "\">$" + encoded + "$</span>" : encoded;
        }));
        var wrapperTitle = body.Contains("doc-title", StringComparison.Ordinal)
            ? ""
            : $"""<h1 class="lilia-doc-title">{headingTitle}</h1>""";

        var mathSupport = Lilia.Engines.KatexBundle.IsNeededFor(body) || (wrapperTitle.Length > 0 && titleParts.Any(p => p.IsMaths))
            ? Lilia.Engines.KatexBundle.Html
            : "";

        return $"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width,initial-scale=1">
              <title>{encodedTitle}</title>
              <style>{css}</style>
              {mathSupport}
            </head>
            <body>
              {wrapperTitle}
              {body}
            </body>
            </html>
            """;
    }

    /// <summary>A PDF download's compile for this key, started once in a scope of its own, detached from the request.</summary>
    private Task<(byte[] Pdf, string Engine, IReadOnlyList<string> Problems)> DownloadJob(string key, Guid docId, string engine, string? look, bool printSafe)
    {
        var scopes = HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>();
        var job = DownloadRunning.GetOrAdd(key, _ => Task.Run(async () =>
        {
            Lilia.Engines.CompileSlots.Detach();
            using var scope = scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IDocumentExportService>()
                .ExportToPdfWithProblemsAsync(docId, engine, look, printSafe);
        }));
        // A finished PDF is in the compile cache: gone at once. A failure stays two minutes for the next ask to read.
        _ = job.ContinueWith(async done =>
        {
            if (done.IsFaulted) await Task.Delay(TimeSpan.FromMinutes(2));
            DownloadRunning.TryRemove(new KeyValuePair<string, Task<(byte[] Pdf, string Engine, IReadOnlyList<string> Problems)>>(key, job));
        }, TaskScheduler.Default);
        return job;
    }

    /// <summary>The accessible PDF's compile for this key, started once in a scope of its own, detached from the request.</summary>
    private Task<(byte[] Pdf, string Engine)> AccessibleJob(string key, Guid docId, string engine, string? look, bool printSafe)
    {
        var scopes = HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>();
        var job = AccessibleRunning.GetOrAdd(key, _ => Task.Run(async () =>
        {
            Lilia.Engines.CompileSlots.Detach();
            using var scope = scopes.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IDocumentExportService>()
                .ExportToPdfWithEngineAsync(docId, engine, look, printSafe);
        }));
        // Gone once done: the PDF is then in the compile cache, and a failure may be retried.
        _ = job.ContinueWith(_ => AccessibleRunning.TryRemove(new KeyValuePair<string, Task<(byte[] Pdf, string Engine)>>(key, job)),
            TaskScheduler.Default);
        return job;
    }
}
