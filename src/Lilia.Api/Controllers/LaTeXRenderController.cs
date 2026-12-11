using Lilia.Core.Blocks;
using Lilia.Api.Events.Common;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Lilia.Engines;

namespace Lilia.Api.Controllers;

[ApiController]
[Route("api/latex")]
[Authorize]
public class LaTeXRenderController : ControllerBase
{
    private readonly ILaTeXRenderService _latexService;
    private readonly IRenderService _renderService;
    private readonly IPreviewRenderService _previewRender;
    private readonly ICompilationQueueService _compilationQueue;
    private readonly IAuditService _audit;
    private readonly IValidationCacheService _validationCache;
    private readonly ILogger<LaTeXRenderController> _logger;
    private readonly IUnicodeShimService _unicodeShim;
    private readonly Lilia.Import.Services.IImportTelemetrySink _telemetry;
    private readonly Wolverine.IMessageBus _bus;

    public LaTeXRenderController(
        ILaTeXRenderService latexService,
        IRenderService renderService,
        IPreviewRenderService previewRender,
        ICompilationQueueService compilationQueue,
        IAuditService audit,
        IValidationCacheService validationCache,
        ILogger<LaTeXRenderController> logger,
        IUnicodeShimService unicodeShim,
        Lilia.Import.Services.IImportTelemetrySink telemetry,
        Wolverine.IMessageBus bus)
    {
        _latexService = latexService;
        _renderService = renderService;
        _previewRender = previewRender;
        _compilationQueue = compilationQueue;
        _audit = audit;
        _validationCache = validationCache;
        _logger = logger;
        _unicodeShim = unicodeShim;
        _telemetry = telemetry;
        _bus = bus;
    }

    /// <summary>
    /// Get compilation queue metrics.
    /// </summary>
    [HttpGet("metrics")]
    [Authorize(Policy = Lilia.Api.Security.AdminPolicy.Name)]
    public IActionResult GetMetrics()
    {
        return Ok(new
        {
            queueLength = _compilationQueue.QueueLength,
            activeCompilations = _compilationQueue.ActiveCompilations,
            cacheHitRate = Math.Round(_compilationQueue.CacheHitRate, 2),
            avgCompilationTimeMs = Math.Round(_compilationQueue.AvgCompilationTimeMs, 2)
        });
    }

