using Lilia.Api.Services;
using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Lilia.Engines;

namespace Lilia.Api.Controllers;

[ApiController]
[Route("api/documents/{docId:guid}/preview")]
[Authorize]
public class PreviewController : ControllerBase
{
    private readonly IRenderService _renderService;
    private readonly IPreviewCacheService _cacheService;
    private readonly IDocumentService _documentService;
    private readonly ITypstExportService _typstExporter;
    private readonly ITypstCompileService _typstCompiler;
    private readonly IDistributedCache _outputCache;
    private readonly LiliaDbContext _context;
    private readonly IDocumentImageStager _imageStager;
    private readonly ILogger<PreviewController> _logger;

    public PreviewController(
        IRenderService renderService,
        IPreviewCacheService cacheService,
        IDocumentService documentService,
        ITypstExportService typstExporter,
        ITypstCompileService typstCompiler,
        IDistributedCache outputCache,
        LiliaDbContext context,
        IDocumentImageStager imageStager,
        ILogger<PreviewController> logger)
    {
        _renderService = renderService;
        _cacheService = cacheService;
        _documentService = documentService;
        _typstExporter = typstExporter;
        _typstCompiler = typstCompiler;
        _outputCache = outputCache;
        _context = context;
        _imageStager = imageStager;
        _logger = logger;
    }

    private string? GetUserId()
    {
        var userId = User.FindFirst("sub")?.Value
            ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

        _logger.LogDebug(
            "[Preview] Auth check - IsAuthenticated: {IsAuth}, UserId: {UserId}, Claims: [{Claims}]",
            User.Identity?.IsAuthenticated ?? false,
            userId ?? "NULL",
            string.Join(", ", User.Claims.Select(c => $"{c.Type}={c.Value}"))
        );

        return userId;
    }