    /// <summary>
    /// Render a full document's LaTeX to PDF.
    /// </summary>
    [HttpPost("{documentId:guid}/pdf")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> RenderDocumentPdf(Guid documentId)
    {
        try
        {
            var result = await _previewRender.RenderPdfAsync(documentId, HttpContext.RequestAborted);
            Response.Headers["X-Render-Engine"] = result.Engine;
            Response.Headers["X-Render-Ms"] = result.ElapsedMs.ToString();
            return File(result.Pdf, "application/pdf", $"document-{documentId}.pdf");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to render PDF for document {DocumentId}", documentId);
            await _audit.LogAsync("latex_render_error", "document", documentId.ToString(), new
            {
                format = "pdf",
                error = ex.Message
            });
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Which page each block landed on.
    ///
    /// <para>Read from the <c>.aux</c> LaTeX already writes, so it costs one
    /// compile and no PDF inspection. Three things want it: page markers in the
    /// block editor, bad-break detection (a heading stranded at the foot of a
    /// page, a figure pages away from its reference), and staleness detection on
    /// manual <c>@pagebreak</c> blocks — a manual break is positional, so it
    /// decays silently the moment anything above it changes, and this is what
    /// makes that visible instead.</para>
    ///
    /// <para>Advisory, not a layout oracle. A block that itself forces a page
    /// break reports the page before it, and a block LaTeX never shipped (an
    /// empty one, or content inside a discarded float) has no entry at all. An
    /// absent block is "unknown", never "page 0".</para>
    /// </summary>
    [HttpGet("{documentId:guid}/page-map")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> GetPageMap(Guid documentId)
    {
        try
        {
            var latex = await _renderService.RenderToLatexAsync(documentId);
            var (_, pageMap) = await _latexService.RenderToPdfWithPageMapAsync(latex);

            return Ok(new
            {
                pages = pageMap.Count == 0 ? 0 : pageMap.Values.Max(),
                blocks = pageMap.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to build page map for document {DocumentId}", documentId);
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Render the document, and if a table ran off the page, re-emit that table
    /// as a <c>longtable</c> and render again.
    ///
    /// <para><b>Compile and find out, rather than predict.</b> Whether a table
    /// fits cannot be computed up front — it depends on the font, the column
    /// widths, how cell content wraps, and what else is already on the page. Row
    /// count is a weak proxy that is wrong in both directions. So the first
    /// compile is the measurement.</para>
    ///
    /// <para>Only the tables that actually overflowed are converted. Converting
    /// the rest would restyle tables whose layout was already fine and discard
    /// their float placement for nothing.</para>
    ///
    /// <para><b>Two-column documents are left alone entirely.</b> longtable
    /// fails there with a hard error, not a warning, so "fixing" an overflowing
    /// table would turn a document that merely looks wrong into one that does
    /// not compile. The response says so rather than silently doing nothing.</para>
    /// </summary>
    [HttpPost("{documentId:guid}/pdf/auto-fit")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> RenderDocumentPdfAutoFit(Guid documentId)
    {
        try
        {
            var db = HttpContext.RequestServices.GetRequiredService<Lilia.Infrastructure.Data.LiliaDbContext>();
            var doc = await db.Documents
                .Include(d => d.Blocks)
                .FirstOrDefaultAsync(d => d.Id == documentId);
            if (doc == null) return NotFound();

            // Pass 1 — measure.
            var latex = await _renderService.RenderToLatexAsync(documentId);
            var firstPass = await _latexService.ValidateAsync(latex);

            // The overflow warnings carry "on input line N", but P0.2's
            // user-facing summary deliberately aggregates them and drops the
            // position. So attribution reads the raw log, not the summarised
            // warning list.
            var overflowLines = (firstPass.Log ?? "")
                .Split('\n')
                .Where(l => l.Contains(@"Overfull \vbox", StringComparison.Ordinal)
                         || l.Contains("Float too large for page", StringComparison.Ordinal))
                .ToArray();

            var offending = LatexLineMap.Parse(latex).BlocksNamedBy(overflowLines);

            // Only tables can become longtables. An overflowing figure or code
            // block is a real problem, but not this one's to solve.
            var tableIds = doc.Blocks
                .Where(b => offending.Contains(b.Id)
                         && string.Equals(b.Type, "table", StringComparison.OrdinalIgnoreCase))
                .Select(b => b.Id)
                .ToHashSet();

            if (tableIds.Count == 0)
            {
                var pdfAsIs = await _latexService.RenderToPdfTolerantAsync(latex);
                return File(pdfAsIs, "application/pdf", $"document-{documentId}.pdf");
            }

            if (!RenderService.SupportsLongtable(doc))
            {
                _logger.LogInformation(
                    "Document {DocumentId} has {Count} overflowing table(s) but is multi-column — "
                    + "longtable cannot be used there, so the tables are left as-is.",
                    documentId, tableIds.Count);

                var pdfMultiCol = await _latexService.RenderToPdfTolerantAsync(latex);
                Response.Headers["X-Autofit-Skipped"] = "multi-column";
                return File(pdfMultiCol, "application/pdf", $"document-{documentId}.pdf");
            }

            // Pass 2 — re-emit just those tables, and verify the fix took.
            var fixedLatex = await _renderService.RenderToLatexAsync(documentId, tableIds);
            var secondPass = await _latexService.ValidateAsync(fixedLatex);

            var stillOverflowing = (secondPass.Log ?? "").Contains("Float too large for page", StringComparison.Ordinal)
                || (secondPass.Log ?? "").Contains(@"Overfull \vbox", StringComparison.Ordinal);

            if (stillOverflowing)
            {
                // Report it rather than quietly shipping a PDF that is still
                // wrong. A remedy that did not work is worth knowing about — it
                // usually means the table is too WIDE, which longtable does not
                // address.
                _logger.LogWarning(
                    "Auto-fit converted {Count} table(s) in document {DocumentId} to longtable, "
                    + "but overflow persists — likely too wide rather than too tall.",
                    tableIds.Count, documentId);
            }

            var pdf = await _latexService.RenderToPdfTolerantAsync(fixedLatex);
            Response.Headers["X-Autofit-Tables"] = tableIds.Count.ToString();
            Response.Headers["X-Autofit-Resolved"] = stillOverflowing ? "false" : "true";
            return File(pdf, "application/pdf", $"document-{documentId}.pdf");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Auto-fit render failed for document {DocumentId}", documentId);
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Render a full document's LaTeX to PNG preview.
    /// </summary>
    [HttpPost("{documentId:guid}/png")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> RenderDocumentPng(Guid documentId, [FromQuery] int dpi = 150)
    {
        try
        {
            var latex = await _renderService.RenderToLatexAsync(documentId);
            var png = await _latexService.RenderToPngAsync(latex, dpi);
            return File(png, "image/png");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to render PNG for document {DocumentId}", documentId);
            await _audit.LogAsync("latex_render_error", "document", documentId.ToString(), new
            {
                format = "png",
                error = ex.Message
            });
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Render a single block's LaTeX to PNG.
    /// </summary>
    [HttpPost("block/{blockId:guid}/png")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> RenderBlockPng(Guid blockId, [FromQuery] int dpi = 150)
    {
        try
        {
            // Get block and render to LaTeX
            var block = await GetBlockAsync(blockId);
            if (block == null) return NotFound();

            var latex = _renderService.RenderBlockToLatex(block);
            var png = await _latexService.RenderBlockToPngAsync(latex, dpi: dpi);
            return File(png, "image/png");
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to render block {BlockId}", blockId);
            await _audit.LogAsync("latex_render_error", "block", blockId.ToString(), new
            {
                format = "png",
                error = ex.Message
            });
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Render arbitrary LaTeX source to PDF.
    /// </summary>
    [HttpPost("render")]
    // Arbitrary source from the caller, tied to no document. Nothing in the web app or the e2e suite
    // calls it (5 Oct 2026), so it is for admins until the user decides whether it should exist (A6).
    [Authorize(Policy = Lilia.Api.Security.AdminPolicy.Name)]
    public async Task<IActionResult> RenderRawLatex([FromBody] RenderLatexRequest request)
    {
        try
        {
            var result = request.Format switch
            {
                "pdf" => await _latexService.RenderToPdfAsync(request.Latex, request.Timeout),
                "png" => await _latexService.RenderToPngAsync(request.Latex, request.Dpi, request.Timeout),
                _ => await _latexService.RenderToPdfAsync(request.Latex, request.Timeout),
            };

            var contentType = request.Format == "png" ? "image/png" : "application/pdf";
            return File(result, contentType);
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Render a LaTeX formula to SVG. Supports caching via ETag.
    /// </summary>
    [HttpGet("svg")]
    [AllowAnonymous]
    [EnableRateLimiting("strict")]
    [ResponseCache(Duration = 86400)]
    public async Task<IActionResult> RenderSvg([FromQuery] string latex, [FromQuery] bool display = true)
    {
        if (string.IsNullOrWhiteSpace(latex))
            return BadRequest(new { error = "latex parameter is required" });

        // ETag for client-side caching
        var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes($"{latex}:{display}")
        ))[..16];

        if (Request.Headers.IfNoneMatch.ToString() == $"\"{hash}\"")
            return StatusCode(304);

        try
        {
            var svg = await _latexService.RenderToSvgAsync(latex, display);
            Response.Headers.ETag = $"\"{hash}\"";
            Response.Headers.CacheControl = "public, max-age=86400, immutable";
            return Content(svg, "image/svg+xml");
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Validate LaTeX source without rendering.
    /// </summary>
    [HttpPost("validate")]
    public async Task<IActionResult> ValidateLatex([FromBody] ValidateLatexRequest request)
    {
        var result = await _latexService.ValidateAsync(request.Latex);
        var (valid, error, warnings) = (result.Valid, result.Error, result.Warnings);

        if (!valid)
        {
            _logger.LogWarning("LaTeX validation failed: {Error}", error);
            await _audit.LogAsync("latex_validation_error", "latex", null, new
            {
                error,
                warnings,
                errorCategory = result.ParsedError?.Category,
                errorToken = result.ParsedError?.Token,
                latexPreview = request.Latex.Length > 500 ? request.Latex[..500] : request.Latex
            });
        }

        await PersistCompilationEvent(result, "validate");
        return Ok(new { valid, error, warnings });
    }

    /// <summary>
    /// Validate a single block's LaTeX.
    /// </summary>
    [HttpPost("block/{blockId:guid}/validate")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> ValidateBlock(Guid blockId)
    {
        var block = await GetBlockAsync(blockId);
        if (block == null) return NotFound();

        var latex = _renderService.RenderBlockToLatex(block);

        // ── Contextual validation (CONTEXTUAL-PER-BLOCK) ──────────────────────
        // Compile the block inside the DOCUMENT's REAL preamble (class, packages,
        // shims, layout, theorem envs, CustomPreamble) instead of a minimal
        // standalone article. This kills false "undefined macro / wrong class"
        // errors. Falls back to the minimal wrapper if the doc can't be loaded
        // so validation never hard-fails.
        var db = HttpContext.RequestServices.GetRequiredService<Lilia.Infrastructure.Data.LiliaDbContext>();
        var doc = await db.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == block.DocumentId);

        // Block content is the per-block hash component (unchanged semantics).
        var blockContentHash = _validationCache.ComputeHash(block);

        string fullLatex;
        string contentHash;   // value persisted into the content_hash column
        string engine;

        if (doc is null)
        {
            // Defensive fallback — minimal standalone wrapper, original behaviour.
            // Still dedupe: a block fragment that already carries its own
            // \documentclass (e.g. an import artifact) would otherwise collide
            // with the wrapper's and fail "Two \documentclass commands".
            engine = EngineDetector.Detect(latex).ToCli();
            fullLatex = Lilia.Engines.RenderService.DedupeDocumentClass(
                LaTeXPreamble.WrapForValidation(latex, engine.ParseEngine()));
            contentHash = blockContentHash;
        }
        else
        {
            // Counter-priming: emit \setcounter for this block's position so the
            // standalone display numbering matches the full document (N = count
            // of PRECEDING blocks of the relevant kind, same doc).
            var counterPriming = await BuildCounterPrimingAsync(db, block);

            // Engine: honour the doc's explicit engine, but bump up if the
            // assembled preamble+fragment needs lua/xelatex (e.g. fontspec).
            var explicitEngine = (doc.LatexEngine ?? "pdflatex").ParseEngine();
            // Build the preamble first so the detector sees imported packages too.
            var preamble = Lilia.Engines.RenderService.BuildPreambleForValidation(doc, explicitEngine);
            var detected = EngineDetector.Detect(preamble + "\n" + latex);
            var engineEnum = detected > explicitEngine ? detected : explicitEngine;
            // Preamble may flip engine (fontspec addendum), so rebuild under the
            // resolved engine before assembling the wrapper.
            preamble = Lilia.Engines.RenderService.BuildPreambleForValidation(doc, engineEnum);
            engine = engineEnum.ToCli();

            var assembled = preamble + "\n\\begin{document}\n" + counterPriming + "\n" + latex + "\n\\end{document}";
            // DedupeDocumentClass is the chokepoint: a stray \documentclass in the
            // block fragment would collide with the preamble's own otherwise.
            fullLatex = Lilia.Engines.RenderService.DedupeDocumentClass(assembled);

            // Combined cache key: block content + a hash of the doc CONTEXT
            // (preamble inputs + this block's counter position + rule version).
            // Editing the preamble or moving the block changes docContextHash →
            // every affected block's combined hash changes → re-validate; no
            // stale green. Reuses the existing content_hash column (no schema
            // change).
            var docContextHash = ComputeDocContextHash(doc, counterPriming);
            contentHash = CombineHashes(blockContentHash, docContextHash);
        }

        // Cache check: same combined hash + engine + rule version → skip compile.
        // Per-block validation is the hottest validation path (editor calls it
        // on every blur), so cache hits are the vast majority of traffic.
        // Cache key includes engine — same content cached separately
        // for pdflatex vs lualatex avoids stale "Undefined control
        // sequence \setmainfont" results sneaking in after an engine flip.
        var cached = await _validationCache.GetAsync(blockId, contentHash, engine);
        if (cached is not null)
        {
            return Ok(new
            {
                valid = cached.Status != "error",
                error = cached.ErrorMessage,
                warnings = cached.Warnings is null
                    ? Array.Empty<string>()
                    : System.Text.Json.JsonSerializer.Deserialize<string[]>(cached.Warnings.RootElement.GetRawText()) ?? Array.Empty<string>(),
                blockId,
                engine,
                cached = true,
                validatedAt = cached.ValidatedAt
            });
        }

        // Unicode shim: literal Greek/symbols/typography in prose (γ, ×, —, …)
        // abort pdflatex otherwise. Inject \newunicodechar mappings for the
        // characters actually present; surface any unmapped char as telemetry
        // so the catalog's coverage gaps stay visible.
        var shimResult = _unicodeShim.BuildShim(fullLatex);
        if (shimResult.HasShim)
        {
            fullLatex = _unicodeShim.Inject(fullLatex, shimResult.Shim);
        }
        if (shimResult.HasUnmapped)
        {
            foreach (var cp in shimResult.UnmappedCodepoints)
            {
                _telemetry.Record(new Lilia.Import.Services.ImportTelemetryRecord
                {
                    EventKind = "unmapped_unicode_char",
                    Severity = "warn",
                    SourceFormat = "latex",
                    TokenOrEnv = $"U+{cp:X4}",
                    SampleText = char.ConvertFromUtf32(cp),
                    BlockKindEmitted = block.Type,
                    SourceFileName = block.DocumentId.ToString(),
                });
            }
        }

        var result = await _latexService.ValidateAsync(fullLatex, engine);
        var (valid, error, warnings) = (result.Valid, result.Error, result.Warnings);
        // Launch-bot #34, retest 2 (13 Nov 2026): the document pass warned about \frac{a}{}, but the full
        // validation list builds its rows from each block's own validation, so the equation kept its green
        // tick. The block says it too now (ValidationCacheService.RuleVersion v4 drops the old results).
        if (DocumentCheckService.EmptyFractionLines(latex).Any())
            warnings = [.. warnings ?? [], EmptyFractionMessage];

        if (!valid)
        {
            _logger.LogWarning("Block {BlockId} LaTeX validation failed: {Error}", blockId, error);
            await _audit.LogAsync("latex_validation_error", "block", blockId.ToString(), new
            {
                error,
                warnings,
                errorCategory = result.ParsedError?.Category,
                errorToken = result.ParsedError?.Token,
                blockType = block.Type,
                latexPreview = latex.Length > 500 ? latex[..500] : latex
            });
        }

        await PersistCompilationEvent(result, "validate_block",
            documentId: block.DocumentId, blockId: blockId, blockType: block.Type);

        // Persist the freshly-computed result + invalidate older hashes for
        // this block so the table doesn't balloon with stale versions.
        var status = !valid ? "error" : (warnings?.Length > 0 ? "warning" : "valid");
        var warningsDoc = warnings is { Length: > 0 }
            ? System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(warnings))
            : null;
        await _validationCache.PersistAsync(new Core.Entities.BlockValidation
        {
            BlockId = blockId,
            DocumentId = block.DocumentId,
            ContentHash = contentHash,
            Status = status,
            ErrorMessage = error,
            Warnings = warningsDoc,
            Validator = engine,
            RuleVersion = ValidationCacheService.RuleVersion,
            ValidatedAt = DateTime.UtcNow,
        });
        // Await — fire-and-forget on a scoped service races the request scope
        // closing (DbContext gets disposed → transient failure exceptions).
        // Invalidate is a single DELETE, cost is negligible.
        await _validationCache.InvalidateOlderThanAsync(blockId, contentHash, ValidationCacheService.RuleVersion);

        return Ok(new { valid, error, warnings, blockId, engine, cached = false });
    }

    /// <summary>
    /// Document-level validation rollup. Aggregates cached per-block
    /// validation into a single counts DTO via one SQL statement — no
    /// row transits the app. Intended for the editor's document-health
    /// indicator.
    /// </summary>
    [HttpGet("{documentId:guid}/validation-rollup")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> GetValidationRollup(Guid documentId)
    {
        var rollup = await _validationCache.GetDocumentRollupAsync(documentId);
        return Ok(rollup);
    }

    /// <summary>
    /// List per-block validation errors + warnings for a document.
    /// Intended for a "what's broken?" panel and for triaging — caller
    /// gets block_id + status + error_message + validator + first
    /// warning. Scoped to the authenticated user's docs.
    /// </summary>
    [HttpGet("{documentId:guid}/validation-errors")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> ListValidationErrors(Guid documentId, CancellationToken ct)
    {
        var db = HttpContext.RequestServices.GetRequiredService<Lilia.Infrastructure.Data.LiliaDbContext>();
        var rows = await db.BlockValidations
            .AsNoTracking()
            .Where(v => v.DocumentId == documentId && v.Status != "valid")
            .OrderBy(v => v.Validator)
            .ThenByDescending(v => v.ValidatedAt)
            .Select(v => new
            {
                blockId = v.BlockId,
                status = v.Status,
                validator = v.Validator,
                errorMessage = v.ErrorMessage,
                validatedAt = v.ValidatedAt,
                contentHash = v.ContentHash,
            })
            .ToListAsync(ct);
        return Ok(rows);
    }

    /// <summary>
    /// Persist a client-side Typst validation result. The editor WASM
    /// Typst compiler catches syntax/type errors in &lt;150 ms; sending
    /// the verdict here lets the DB-driven cache reflect it alongside
    /// authoritative pdflatex results (two-tier #63).
    /// </summary>
    [HttpPost("block/{blockId:guid}/validate-typst")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> RecordTypstValidation(Guid blockId, [FromBody] RecordTypstValidationRequest req)
    {
        var block = await GetBlockAsync(blockId);
        if (block == null) return NotFound();

        var contentHash = _validationCache.ComputeHash(block);
        var warningsDoc = req.Warnings is { Length: > 0 }
            ? System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(req.Warnings))
            : null;
        var status = !req.Valid ? "error" : (req.Warnings?.Length > 0 ? "warning" : "valid");

        await _validationCache.PersistAsync(new Core.Entities.BlockValidation
        {
            BlockId = blockId,
            DocumentId = block.DocumentId,
            ContentHash = contentHash,
            Status = status,
            ErrorMessage = req.Error,
            Warnings = warningsDoc,
            Validator = "typst",
            RuleVersion = ValidationCacheService.RuleVersion,
            ValidatedAt = DateTime.UtcNow,
        });

        return Ok(new { blockId, contentHash, status, validator = "typst" });
    }

    /// <summary>
    /// Validate an entire document's LaTeX + check bibliography references.
    /// </summary>
    private const string EmptyFractionMessage = "A fraction has an empty part (like \\frac{a}{}): it prints a blank there.";

    // A document over its owner's per-document caps isn't checked (8 Dec 2026, #312): 402 PLAN_DOCUMENT_CAP.
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Check)]
    [HttpPost("{documentId:guid}/validate")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]
    public async Task<IActionResult> ValidateDocument(Guid documentId)
    {
        // By document version (18 Oct): an unchanged document's check is answered without rendering
        // or compiling; two checks at once share one. Only a successful answer is kept.
        if (HttpContext.RequestServices.GetService<DocumentVersions>() is { } versions
            && await versions.OfAsync(documentId) is { } version)
        {
            var key = DocumentVersions.OutputKey(version, "check");
            try
            {
                var (entry, hit) = await CompileCache.Checks.GetOrCompileAsync(key, async () =>
                {
                    var answer = await ValidateDocumentUncached(documentId);
                    if (answer is OkObjectResult ok)
                        return new CompileCache.Entry(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(ok.Value, CheckJson), "", "");
                    throw new UncachedAnswer(answer);
                });
                if (hit) Lilia.Core.Diagnostics.Timing.Mark("check.version hit");
                return File(entry.Pdf, "application/json; charset=utf-8");
            }
            catch (UncachedAnswer u) { return u.Answer; }
        }
        return await ValidateDocumentUncached(documentId);
    }

    private static readonly System.Text.Json.JsonSerializerOptions CheckJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    private sealed class UncachedAnswer(IActionResult answer) : Exception
    {
        public IActionResult Answer { get; } = answer;
    }

    // \citep/\citet keys count too. This matched plain \cite only, so a document citing entirely through natbib commands got
    // no missing-key warnings at all — the check silently passed on the citations most likely to be wrong.
    private static readonly System.Text.RegularExpressions.Regex CiteKeysRe = new(
        @"\\cite(?:p|t|author|year)?\*?\{([^}]+)\}", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// The cited keys no reference of the document holds, each with its block. The references are the stored bibliography
    /// and those written in its bibliography blocks, which the PDF prints too: an imported thebibliography's \bibitem
    /// entries, BibTeX pasted in a block, @cite[key] lines (BibliographyBlocks). Only the stored ones counted, so the check
    /// warned "Missing bibliography entry" for every citation of an imported thebibliography (11 Dec 2026, the blog's Prism
    /// and Overleaf examples) while the PDF printed [1, 2].
    /// </summary>
    internal static List<(string Key, Guid BlockId)> MissingCitations(Lilia.Core.Entities.Document doc)
    {
        var bibKeys = doc.BibliographyEntries.Select(e => e.CiteKey).ToHashSet(StringComparer.Ordinal);
        bibKeys.UnionWith(Lilia.Engines.BibliographyBlocks.Unstored(doc.Id, doc.Blocks, bibKeys).Select(e => e.CiteKey));
        var missing = new List<(string Key, Guid BlockId)>();
        foreach (var block in doc.Blocks)
        {
            var content = block.Content.RootElement;
            var text = content.ValueKind == System.Text.Json.JsonValueKind.Object && content.TryGetProperty("text", out var t)
                && t.ValueKind == System.Text.Json.JsonValueKind.String ? t.GetString() ?? "" : "";
            foreach (System.Text.RegularExpressions.Match match in CiteKeysRe.Matches(text))
                foreach (var key in match.Groups[1].Value.Split(',').Select(k => k.Trim()))
                    if (!bibKeys.Contains(key)) missing.Add((key, block.Id));
        }
        return missing;
    }

    private async Task<IActionResult> ValidateDocumentUncached(Guid documentId)
    {
        try
        {
            var db = HttpContext.RequestServices.GetRequiredService<Lilia.Infrastructure.Data.LiliaDbContext>();

            // Check for missing bibliography cite keys
            var doc = await db.Documents
                .Include(d => d.Blocks)
                .Include(d => d.BibliographyEntries)
                .FirstOrDefaultAsync(d => d.Id == documentId);

            var bibWarnings = new List<string>();
            var layoutWarnings = new List<string>();
            var refWarnings = new List<string>();
            // Every issue with the block it belongs to, where that is known: the
            // phone's Check document lists them and taps through to the block.
            var issues = new List<ValidationIssue>();
            if (doc != null)
            {
                foreach (var (key, blockId) in MissingCitations(doc))
                {
                    bibWarnings.Add($"Missing bibliography entry: \\cite{{{key}}}");
                    issues.Add(new ValidationIssue("warning", "citation", $"Missing bibliography entry: \\cite{{{key}}}", blockId.ToString()));
                }

                // Layout hints — fire only when the document is multi-column.
                // We flag figures/tables that don't explicitly span="page" AND
                // long-line code blocks that won't fit in a single column.
                if (doc.Columns >= 2)
                {
                    foreach (var block in doc.Blocks)
                    {
                        var c = block.Content.RootElement;
                        var type = block.Type.ToLowerInvariant();
                        if (type is "figure" or "table" or "image")
                        {
                            var span = c.TryGetProperty("span", out var sp) ? sp.GetString() ?? "column" : "column";
                            if (string.Equals(span, "column", StringComparison.OrdinalIgnoreCase))
                            {
                                layoutWarnings.Add($"[layout] {type} block may not fit a single column — consider setting span to page.");
                                issues.Add(new ValidationIssue("warning", "layout", $"This {type} may not fit a single column — consider setting span to page.", block.Id.ToString()));
                            }
                        }
                        else if (type == "code")
                        {
                            var code = c.TryGetProperty("code", out var cd) ? cd.GetString() ?? "" : "";
                            if (code.Split('\n').Any(line => line.Length > 80))
                            {
                                layoutWarnings.Add($"[layout] code block has lines >80 chars — will overflow in multi-column layout.");
                                issues.Add(new ValidationIssue("warning", "layout", "Code lines over 80 characters will overflow a column.", block.Id.ToString()));
                            }
                        }
                    }
                }
            }

            // A TikZ figure that does not draw is an issue on that block (the figure's own
            // compile, through the same cache as the canvas), whatever the whole document's
            // compile says: the author sees which figure, and on which line.
            var tikzWarnings = new List<string>();
            var tikzIssues = new List<object>();
            var tikzBlockIds = new List<string>();
            if (doc != null)
            {
                var tikz = HttpContext.RequestServices.GetService<ITikzFigureService>();
                var who = User.FindFirst("sub")?.Value
                    ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "anonymous";
                foreach (var block in doc.Blocks.OrderBy(b => b.SortOrder)
                             .Where(b => b.Type is "figure" or "image" && Lilia.Core.Blocks.TikzFigure.IsTikz(b.Content.RootElement)))
                {
                    if (tikz is null) break;
                    var drawn = await tikz.RenderAsync(doc, block, who, HttpContext.RequestAborted);
                    if (drawn.Error is not { Kind: "tex" } e) continue;
                    tikzWarnings.Add($"[tikz] {TikzErrors.Describe(e)}");
                    tikzIssues.Add(new { blockId = block.Id, kind = "tikz", message = e.Message, line = e.Line, excerpt = e.Excerpt });
                    issues.Add(new ValidationIssue("warning", "tikz", $"The figure does not draw: {TikzErrors.Describe(e)}", block.Id.ToString()));
                    tikzBlockIds.Add(block.Id.ToString());
                }
            }

            var latex = await _renderService.RenderToLatexAsync(documentId);
            var result = await _latexService.ValidateAsync(latex);
            var (valid, error, warnings) = (result.Valid, result.Error, result.Warnings);

            // A \ref to a label nothing defines is the reference defect that
            // actually costs the author: LaTeX sets "??" in the PDF and exits
            // successfully, so the compile says nothing and neither did we.
            // Duplicates go in for the same reason — LaTeX silently keeps the
            // last, so half the references point somewhere unintended. "Unused"
            // is deliberately left out: a label with no reference yet is a draft
            // in progress far more often than it is a mistake, and warning about
            // it would train authors to ignore the list.
            if (doc != null)
            {
                foreach (var problem in ReferenceIndex.Build(doc.Blocks).Problems)
                {
                    var first = problem.BlockIds.Count > 0 ? problem.BlockIds[0].ToString() : null;
                    if (problem.Kind == "dangling")
                    {
                        refWarnings.Add($"Reference to a label nothing defines: \\ref{{{problem.Key}}}");
                        issues.Add(new ValidationIssue("warning", "reference", $"Reference to a label nothing defines: \\ref{{{problem.Key}}}", first));
                    }
                    else if (problem.Kind == "duplicate")
                    {
                        refWarnings.Add($"Label defined {problem.BlockIds.Count} times, LaTeX keeps the last: {problem.Key}");
                        issues.Add(new ValidationIssue("warning", "reference", $"Label defined {problem.BlockIds.Count} times, LaTeX keeps the last: {problem.Key}", first));
                    }
                }
            }

            // Merge bibliography + layout + reference warnings with LaTeX warnings
            // The editor's Validate now panel reads these, not the document check (the bot's #34 retest,
            // 13 Nov 2026): a fraction with an empty part compiles and prints a blank.
            var fractionWarnings = DocumentCheckService.EmptyFractionLines(latex)
                .Select(_ => EmptyFractionMessage);
            var allWarnings = bibWarnings.Concat(layoutWarnings).Concat(refWarnings).Concat(tikzWarnings).Concat(fractionWarnings)
                .Concat(warnings).Distinct().ToArray();

            if (!valid || allWarnings.Length > 0)
            {
                _logger.LogWarning("Document {DocumentId} LaTeX validation: valid={Valid}, errors={Error}, warnings={WarningCount}",
                    documentId, valid, error, allWarnings.Length);
                await _audit.LogAsync("latex_validation_error", "document", documentId.ToString(), new
                {
                    valid,
                    error,
                    errorCategory = result.ParsedError?.Category,
                    errorToken = result.ParsedError?.Token,
                    warnings = allWarnings,
                    blockCount = doc?.Blocks.Count,
                    bibWarnings = bibWarnings.Count > 0 ? bibWarnings : null
                });
            }

            await PersistCompilationEvent(result, "validate_document", documentId: documentId);

            // Persist validation summary to document so it appears in the list view badge
            if (doc != null)
            {
                doc.ValidationErrorCount = valid ? 0 : 1;
                doc.ValidationWarningCount = allWarnings.Length;
                doc.ValidationCheckedAt = DateTime.UtcNow;
                await db.SaveChangesAsync();
            }

            // Compile metadata for the full-page validation view (§7). pdfTeX
            // writes "Output written on … (N pages, …)" — scrape it for an
            // accurate page count, falling back to the block-based heuristic.
            int? pageCount = null;
            var pageMatch = System.Text.RegularExpressions.Regex.Match(result.Log ?? "", @"Output written on .*?\((\d+) page");
            if (pageMatch.Success && int.TryParse(pageMatch.Groups[1].Value, out var pc)) pageCount = pc;
            else if (doc != null) { try { pageCount = await _renderService.GetPageCountAsync(documentId); } catch { /* heuristic only */ } }

            // Which block each positioned warning belongs to.
            //
            // P0.2 made overflow visible, but what it surfaces is "on input line
            // 391" — a line in a generated file the author has never seen and
            // cannot act on. The `% block:<id>` markers already in the assembled
            // document turn that back into a block, so the editor can point at
            // the table that is actually too tall.
            //
            // Warnings carrying no line number name nobody: several LaTeX
            // warnings genuinely have no position, and blaming whichever block
            // came last would point the author at innocent content.
            //
            // A deck's frame that doesn't fit names no input line: its warning
            // ("Frame 7 doesn't fit at this theme's size…") is placed in the
            // deck's source by the line beamer detected it at, so it is linked
            // to the slide block that wrote the frame.
            var blockIssues = valid
                ? FrameOverflow.InDocument(latex, result.Log)
                    .Select(f => new { blockId = f.BlockId?.ToString(), frame = f.Frame, message = FrameOverflow.Message(f.Frame) })
                    .ToArray()
                : [];
            var lineMap = LatexLineMap.Parse(latex);
            // The block the compile error stops in, from its "l.N" line: the phone's
            // Check document taps through to it (Olivia, 10 Oct). Null when the log
            // names no line, or the line is in the preamble, before any block.
            var errorBlockId = !valid && result.ParsedError?.LineNumber is int errLine
                ? lineMap.BlockAt(errLine)?.ToString()
                : null;
            foreach (var w in warnings.Distinct())
            {
                var m = System.Text.RegularExpressions.Regex.Match(w, @"on input line (\d+)");
                var at = m.Success && int.TryParse(m.Groups[1].Value, out var ln) ? lineMap.BlockAt(ln)?.ToString() : null;
                issues.Add(new ValidationIssue("warning", "latex", w, at));
            }
            foreach (var f in blockIssues.Where(i => i.blockId is not null))
                issues.Add(new ValidationIssue("warning", "frame", f.message, f.blockId));
            // The equation blocks with an empty fraction part, so the panel points at them (#34).
            var fractionBlockIds = DocumentCheckService.EmptyFractionLines(latex)
                .Select(l => lineMap.BlockAt(l)?.ToString()).OfType<string>().Distinct().ToArray();
            foreach (var id in fractionBlockIds)
                issues.Add(new ValidationIssue("warning", "equation", EmptyFractionMessage, id));
            if (!valid)
                issues.Insert(0, new ValidationIssue("error", "compile", FirstErrorLine(error), errorBlockId));

            var blocksWithWarnings = lineMap
                .BlocksNamedBy(allWarnings)
                .Select(id => id.ToString())
                .Concat(blockIssues.Where(i => i.blockId is not null).Select(i => i.blockId!))
                .Concat(tikzBlockIds)
                .Concat(fractionBlockIds)
                .Distinct()
                .ToArray();

            return Ok(new
            {
                valid,
                error,
                errorBlockId,
                issues = issues.Distinct().ToArray(),
                warnings = allWarnings,
                blocksWithWarnings,
                // Issues that belong to one block: a deck's frame that doesn't fit (kind "frame") and a
                // TikZ figure that doesn't draw (kind "tikz").
                blockIssues = blockIssues
                    .Select(i => (object)new { i.blockId, kind = "frame", i.frame, i.message })
                    .Concat(tikzIssues)
                    .Concat(fractionBlockIds.Select(id => (object)new { blockId = id, kind = "equation", message = EmptyFractionMessage }))
                    .ToArray(),
                durationMs = result.DurationMs,
                engine = string.IsNullOrEmpty(result.Engine) ? null : result.Engine,
                pageCount,
                log = result.Log
            });
        }
        catch (Exception ex)
        {
            return BadRequest(new { error = ex.Message });
        }
    }

    /// <summary>One issue from a document check: error or warning, what kind, and its block when known.</summary>
    private sealed record ValidationIssue(string Severity, string Kind, string Message, string? BlockId);

    /// <summary>The "! …" line of a LaTeX failure, without the "LaTeX compilation failed:" wrapper.</summary>
    public static string FirstErrorLine(string? error)
    {
        if (string.IsNullOrWhiteSpace(error)) return "The document does not compile.";
        var bang = error.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("! ") && !l.Contains("==> Fatal error"));
        return bang is null ? error.Split('\n')[0].Trim() : bang[2..].Trim();
    }

    private async Task<Lilia.Core.Entities.Block?> GetBlockAsync(Guid blockId)
    {
        var db = HttpContext.RequestServices.GetRequiredService<Lilia.Infrastructure.Data.LiliaDbContext>();
        return await db.Blocks.FindAsync(blockId);
    }

    // ── Contextual per-block validation helpers ──────────────────────────────

    /// <summary>
    /// Builds the deterministic \setcounter prefix that primes the block's
    /// display numbering to match its position in the full document. N = count
    /// of PRECEDING blocks (SortOrder &lt; this block's, same DocumentId) of the
    /// relevant kind. Kept to the common counters (equation/figure/table +
    /// section/subsection for headings + the theorem-family counter). Exotic
    /// counters are skipped on purpose. Returns "" when nothing to prime.
    /// </summary>
    /// <summary>
    /// Theorem-family environment names that are NOT backed by a numbered
    /// \newtheorem counter and therefore must never be counter-primed.
    /// `proof` is amsthm's built-in unnumbered environment.
    /// </summary>
    private static readonly HashSet<string> CounterlessTheoremTypes =
        new(StringComparer.OrdinalIgnoreCase) { "proof" };

    private static async Task<string> BuildCounterPrimingAsync(
        Lilia.Infrastructure.Data.LiliaDbContext db, Lilia.Core.Entities.Block block)
    {
        var type = block.Type.ToLowerInvariant();

        // Map block type → the counter it advances. Only the common counters.
        // heading is handled separately (depends on its level).
        string? counter = type switch
        {
            "equation" => "equation",
            "figure" or "image" => "figure",
            "table" => "table",
            "theorem" => null, // resolved below from theoremType
            _ => null,
        };

        // Theorem-family: the counter name is the (unstarred) environment name,
        // e.g. \begin{lemma} advances the `lemma` counter. Unnumbered theorems
        // (numbered:false) don't advance a counter — skip priming for those.
        if (type == "theorem")
        {
            var c = block.Content.RootElement;
            var numbered = !c.TryGetProperty("numbered", out var np) || np.ValueKind != System.Text.Json.JsonValueKind.False;
            if (numbered)
            {
                // Normalize to the lowercase env the preamble declares (the body
                // renders \begin{<normalized>}), so the primed counter name
                // matches — otherwise \setcounter{Theorem} fails "No counter
                // 'Theorem' defined".
                var theoremType = LaTeXPreamble.NormalizeTheoremEnv(
                    c.TryGetProperty("theoremType", out var tt) ? tt.GetString() : null);
                // `proof` is amsthm's built-in UNNUMBERED environment — it has no
                // LaTeX counter, so \setcounter{proof}{N} would crash compilation
                // with "No counter 'proof' defined". Skip priming for it (and any
                // theorem type that isn't backed by a numbered \newtheorem).
                counter = CounterlessTheoremTypes.Contains(theoremType) ? null : theoremType;
            }
        }

        // Heading: level 1 → section, level 2 → subsection. Deeper levels share
        // the subsection look in practice; we only prime the two common ones.
        if (type is "heading" or "header")
        {
            var c = block.Content.RootElement;
            var level = c.TryGetProperty("level", out var l) && l.ValueKind == System.Text.Json.JsonValueKind.Number ? l.GetInt32() : 1;
            counter = level switch { 1 => "section", 2 => "subsection", _ => null };
        }

        // A deck's slide (or an embed with its own frames), validated on its own: prime the frame
        // counter so a frame that doesn't fit is named by its number in the deck.
        if (type is "slide" or "embed")
        {
            var doc = await db.Documents.AsNoTracking()
                .Where(d => d.Id == block.DocumentId)
                .Select(d => new { d.LatexDocumentClass, d.CustomPreamble })
                .FirstOrDefaultAsync();
            if (doc is not null && Lilia.Engines.Themes.ThemeLock.IsBeamer(doc.LatexDocumentClass))
            {
                var earlier = await db.Blocks.AsNoTracking()
                    .Where(b => b.DocumentId == block.DocumentId && b.SortOrder < block.SortOrder)
                    .Where(b => new[] { "slide", "embed", "heading", "header" }.Contains(b.Type.ToLower()))
                    .ToListAsync();
                return $"\\setcounter{{framenumber}}{{{FrameOverflow.FramesBefore(earlier, doc.CustomPreamble)}}}";
            }
        }

        if (counter is null) return string.Empty;

        // Count preceding blocks of the SAME kind in the same document. We count
        // by the block Type set that maps to this counter so the priming matches
        // how the body renders. figure/image both advance `figure`.
        var kinds = counter switch
        {
            "figure" => new[] { "figure", "image" },
            _ => new[] { type },
        };

        var preceding = await db.Blocks
            .Where(b => b.DocumentId == block.DocumentId && b.SortOrder < block.SortOrder)
            .Where(b => kinds.Contains(b.Type.ToLower()))
            .CountAsync();

        // \setcounter{X}{N} → the block then renders as number N+1, matching its
        // position. For headings/theorems the same arithmetic holds.
        return $"\\setcounter{{{counter}}}{{{preceding}}}";
    }

    /// <summary>
    /// Hash of the document CONTEXT that affects how a block compiles +
    /// displays: preamble inputs + this block's counter-priming string + the
    /// rule version. Mixed into the per-block cache key so editing the preamble
    /// (or moving the block) misses the cache and forces re-validation.
    /// </summary>
    private static string ComputeDocContextHash(Lilia.Core.Entities.Document doc, string counterPriming)
    {
        var input = string.Join("|", new[]
        {
            doc.LatexDocumentClass ?? "",
            doc.LatexDocumentClassOptions ?? "",
            doc.LatexPackages ?? "",
            doc.CustomPreamble ?? "",
            doc.Look ?? "",
            doc.LatexEngine ?? "",
            counterPriming,
            ValidationCacheService.RuleVersion,
        });
        var bytes = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Combines the block-content hash with the doc-context hash into the single
    /// value persisted in the existing <c>content_hash</c> column — no schema
    /// change. Either component changing changes the combined key.
    /// </summary>
    private static string CombineHashes(string blockContentHash, string docContextHash)
    {
        var bytes = System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(blockContentHash + ":" + docContextHash));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    /// <summary>
    /// Persists a LaTeXCompilationEvent row for telemetry / error frequency analysis.
    /// Fire-and-forget — never throws.
    /// </summary>
    /// <summary>
    /// Hands the compile outcome to <see cref="PersistCompilationEventHandler"/>
    /// via Wolverine instead of writing it here.
    ///
    /// <para>What this used to be: <c>_ = Task.Run(async () => …)</c> opening a
    /// hand-rolled DI scope, because the request-scoped DbContext raced with the
    /// request's own SaveChangesAsync — "A second operation was started on this
    /// context instance". The scope isolation is now a property of message
    /// dispatch rather than something each call site has to remember, so that
    /// race cannot come back.</para>
    ///
    /// <para>The user id is still read here, before publishing, for the same
    /// reason it was read before Task.Run: <c>HttpContext</c> is not safe to
    /// touch once the request has ended.</para>
    ///
    /// <para>Not awaited on the request's critical path by design — the author
    /// has their compile result already, and telemetry must not add latency to
    /// it. Wolverine's local queue is buffered, so <c>PublishAsync</c> returns
    /// as soon as the message is queued.</para>
    /// </summary>
    private Task PersistCompilationEvent(
        LatexValidationResult result,
        string eventType,
        Guid? documentId = null,
        Guid? blockId = null,
        string? blockType = null)
    {
        var userId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
                  ?? User.FindFirst("sub")?.Value;

        return _bus.PublishAsync(new CompilationRecordedEvent(
            EventType: eventType,
            Success: result.Valid,
            WarningCount: result.Warnings.Length,
            DurationMs: result.DurationMs,
            DocumentId: documentId,
            BlockId: blockId,
            BlockType: blockType,
            ErrorRaw: result.ParsedError?.ErrorRaw,
            ErrorCategory: result.ParsedError?.Category,
            ErrorToken: result.ParsedError?.Token,
            ErrorLine: result.ParsedError?.LineNumber,
            UserId: userId)).AsTask();
    }
}

public record RenderLatexRequest(
    string Latex,
    string Format = "pdf",
    int Dpi = 150,
    int Timeout = 30
);

public record ValidateLatexRequest(string Latex);

public record RecordTypstValidationRequest(
    bool Valid,
    string? Error,
    string[]? Warnings
);