    /// <summary>
    /// Get the total page count for the document preview
    /// </summary>
    [HttpGet("page-count")]
    public async Task<ActionResult<PageCountResponse>> GetPageCount(Guid docId)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogDebug("[Preview] GET page-count for document {DocId}", docId);

        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("[Preview] Unauthorized: No user ID found in claims for document {DocId}", docId);
            return Unauthorized(new { error = "No valid authentication token provided" });
        }

        // Verify user has access to document
        var authTime = sw.ElapsedMilliseconds;
        var document = await _documentService.GetDocumentAsync(docId, userId);
        var docTime = sw.ElapsedMilliseconds;
        if (document == null)
        {
            _logger.LogWarning("[Preview] Document {DocId} not found or user {UserId} has no access", docId, userId);
            return NotFound();
        }

        var count = await _renderService.GetPageCountAsync(docId);
        var renderTime = sw.ElapsedMilliseconds;

        _logger.LogInformation("[Preview] page-count for {DocId}: auth={AuthMs}ms, doc={DocMs}ms, render={RenderMs}ms, total={TotalMs}ms",
            docId, authTime, docTime - authTime, renderTime - docTime, renderTime);
        return Ok(new PageCountResponse(count));
    }

    private void LogAuthHeader()
    {
        var authHeader = Request.Headers["Authorization"].FirstOrDefault();
        if (string.IsNullOrEmpty(authHeader))
        {
            _logger.LogWarning("[Preview] No Authorization header present in request");
        }
        else
        {
            var tokenPreview = authHeader.Length > 50
                ? authHeader.Substring(0, 50) + "..."
                : authHeader;
            _logger.LogDebug("[Preview] Authorization header: {TokenPreview}", tokenPreview);
        }
    }

    /// <summary>
    /// Get the sections (headings) for navigation
    /// </summary>
    [HttpGet("sections")]
    public async Task<ActionResult<SectionsResponse>> GetSections(Guid docId)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogDebug("[Preview] GET sections for document {DocId}", docId);

        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("[Preview] Unauthorized: No user ID found for sections request on {DocId}", docId);
            return Unauthorized(new { error = "No valid authentication token provided" });
        }

        var authTime = sw.ElapsedMilliseconds;
        var document = await _documentService.GetDocumentAsync(docId, userId);
        var docTime = sw.ElapsedMilliseconds;
        if (document == null)
        {
            _logger.LogWarning("[Preview] Document {DocId} not found for sections request", docId);
            return NotFound();
        }

        var sections = await _renderService.GetSectionsAsync(docId);
        var renderTime = sw.ElapsedMilliseconds;

        _logger.LogInformation("[Preview] sections for {DocId}: auth={AuthMs}ms, doc={DocMs}ms, render={RenderMs}ms, total={TotalMs}ms, count={Count}",
            docId, authTime, docTime - authTime, renderTime - docTime, renderTime, sections.Count);
        return Ok(new SectionsResponse(sections));
    }

    /// <summary>
    /// Get rendered HTML for a specific page
    /// </summary>
    [HttpGet("html")]
    public async Task<ActionResult<PreviewResponse>> GetHtmlPreview(
        Guid docId,
        [FromQuery] int page = 1)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _logger.LogDebug("[Preview] GET html page {Page} for document {DocId}", page, docId);

        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("[Preview] Unauthorized: No user ID found for HTML preview on {DocId}", docId);
            return Unauthorized(new { error = "No valid authentication token provided" });
        }

        var authTime = sw.ElapsedMilliseconds;
        var document = await _documentService.GetDocumentAsync(docId, userId);
        var docTime = sw.ElapsedMilliseconds;
        if (document == null)
        {
            _logger.LogWarning("[Preview] Document {DocId} not found for HTML preview", docId);
            return NotFound();
        }

        // Check cache first
        var cached = await _cacheService.GetCachedPreviewAsync(docId, "html", page);
        var cacheTime = sw.ElapsedMilliseconds;
        var cacheKey = $"preview:{docId}:html:page{page}";

        if (cached != null)
        {
            var totalPages = await _renderService.GetPageCountAsync(docId);
            _logger.LogInformation("[Preview] html (CACHED) for {DocId} page {Page}: auth={AuthMs}ms, doc={DocMs}ms, cache={CacheMs}ms, total={TotalMs}ms",
                docId, page, authTime, docTime - authTime, cacheTime - docTime, sw.ElapsedMilliseconds);
            return Ok(new PreviewResponse(
                cached,
                "html",
                page,
                totalPages,
                DateTime.UtcNow,
                cacheKey
            ));
        }

        // Render the page
        var content = await _renderService.RenderPageAsync(docId, page);
        var renderTime = sw.ElapsedMilliseconds;
        var pageCount = await _renderService.GetPageCountAsync(docId);
        var countTime = sw.ElapsedMilliseconds;

        // Cache the result
        await _cacheService.SetCachedPreviewAsync(docId, "html", content, page);
        var finalTime = sw.ElapsedMilliseconds;

        _logger.LogInformation("[Preview] html for {DocId} page {Page}: auth={AuthMs}ms, doc={DocMs}ms, cache-check={CacheMs}ms, render={RenderMs}ms, count={CountMs}ms, cache-set={CacheSetMs}ms, total={TotalMs}ms",
            docId, page, authTime, docTime - authTime, cacheTime - docTime, renderTime - cacheTime, countTime - renderTime, finalTime - countTime, finalTime);

        return Ok(new PreviewResponse(
            content,
            "html",
            page,
            pageCount,
            DateTime.UtcNow,
            cacheKey
        ));
    }

    /// <summary>
    /// Get the full document rendered as LaTeX
    /// </summary>
    /// <summary>
    /// The maths macros the editor renders this document with (18 Oct): Lilia's shortcuts, the
    /// siunitx stand-ins KaTeX needs, and the document's own preamble macros, which win. The PDF
    /// defines the same shortcuts (MathMacros.PreambleShortcuts), so the editor and the PDF agree.
    /// </summary>
    [HttpGet("math-macros")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> GetMathMacros(Guid docId)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized(new { error = "No valid authentication token provided" });
        var document = await _documentService.GetDocumentAsync(docId, userId);
        if (document == null) return NotFound();
        return Ok(new { macros = Lilia.Engines.MathMacros.ForEditor(document.CustomPreamble) });
    }

    [HttpGet("latex")]
    public async Task<ActionResult<PreviewResponse>> GetLatexPreview(Guid docId)
    {
        _logger.LogDebug("[Preview] GET latex for document {DocId}", docId);
        LogAuthHeader();

        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("[Preview] Unauthorized: No user ID found for LaTeX preview on {DocId}", docId);
            return Unauthorized(new { error = "No valid authentication token provided" });
        }

        var document = await _documentService.GetDocumentAsync(docId, userId);
        if (document == null)
        {
            _logger.LogWarning("[Preview] Document {DocId} not found for LaTeX preview", docId);
            return NotFound();
        }

        // Check cache first
        var cached = await _cacheService.GetCachedPreviewAsync(docId, "latex");
        var cacheKey = $"preview:{docId}:latex";

        if (cached != null)
        {
            Lilia.Core.Diagnostics.Timing.Mark("preview.cache hit");
            return Ok(new PreviewResponse(
                cached,
                "latex",
                null,
                null,
                DateTime.UtcNow,
                cacheKey
            ));
        }

        // Render the full document to LaTeX
        var content = await _renderService.RenderToLatexAsync(docId);

        // Cache the result
        await _cacheService.SetCachedPreviewAsync(docId, "latex", content);

        return Ok(new PreviewResponse(
            content,
            "latex",
            null,
            null,
            DateTime.UtcNow,
            cacheKey
        ));
    }

    /// <summary>
    /// Get the full document rendered as HTML (non-paginated)
    /// </summary>
    [HttpGet("html/full")]
    public async Task<ActionResult<PreviewResponse>> GetFullHtmlPreview(Guid docId)
    {
        _logger.LogDebug("[Preview] GET full html for document {DocId}", docId);
        LogAuthHeader();

        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId))
        {
            _logger.LogWarning("[Preview] Unauthorized: No user ID found for full HTML preview on {DocId}", docId);
            return Unauthorized(new { error = "No valid authentication token provided" });
        }

        var document = await _documentService.GetDocumentAsync(docId, userId);
        if (document == null)
        {
            _logger.LogWarning("[Preview] Document {DocId} not found for full HTML preview", docId);
            return NotFound();
        }

        // Check cache first
        var cached = await _cacheService.GetCachedPreviewAsync(docId, "html-full");
        var cacheKey = $"preview:{docId}:html-full";

        if (cached != null)
        {
            return Ok(new PreviewResponse(
                cached,
                "html",
                null,
                null,
                DateTime.UtcNow,
                cacheKey
            ));
        }

        // Render the full document
        var content = await _renderService.RenderToHtmlAsync(docId);

        // Cache the result
        await _cacheService.SetCachedPreviewAsync(docId, "html-full", content);

        return Ok(new PreviewResponse(
            content,
            "html",
            null,
            null,
            DateTime.UtcNow,
            cacheKey
        ));
    }

    /// <summary>
    /// Fast live-preview path via the Typst engine. Returns the
    /// document as SVG bytes (for inline rendering) or PDF (for
    /// download). Sub-second compile vs pdflatex's 8–30s, which is
    /// what makes Typst the live-preview engine — pdflatex stays the
    /// publication-export path.
    ///
    /// Falls back gracefully if the Typst binary is missing
    /// (TypstCompileService returns a Failure result; we surface it
    /// as a 503 with structured error so the editor can fall back to
    /// the slower pdflatex preview).
    ///
    /// User-facing UI never says "Typst" — this endpoint is the live-
    /// preview path, period. Engine selection happens server-side.
    /// </summary>
    // Typst draws no watermark: a document over its owner's per-document caps (8 Dec 2026, #312) gets its PDF from the
    // PDF export, watermarked; this preview is refused.
    [Lilia.Api.Filters.CapLocked(Lilia.Api.Services.DocumentCapLock.Refused.Export)]
    [HttpGet("typst")]
    public async Task<IActionResult> GetTypstPreview(
        Guid docId,
        [FromQuery] string format = "svg")
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId))
            return Unauthorized(new { error = "No valid authentication token provided" });

        var document = await _context.Documents
            .Where(d => d.Id == docId && d.OwnerId == userId)
            .FirstOrDefaultAsync();
        if (document == null) return NotFound();

        var blocks = await _context.Blocks
            .Where(b => b.DocumentId == docId)
            .OrderBy(b => b.SortOrder)
            .ToListAsync();

        // Load layout-dimension groups so the exporter can wrap the
        // right block runs in `#columns(N)`. Other dimensions are
        // ignored here — exporter only consults the layout dimension.
        var layoutGroups = await _context.BlockGroups
            .Where(g => g.DocumentId == docId && g.Dimension == BlockGroupDimensions.Layout)
            .Include(g => g.Memberships)
            .ToListAsync();

        // The document's own images, resolved and staged so the generator can
        // point at real files instead of drawing placeholder rectangles.
        var staged = await _imageStager.StageAsync(docId);

        // The entries first: the generator writes #bibliography only when references.bib will be there
        // (stored entries and the references written in bibliography blocks, as the LaTeX PDF reads them).
        var bibEntries = await _context.BibliographyEntries.AsNoTracking()
            .Where(e => e.DocumentId == docId)
            .ToListAsync();
        bibEntries.AddRange(BibliographyBlocks.Unstored(docId, blocks, bibEntries.Select(e => e.CiteKey)));

        var typstSource = _typstExporter.BuildTypstDocument(document, blocks, layoutGroups,
            new TypstExportOptions { LocalImagePaths = staged.Paths, TikzFigures = staged.Tikz, HasBibliography = bibEntries.Count > 0 });

        var outputFormat = format.ToLowerInvariant() switch
        {
            "pdf" => TypstOutputFormat.Pdf,
            "png" => TypstOutputFormat.Png,
            _ => TypstOutputFormat.Svg,
        };

        // Keyed on the hash of the generated source, not on the document id.
        //
        // That choice is what makes this correct without any invalidation
        // logic: an edit changes the source, which changes the hash, which is
        // a different key. There is no cache to invalidate and therefore no
        // way to serve a stale preview — the failure mode a docId-keyed cache
        // has to be constantly defended against.
        //
        // Building the source is in-memory string work; the compile is a
        // process spawn. Hashing the cheap half to decide whether to do the
        // expensive half is the whole trick, and it is what turns this from
        // click-to-compile into something that can be driven by typing.
        var etag = ComputeEtag(typstSource, outputFormat);
        var cacheKey = $"typst-preview:{etag}";

        // The browser already has these exact bytes. Nothing to compile, and
        // nothing to send.
        if (Request.Headers.IfNoneMatch.Any(v => v == etag))
        {
            Response.Headers.ETag = etag;
            Response.Headers["X-Typst-Cache"] = "not-modified";
            _logger.LogDebug("[Preview/typst] {DocId} not modified ({TotalMs}ms)", docId, sw.ElapsedMilliseconds);
            return StatusCode(StatusCodes.Status304NotModified);
        }

        var cachedOutput = await _outputCache.GetAsync(cacheKey);
        if (cachedOutput is { Length: > 0 })
        {
            _logger.LogInformation(
                "[Preview/typst] {DocId} served from cache in {TotalMs}ms (format={Format}, no compile)",
                docId, sw.ElapsedMilliseconds, outputFormat);
            Response.Headers.ETag = etag;
            Response.Headers["X-Typst-Cache"] = "hit";
            return File(cachedOutput, ContentTypeFor(outputFormat));
        }

        // The generated source ends in #bibliography("references.bib"), so the
        // file has to be beside it in the work dir. PreviewRenderService has
        // always passed it; this path did not, so any document with a
        // reference failed to compile with "file not found" and fell back —
        // silently, because the fallback works (2026-09-10).
        Dictionary<string, string>? assets = null;
        if (bibEntries.Count > 0)
        {
            assets = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["references.bib"] = BibTeXSerializer.SerializeForTypst(bibEntries),
            };
        }

        var result = await _typstCompiler.CompileAsync(typstSource, outputFormat, assets, staged.Files);

        if (!result.Success)
        {
            _logger.LogWarning("[Preview/typst] Compile failed for {DocId}: {Error}", docId, result.Error);
            // 503: temporary inability to render. Editor can fall back
            // to /html or /latex preview paths.
            return StatusCode(503, new
            {
                error = "Typst compile failed",
                detail = result.Error,
                fallback = "/api/documents/" + docId + "/preview/html",
            });
        }

        _logger.LogInformation(
            "[Preview/typst] {DocId} compiled in {ElapsedMs}ms (format={Format}, totalReq={TotalMs}ms)",
            docId, result.Elapsed.TotalMilliseconds, outputFormat, sw.ElapsedMilliseconds);

        // Short-lived on purpose. The key already guarantees freshness, so the
        // expiry is only about how much memory a burst of editing is allowed
        // to leave behind — every keystroke that changes the document mints a
        // new key, and the old ones become garbage immediately.
        await _outputCache.SetAsync(cacheKey, result.Output!, new DistributedCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10),
        });

        Response.Headers.ETag = etag;
        Response.Headers["X-Typst-Cache"] = "miss";
        Response.Headers["X-Typst-Compile-Ms"] = result.Elapsed.TotalMilliseconds.ToString("F0");
        return File(result.Output!, ContentTypeFor(outputFormat));
    }

    private static string ContentTypeFor(TypstOutputFormat format) => format switch
    {
        TypstOutputFormat.Pdf => "application/pdf",
        TypstOutputFormat.Png => "image/png",
        _ => "image/svg+xml",
    };

    /// <summary>
    /// A strong ETag over the generated Typst source and the requested output
    /// format.
    /// </summary>
    /// <remarks>
    /// The format has to be in the hash. Without it, asking for SVG and then
    /// PDF of an unedited document would produce the same tag, and the second
    /// request would be answered with the first one's bytes under the wrong
    /// content type.
    /// </remarks>
    internal static string ComputeEtag(string typstSource, TypstOutputFormat format)
    {
        var bytes = System.Text.Encoding.UTF8.GetBytes($"{format}\n{typstSource}");
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        return $"\"{Convert.ToHexString(hash)[..32].ToLowerInvariant()}\"";
    }
}
