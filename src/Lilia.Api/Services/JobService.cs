using Lilia.Api.Events.Common;
using System.Text.Json;
using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Import.Interfaces;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Lilia.Engines;

namespace Lilia.Api.Services;

public class JobService : IJobService
{
    private readonly LiliaDbContext _context;
    private readonly IDocumentService _documentService;
    private readonly IRenderService _renderService;
    private readonly IDocxImportService _docxImportService;
    private readonly IPdfParser? _pdfParser;
    private readonly IEntitlementService? _entitlements;
    private readonly OperationLog? _operations;
    private readonly ILatexParser _latexParser;
    private readonly ILmlTextParser _lmlTextParser;
    private readonly Lilia.Import.Services.ILatexProjectExtractor _latexProjectExtractor;
    private readonly IImportProgressService _progressService;
    private readonly IImportReviewService _reviewService;
    private readonly Wolverine.IMessageBus _bus;
    private readonly Lilia.Core.Interfaces.IStorageService _storage;
    private readonly ILogger<JobService> _logger;
    private readonly ILatexImportJobExecutor? _latexImportExecutor;
    /// <summary>Mathpix's /v3/text for a scanned page; null unless the PDF parser is Mathpix (PDF and scan import, 20 Nov 2026).</summary>
    private readonly IScanImageParser? _scanImageParser;
    /// <summary>
    /// The connector's credits, which every page read by Mathpix also costs (10 a page; the owner, 20 Nov 2026), on every
    /// route: the editor's upload, the drop page and the connector alike.
    /// </summary>
    private readonly Lilia.Api.Mcp.ConnectorAllowance? _credits;

    public JobService(
        LiliaDbContext context,
        IDocumentService documentService,
        IRenderService renderService,
        IDocxImportService docxImportService,
        IImportProgressService progressService,
        IImportReviewService reviewService,
        ILatexParser latexParser,
        ILmlTextParser lmlTextParser,
        Lilia.Import.Services.ILatexProjectExtractor latexProjectExtractor,
        Wolverine.IMessageBus bus,
        Lilia.Core.Interfaces.IStorageService storage,
        ILogger<JobService> logger,
        IPdfParser? pdfParser = null,
        IEntitlementService? entitlements = null,
        OperationLog? operations = null,
        ILatexImportJobExecutor? latexImportExecutor = null,
        IScanImageParser? scanImageParser = null,
        Lilia.Api.Mcp.ConnectorAllowance? credits = null)
    {
        _latexImportExecutor = latexImportExecutor;
        _scanImageParser = scanImageParser;
        _credits = credits;
        _entitlements = entitlements;
        _operations = operations;
        _context = context;
        _documentService = documentService;
        _renderService = renderService;
        _docxImportService = docxImportService;
        _progressService = progressService;
        _reviewService = reviewService;
        _latexParser = latexParser;
        _lmlTextParser = lmlTextParser;
        _latexProjectExtractor = latexProjectExtractor;
        _bus = bus;
        _storage = storage;
        _logger = logger;
        _pdfParser = pdfParser;
    }

    // Zip files start with "PK" (0x50 0x4B), base64-encoded that becomes "UEs".
    // Cheaper than decoding the full payload just to sniff the first two bytes.
    private static bool LooksLikeBase64Zip(string base64) =>
        !string.IsNullOrEmpty(base64) && base64.StartsWith("UEs", StringComparison.Ordinal);

    public async Task<List<JobListDto>> GetJobsAsync(string userId, string? status = null, string? jobType = null, int limit = 50, int offset = 0)
    {
        var query = _context.Jobs
            .Include(j => j.Document)
            .Where(j => j.UserId == userId);

        if (!string.IsNullOrWhiteSpace(status))
        {
            query = query.Where(j => j.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(jobType))
        {
            query = query.Where(j => j.JobType == jobType);
        }
        else
        {
            // A bulk import's chunks are its machinery, not the author's jobs: the file's own IMPORT job is listed.
            query = query.Where(j => j.JobType != JobTypes.ImportChunk);
        }

        var jobs = await query
            .OrderByDescending(j => j.CreatedAt)
            .Skip(offset)
            .Take(limit)
            .ToListAsync();

        return jobs.Select(j => new JobListDto(
            j.Id,
            j.DocumentId,
            j.Document?.Title,
            j.JobType,
            j.Status,
            j.Progress,
            j.SourceFormat,
            j.TargetFormat,
            j.SourceFileName,
            j.ErrorMessage,
            j.CreatedAt,
            j.CompletedAt
        )).ToList();
    }

    public async Task<JobDto?> GetJobAsync(Guid jobId, string userId)
    {
        var job = await _context.Jobs
            .Include(j => j.Document)
            .FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId);

        if (job == null) return null;

        // Client polls this endpoint as a SignalR fallback — include the
        // linked import review session id so the polling path can drive
        // navigation without a second round-trip. Cheap projection.
        var reviewSessionId = await _context.ImportReviewSessions
            .Where(s => s.JobId == jobId)
            .Select(s => (Guid?)s.Id)
            .FirstOrDefaultAsync();

        return MapToDto(job) with { ReviewSessionId = reviewSessionId };
    }

    public async Task<JobDto> CreateExportJobAsync(string userId, CreateExportJobDto dto)
    {
        // Verify document access
        var document = await _documentService.GetDocumentAsync(dto.DocumentId, userId);
        if (document == null)
        {
            throw new ArgumentException("Document not found");
        }

        var job = new Job
        {
            Id = Guid.NewGuid(),
            TenantId = userId,
            UserId = userId,
            DocumentId = dto.DocumentId,
            JobType = JobTypes.Export,
            // PENDING, not PROCESSING. The export no longer runs on this thread,
            // so claiming it is in progress before anything has picked it up
            // would be the same lie the Job table has always told.
            Status = JobStatus.Pending,
            Progress = 0,
            SourceFormat = "lilia",
            TargetFormat = dto.Format.ToLowerInvariant(),
            SourceFileName = document.Title,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.Jobs.Add(job);
        await _context.SaveChangesAsync();

        // Hand off and return. The endpoint already returns job info for
        // tracking and GET jobs/{id}/result already polls, so no API contract
        // changes — the request simply stops blocking for the whole export.
        await _bus.PublishAsync(new RunExportJobEvent(job.Id));

        return MapToDto(job);
    }

    /// <summary>
    /// Actually perform an export job. Was the body of
    /// <see cref="CreateExportJobAsync"/>, running inline on the request thread.
    ///
    /// <para>That had three consequences the <c>Job</c> row already claimed
    /// otherwise: the caller blocked for the whole export, nothing ever retried
    /// despite <c>RetryCount</c>/<c>MaxRetries</c>, and a restart mid-export left
    /// the row PROCESSING forever with no worker attached.</para>
    ///
    /// <para>Idempotent: refuses to start from a terminal status, so a redelivery
    /// after a restart or retry cannot double-write the result. Same rule as the
    /// import executor, and PROCESSING is likewise not terminal — it is
    /// indistinguishable from a run that died, and resuming those is the point.</para>
    /// </summary>
    public async Task RunExportJobAsync(Guid jobId, CancellationToken ct = default)
    {
        var job = await _context.Jobs.FirstOrDefaultAsync(j => j.Id == jobId, ct);
        if (job is null)
        {
            _logger.LogWarning("[Export] Job {JobId} not found — nothing to run", jobId);
            return;
        }

        if (job.Status is JobStatus.Completed or JobStatus.Cancelled)
        {
            _logger.LogInformation(
                "[Export] Job {JobId} is already {Status} — skipping duplicate delivery", jobId, job.Status);
            return;
        }

        var documentId = job.DocumentId
            ?? throw new InvalidOperationException($"Export job {jobId} has no document");

        var document = await _documentService.GetDocumentAsync(documentId, job.UserId)
            ?? throw new InvalidOperationException($"Document {documentId} not found for export job {jobId}");
        // Locked since the job was queued (8 Dec 2026, #312): a clean export, refused. A refusal, final: not retried.
        if (document.CapLock is { } capLocked)
        {
            job.Status = JobStatus.Failed;
            job.ErrorMessage = DocumentCapLock.Message(capLocked, DocumentCapLock.Refused.Export);
            job.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(ct);
            _logger.LogInformation("[Export] Job {JobId} refused: document {DocumentId} is over a per-document cap", jobId, documentId);
            return;
        }

        job.Status = JobStatus.Processing;
        job.StartedAt ??= DateTime.UtcNow;
        job.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync(ct);

        var dto = new CreateExportJobDto(documentId, job.TargetFormat ?? "");
        var userId = job.UserId;

        try
        {
            // Process export
            string content;
            string extension;

            switch (dto.Format.ToUpperInvariant())
            {
                case "LATEX":
                    content = await _renderService.RenderToLatexAsync(dto.DocumentId);
                    extension = "tex";
                    break;

                case "HTML":
                    content = await _renderService.RenderToHtmlAsync(dto.DocumentId);
                    extension = "html";
                    break;

                case "MARKDOWN":
                    // The same Markdown as the export endpoint (10 Nov 2026): this path had its own HTML-stripping
                    // converter, which missed block-written references, Kind~(label) and the natbib cites.
                    content = await _renderService.RenderToMarkdownAsync(dto.DocumentId);
                    extension = "md";
                    break;

                case "LML":
                    content = await RenderToLmlAsync(dto.DocumentId, userId);
                    extension = "lilia";
                    break;

                default:
                    throw new ArgumentException($"Unsupported format: {dto.Format}");
            }

            // Store result (for now, we'll store in metadata since we don't have file storage for exports)
            var safeTitle = SanitizeFilename(document.Title ?? "document");
            job.ResultFileName = $"{safeTitle}.{extension}";
            job.Status = JobStatus.Completed;
            job.Progress = 100;
            job.CompletedAt = DateTime.UtcNow;
            job.UpdatedAt = DateTime.UtcNow;
            job.Metadata = System.Text.Json.JsonDocument.Parse(
                System.Text.Json.JsonSerializer.Serialize(new { content })
            );

            await _context.SaveChangesAsync();

            _logger.LogInformation("[Export] Job {JobId} completed for document {DocumentId}", job.Id, dto.DocumentId);
        }
        catch (Exception ex)
        {
            job.Status = JobStatus.Failed;
            job.ErrorMessage = ex.Message;
            job.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            _logger.LogError(ex, "[Export] Job {JobId} failed for document {DocumentId}", job.Id, dto.DocumentId);

            // Rethrow so the queue sees the failure and its retry policy engages.
            // Swallowing here is what made RetryCount and MaxRetries decorative:
            // the row said FAILED and nothing ever looked at it again.
            throw;
        }
    }

    public async Task<JobDto> CreateImportJobAsync(string userId, CreateImportJobDto dto, Stream fileStream)
    {
        var job = new Job
        {
            Id = Guid.NewGuid(),
            TenantId = userId,
            UserId = userId,
            JobType = JobTypes.Import,
            Status = JobStatus.Pending,
            Progress = 0,
            SourceFormat = dto.Format.ToLowerInvariant(),
            TargetFormat = "lilia",
            SourceFileName = dto.FileName,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.Jobs.Add(job);
        await _context.SaveChangesAsync();

        // TODO: Implement actual import processing
        // For now, mark as pending - import would be processed by a background worker
        _logger.LogInformation("[Import] Job {JobId} created for file {FileName}", job.Id, dto.FileName);

        return MapToDto(job);
    }

    public async Task<ImportResultDto> CreateImportJobFromBase64Async(string userId, ImportRequestDto request)
    {
        // An import uses one of the month's imports and makes a document: both need room.
        if (_entitlements is not null) await _entitlements.EnsureCanImportAsync(userId);

        // Paste anything (lilia-launch-bot #60, 10 Nov 2026): AUTO reads LaTeX, Lilia text or Markdown
        // (plain text included) from the text itself.
        if (string.Equals(request.Format, "AUTO", StringComparison.OrdinalIgnoreCase))
            request = request with { Format = PasteFormat.Detect(request.Content) };

        // Calculate file size for progress tracking
        var fileSizeBytes = request.Content.Length * 3 / 4; // Approximate decoded size from base64

        var job = new Job
        {
            Id = Guid.NewGuid(),
            TenantId = userId,
            UserId = userId,
            JobType = JobTypes.Import,
            Status = JobStatus.Processing,
            Progress = 10,
            SourceFormat = request.Format.ToLowerInvariant(),
            TargetFormat = "lilia",
            SourceFileName = request.Filename,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.Jobs.Add(job);
        await _context.SaveChangesAsync();

        // Create progress tracker for SignalR updates
        var tracker = _progressService.CreateTracker(job.Id.ToString(), fileSizeBytes);

        try
        {
            Lilia.Core.Entities.Document? createdDocument = null;

            Guid? reviewSessionId = null;

            if (request.Format.ToUpperInvariant() == "DOCX")
            {
                // Report receiving phase
                await tracker.ReportReceivingAsync($"Receiving {request.Filename}...");

                // Decode base64 and save to temp file
                var bytes = Convert.FromBase64String(request.Content);
                var tempPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.docx");

                try
                {
                    await File.WriteAllBytesAsync(tempPath, bytes);

                    // Not a Word package → a 400 the author can read, and the job
                    // fails; it used to "succeed" as an empty document.
                    if (!Lilia.Import.Services.DocxImportService.IsWordPackage(tempPath))
                        throw new ArgumentException($"\"{request.Filename}\" isn't a Word document (.docx), so it can't be imported as one.");
                    // Zip-bomb limits, before the parser decompresses anything.
                    try { Lilia.Core.Security.SafeZip.VerifyFile(tempPath); }
                    catch (Lilia.Core.Security.UnsafeZipException ex)
                    {
                        _logger.LogWarning("DOCX {Filename} refused by zip limits: {Detail}", request.Filename, ex.Message);
                        throw new ArgumentException(ex.ForFile);
                    }

                    // Report parsing phase
                    await tracker.ReportParsingAsync("Parsing DOCX structure...");
                    job.Progress = 30;
                    await _context.SaveChangesAsync();

                    // Map DTO options to ImportOptions model
                    Lilia.Import.Models.ImportOptions? importOptions = null;
                    if (request.Options != null)
                    {
                        importOptions = new Lilia.Import.Models.ImportOptions
                        {
                            PreserveFormatting = request.Options.PreserveFormatting,
                            ExtractImages = request.Options.ImportImages,
                            ConvertEquationsToLatex = request.Options.AutoDetectEquations,
                            DetectHeadingsByFormatting = request.Options.SplitByHeadings,
                            AIOptions = new Lilia.Import.Models.AIImportOptions
                            {
                                BibliographyParsing = request.Options.ImportBibliography
                            }
                        };
                    }

                    // Use DOCX import service
                    var importResult = await _docxImportService.ImportAsync(tempPath, importOptions);

                    if (!importResult.Success || importResult.Document == null)
                    {
                        throw new InvalidOperationException(importResult.ErrorMessage ?? "Import failed - no document created");
                    }

                    // Report extraction completed
                    var elements = importResult.IntermediateDocument?.Elements ?? [];
                    tracker.SetTotalBlocks(elements.Count);
                    await tracker.ReportExtractingPagesAsync(1, "Extraction complete");

                    job.Progress = 60;
                    await _context.SaveChangesAsync();

                    // The document's own title (its Title paragraph or title property) before the file name (MCP-124).
                    var title = !string.IsNullOrWhiteSpace(request.Title)
                        ? request.Title
                        : importResult.IntermediateDocument?.Metadata.SourceTitle is { Length: > 0 } sourceTitle
                            ? sourceTitle
                            : Path.GetFileNameWithoutExtension(request.Filename);

                    // Build review blocks from intermediate elements using shared conversion
                    var reviewBlocks = await ConvertElementsToReviewBlocksAsync(elements, tracker);
                    reviewBlocks = WithWordTitleBlock(reviewBlocks, title, importResult.IntermediateDocument?.Metadata);

                    // Report saving phase
                    await tracker.ReportSavingAsync(1, reviewBlocks.Count);

                    // Serialize paragraph traces from the intermediate document
                    JsonElement? tracesJson = null;
                    var traces = importResult.IntermediateDocument?.ParagraphTraces;
                    if (traces != null && traces.Count > 0)
                    {
                        tracesJson = JsonSerializer.SerializeToElement(traces);
                    }

                    // Move DOCX to persistent storage for re-testing
                    string? persistentPath = null;
                    try
                    {
                        // Object storage, not the container filesystem — the
                        // latter is ephemeral on a containerised host, so
                        // "persistent storage for re-testing" was anything but.
                        // SourceFilePath holds the key now; nothing reads it back
                        // to open a file, so it stays what it always was: an
                        // opaque locator for the original upload.
                        persistentPath = $"imports/{job.Id}.docx";
                        await using (var docx = File.OpenRead(tempPath))
                        {
                            await _storage.UploadAsync(persistentPath, docx,
                                "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
                        }
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Import] Failed to save DOCX to persistent storage for job {JobId}", job.Id);
                    }

                    // Create review session instead of document + blocks
                    var sessionResult = await _reviewService.CreateSessionFromImportAsync(
                        userId, job.Id, title, reviewBlocks,
                        paragraphTraces: tracesJson,
                        sourceFilePath: persistentPath,
                        headingNumbering: importResult.IntermediateDocument?.Metadata.HeadingNumbering,
                        pageSetup: ImportReviewService.PageSetupJson(importResult.IntermediateDocument?.Metadata),
                        autoToc: false);

                    reviewSessionId = sessionResult.Session.Id;

                    await tracker.ReportSavingAsync(reviewBlocks.Count, reviewBlocks.Count);

                    _logger.LogInformation("[Import] Created review session {SessionId} with {BlockCount} blocks and {TraceCount} traces for job {JobId}",
                        reviewSessionId, reviewBlocks.Count, traces?.Count ?? 0, job.Id);

                    // If caller requested skip-review, auto-finalize immediately
                    if (request.SkipReview)
                    {
                        var finalizeResult = await _reviewService.FinalizeSessionAsync(
                            reviewSessionId.Value, userId, new FinalizeSessionDto(title, Force: true));
                        if (finalizeResult != null)
                        {
                            createdDocument = await _context.Documents.FindAsync(finalizeResult.Document.Id);
                            job.DocumentId = finalizeResult.Document.Id;
                            // 2026-04-24: do NOT null the reviewSessionId here.
                            // The frontend routes skip-review to /import-summary/
                            // {sessionId} so the user sees counts/quality
                            // before the editor; the summary endpoint still
                            // works after finalize (status = "imported"). The
                            // "Import" button there is idempotent via
                            // FinalizeSessionAsync and returns the existing
                            // document.
                            _logger.LogInformation("[Import] SkipReview: auto-finalized into document {DocId}", finalizeResult.Document.Id);
                        }
                    }

                    // Do NOT set job.DocumentId — that happens at finalize
                }
                finally
                {
                    // Clean up temp file (persistent copy already saved above)
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
            }
            else if (request.Format.ToUpperInvariant() == "PDF")
            {
                if (_pdfParser == null)
                    throw new InvalidOperationException("PDF import is not available. The MinerU service is not configured.");

                // Report receiving phase
                await tracker.ReportReceivingAsync($"Receiving {request.Filename}...");

                // Decode base64 and save to temp file
                var bytes = Convert.FromBase64String(request.Content);

                // PDF import is paid (the owner, 11 Nov 2026): each page is read by Mathpix, at a price. The plan is
                // checked before the PDF goes anywhere, by its pages, and fails closed without the plan service.
                // The exact count (pdfinfo, else the page tree), never the rough estimate, which read a 2-page PDF as 21: a
                // short PDF must not be refused (the review of API #670, 20 Nov 2026). Unreadable: checked as one page, sent to
                // Mathpix, and charged the pages Mathpix reports, up to what is left.
                var exactPages = PdfPages.Exact(bytes);
                var countKnown = exactPages is not null;
                var pdfPages = exactPages ?? 1;
                if (!countKnown)
                    _logger.LogWarning("[Import] The pages of {Filename} (job {JobId}) couldn't be counted before Mathpix: checked as 1 page, charged Mathpix's count up to what is left",
                        request.Filename, job.Id);
                if (_entitlements is null)
                    throw new InvalidOperationException("PDF import is not available: plans can't be checked.");
                await _entitlements.EnsureCanImportPdfAsync(userId, pdfPages);
                // And the credits its pages cost, before anything reaches Mathpix (20 Nov 2026).
                if (_credits is not null) await _credits.EnsureCreditsForPagesAsync(userId, pdfPages, image: false);

                var tempPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}.pdf");

                try
                {
                    await File.WriteAllBytesAsync(tempPath, bytes);

                    // Report parsing phase
                    await tracker.ReportParsingAsync("Parsing PDF with MinerU...");
                    job.Progress = 30;
                    await _context.SaveChangesAsync();

                    // Map DTO options to ImportOptions model
                    Lilia.Import.Models.ImportOptions? importOptions = null;
                    if (request.Options != null)
                    {
                        importOptions = new Lilia.Import.Models.ImportOptions
                        {
                            PreserveFormatting = request.Options.PreserveFormatting,
                            ExtractImages = request.Options.ImportImages,
                            ConvertEquationsToLatex = request.Options.AutoDetectEquations,
                            DetectHeadingsByFormatting = request.Options.SplitByHeadings,
                        };
                    }

                    // Use PDF parser (MinerU-backed)
                    ImportDocument importDocument;
                    try
                    {
                        importDocument = await _pdfParser.ParseAsync(tempPath, importOptions);
                    }
                    catch (Exception) when (MathpixCharged(_pdfParser) is { } charge)
                    {
                        // Mathpix took the PDF and bills its pages even though the import failed: they count against the
                        // plan, as Mathpix reported them or else as counted above (PDF and scan import, 20 Nov 2026).
                        await RecordPdfPagesAsync(userId, "pdf", charge.Pages ?? pdfPages, capToLeft: !countKnown);
                        throw;
                    }
                    // The pages read count against the plan's monthly PDF pages and the site's (Operations), as soon as
                    // they are read: an import that fails after this point has still cost them (20 Nov 2026).
                    await RecordPdfPagesAsync(userId, "pdf", importDocument.PageCount ?? pdfPages, capToLeft: !countKnown);

                    if (importDocument.LatexSource is { Length: > 0 } latexSource
                        && importDocument.LatexProjectZip is { Length: > 0 } texZip)
                    {
                        // Mathpix's LaTeX (tex.zip) goes through the LaTeX project import an uploaded Overleaf zip takes:
                        // the same parser, review and finalize, its figures stored as files. The Markdown path below is
                        // the fallback (PDF import via tex.zip, 19 Nov 2026).
                        var texTitle = !string.IsNullOrWhiteSpace(request.Title)
                            ? request.Title
                            : Path.GetFileNameWithoutExtension(request.Filename);
                        var keptPdf = await KeepImportedPdfAsync(job.Id, tempPath);
                        (reviewSessionId, createdDocument) = await ImportPdfAsLatexProjectAsync(
                            userId, job, request, texTitle, latexSource, texZip, keptPdf);
                    }
                    else
                    {
                        // Move PDF to persistent storage
                        var persistentPath = await KeepImportedPdfAsync(job.Id, tempPath);
                        (reviewSessionId, createdDocument) = await ImportReadPagesAsync(
                            userId, job, request, importDocument, persistentPath, tracker);
                    }

                }
                finally
                {
                    if (File.Exists(tempPath))
                    {
                        File.Delete(tempPath);
                    }
                }
            }
            else if (request.Format.ToUpperInvariant() == ScanImages.Format)
            {
                // A scanned page, JPEG or PNG: a photo of handwritten maths notes (PDF and scan import, 20 Nov 2026). Read by
                // Mathpix's /v3/text, then imported as a PDF's Markdown is. Told by its bytes, never its name; refused
                // before the plan is charged or anything leaves the machine.
                if (_scanImageParser == null)
                    throw new InvalidOperationException("Scan import is not available: the scan reader is not configured.");

                await tracker.ReportReceivingAsync($"Receiving {request.Filename}...");
                byte[] bytes;
                try { bytes = Convert.FromBase64String(request.Content); }
                catch (FormatException) { throw new ArgumentException("An image goes as base64: this isn't valid base64."); }
                if (bytes.Length > ScanImages.MaxBytes) throw new ArgumentException(ScanImages.TooLargeMessage);
                if (ScanImages.ContentType(bytes) is not { } contentType) throw new ArgumentException(ScanImages.NotAnImageMessage);

                // One image is one page against the plan's PDF pages, checked as a PDF's are: fails closed.
                if (_entitlements is null)
                    throw new InvalidOperationException("Scan import is not available: plans can't be checked.");
                await _entitlements.EnsureCanImportPdfAsync(userId, ScanImages.PagesPerImage);
                if (_credits is not null) await _credits.EnsureCreditsForPagesAsync(userId, ScanImages.PagesPerImage, image: true);

                var tempPath = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid()}{ScanImages.Extension(contentType)}");
                try
                {
                    await File.WriteAllBytesAsync(tempPath, bytes);
                    await tracker.ReportParsingAsync("Reading the scan...");
                    job.Progress = 30;
                    await _context.SaveChangesAsync();

                    ImportDocument importDocument;
                    try
                    {
                        importDocument = await _scanImageParser.ParseImageAsync(tempPath, contentType);
                    }
                    catch (Exception) when (MathpixCharged(_scanImageParser) is not null)
                    {
                        // Mathpix answered (an error, or no text): it bills the image all the same, so the page counts.
                        await RecordPdfPagesAsync(userId, "image", ScanImages.PagesPerImage);
                        throw;
                    }
                    // The page read counts against the plan's monthly PDF pages and the site's, as a PDF's pages do, as soon
                    // as it is read.
                    await RecordPdfPagesAsync(userId, "image", ScanImages.PagesPerImage);

                    // Read as a one-page PDF since 20 Nov 2026 (its figures cropped): its tex.zip as a LaTeX project, else its
                    // Markdown. The image isn't kept as the review's source file: the review's source viewer shows PDFs.
                    if (importDocument.LatexSource is { Length: > 0 } scanLatex && importDocument.LatexProjectZip is { Length: > 0 } scanZip)
                    {
                        var scanTitle = !string.IsNullOrWhiteSpace(request.Title) ? request.Title : Path.GetFileNameWithoutExtension(request.Filename);
                        (reviewSessionId, createdDocument) = await ImportPdfAsLatexProjectAsync(
                            userId, job, request, scanTitle, scanLatex, scanZip, keptPdf: null);
                    }
                    else
                    {
                        (reviewSessionId, createdDocument) = await ImportReadPagesAsync(
                            userId, job, request, importDocument, sourceFilePath: null, tracker);
                    }
                }
                finally
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
            }
            else if (request.Format.ToUpperInvariant() is "LATEX" or "LML" or "MARKDOWN")
            {
                // Overleaf ".zip" projects arrive base64-encoded (see
                // ImportDialog.tsx — zip content is readAsBase64 even for
                // LATEX format). Detect the "PK\x03\x04" magic bytes and
                // flatten the project into a single resolved .tex before
                // continuing on the existing text path.
                byte[]? projectZip = null;
                if (request.Format.ToUpperInvariant() == "LATEX" && LooksLikeBase64Zip(request.Content))
                {
                    try
                    {
                        var zipBytes = Convert.FromBase64String(request.Content);
                        projectZip = zipBytes;
                        var extracted = _latexProjectExtractor.Extract(zipBytes);
                        _logger.LogInformation(
                            "[Import] Flattened zip project {Filename} → main {Main}, {FileCount} files, {Notices} notices",
                            request.Filename, extracted.MainFileName, extracted.Files.Count, extracted.Notices.Count);
                        request = request with { Content = extracted.InlinedTex };
                        // TODO(v2): persist notices as ImportDiagnostic rows so the
                        // UI surfaces them in the review panel. For v1 they're
                        // only in logs.
                        foreach (var notice in extracted.Notices)
                            _logger.LogInformation("[Import:zip] {Notice}", notice);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "[Import] Failed to extract zip project {Filename}", request.Filename);
                        throw new InvalidOperationException(
                            "Could not extract the .tex project from this zip: " + ex.Message, ex);
                    }
                }

                // For LaTeX and LML, content is plain text
                var title = !string.IsNullOrWhiteSpace(request.Title)
                    ? request.Title
                    : Path.GetFileNameWithoutExtension(request.Filename);

                // Read first, then create the document: an import that never finished reading (a table that took the parser
                // minutes, the client long gone) left an empty document behind (launch-bot #176, 19 Nov 2026).
                // The same reading as the paste preview (PastedText, 11 Nov 2026): a Lilia JSON export or Lilia text,
                // Markdown or plain text, LaTeX (a full document or a fragment).
                var pasted = PastedText.WithLeadingH1AsTitle(await PastedText.ParseAsync(request.Content, request.Format, _latexParser, _lmlTextParser,
                    request.Options?.AutoDetectEquations ?? true, (ex, why) => _logger.LogWarning(ex, "[Import] {Why}", why)), request.Content);

                createdDocument = new Lilia.Core.Entities.Document
                {
                    Id = Guid.NewGuid(),
                    OwnerId = userId,
                    Title = title,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };

                _context.Documents.Add(createdDocument);
                await _context.SaveChangesAsync();

                job.Progress = 50;
                job.DocumentId = createdDocument.Id;

                if (pasted.Fallback is not null)
                    _logger.LogWarning("[Import] {Format} import fell back to a single {Block} block", pasted.Format, pasted.Fallback);

                // A title the text gives: LaTeX's \title always; Lilia text's when no title was asked for, or the
                // title is still the file's name.
                if (pasted.Title is { } textTitle
                    && (pasted.Format == "LATEX"
                        || string.IsNullOrWhiteSpace(request.Title)
                        || string.Equals(createdDocument.Title, Path.GetFileNameWithoutExtension(request.Filename), StringComparison.Ordinal)))
                    // LaTeX's is the name as text: "for\\Risk-Aware", "\thanks{…}" and "\textsuperscript{*}" were in the import
                    // reply and the documents list (launch-bot #226 retest, 19 Nov 2026). The title block keeps the LaTeX.
                    createdDocument.Title = pasted.Format == "LATEX" ? LatexImportJobExecutor.DocumentName(textTitle) : textTitle;

                var sortOrder = 0;
                // A Markdown file's front matter: its title, author and date as the new document's title block
                // (#106, 14 Nov 2026). LaTeX's \title, \author and \date too, as the upload import does: without the
                // block every paper imported here lost its authors, and an empty \date{} printed today's date
                // (launch-bot #143, 17 Nov 2026).
                var blocksToAdd = pasted.Format is "MARKDOWN" or "LATEX" && pasted.TitleBlock is { } frontTitle
                    ? new[] { frontTitle }.Concat(pasted.Blocks)
                    : pasted.Blocks;
                foreach (var block in blocksToAdd)
                {
                    _context.Blocks.Add(new Lilia.Core.Entities.Block
                    {
                        Id = Guid.NewGuid(),
                        DocumentId = createdDocument.Id,
                        Type = block.Type,
                        Content = PastedText.ContentJson(block),
                        SortOrder = sortOrder++,
                        Depth = block.Depth,
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    });
                }
                await _context.SaveChangesAsync();
                _logger.LogInformation("[Import] {Format} text read into {Count} blocks", pasted.Format, pasted.Blocks.Count);

                // The preamble and page setup, as the upload path keeps them at finalize: this path (the connector's
                // import_document) dropped them, so an imported paper lost its macros and TikZ libraries (10 Nov).
                if (pasted.Format == "LATEX" && !string.IsNullOrWhiteSpace(request.Content))
                    await _reviewService.ApplyLatexSourceAsync(createdDocument.Id, userId, request.Content, $"job {job.Id}");
                // A project zip's images and .bib as the document's assets and references, as the upload's finalize
                // does: through the connector they were left behind (the launch bot's Overleaf round trip, 18 Nov 2026).
                // The document exists: a failure here is logged, not the import's failure (launch-bot #241: an error reply, and
                // a retry made a second document).
                if (projectZip is not null)
                {
                    try { await _reviewService.StageZipProjectAsync(projectZip, createdDocument.Id, userId, DateTime.UtcNow); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _logger.LogWarning(ex, "[Import] The project's files could not all be stored with document {DocumentId}", createdDocument.Id);
                        _context.ChangeTracker.Clear();
                    }
                }
                // A Markdown file's header-includes, read as a preamble the same way: packages to the package list,
                // definitions to the custom preamble (#106: pandoc's isodate line never reached the PDF).
                else if (pasted.Format == "MARKDOWN" && pasted.PreambleLatex.Count > 0)
                    await _reviewService.ApplyLatexSourceAsync(createdDocument.Id, userId,
                        string.Join("\n", pasted.PreambleLatex) + "\n\\begin{document}\n\\end{document}\n", $"job {job.Id} (Markdown header-includes)");
            }
            else
            {
                throw new ArgumentException($"Unsupported import format: {request.Format}");
            }

            // Mark job as completed
            job.Status = JobStatus.Completed;
            job.Progress = 100;
            job.CompletedAt = DateTime.UtcNow;
            job.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            // Report completion via SignalR
            await tracker.ReportCompletedAsync(
                createdDocument?.Id.ToString(),
                createdDocument?.Title ?? request.Filename
            );

            _logger.LogInformation("[Import] Job {JobId} completed, created document {DocumentId}",
                job.Id, createdDocument?.Id);

            return new ImportResultDto(
                MapToDto(job),
                createdDocument != null
                    ? new ImportedDocumentInfoDto(createdDocument.Id, createdDocument.Title ?? "", createdDocument.CreatedAt)
                    : null,
                reviewSessionId
            );
        }
        catch (Exception ex)
        {
            job.Status = JobStatus.Failed;
            job.ErrorMessage = ex.Message;
            job.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync();

            // Report failure via SignalR
            await tracker.ReportFailedAsync(ex.Message);

            // A plan limit (a per-document cap at finalize, 7 Dec 2026, #312) is a refusal, not a failure.
            if (ex is QuotaExceededException) _logger.LogInformation("[Import] Job {JobId} refused: {Reason}", job.Id, ex.Message);
            else _logger.LogError(ex, "[Import] Job {JobId} failed", job.Id);
            throw;
        }
    }

    /// <summary>
    /// The imported PDF kept in object storage (<c>imports/{jobId}.pdf</c>), as the review's source file; null when
    /// storing failed (logged). A key in object storage, not a path on a filesystem that does not survive a redeploy.
    /// </summary>
    private async Task<string?> KeepImportedPdfAsync(Guid jobId, string tempPath)
    {
        try
        {
            var key = $"imports/{jobId}.pdf";
            await using (var pdf = File.OpenRead(tempPath))
            {
                await _storage.UploadAsync(key, pdf, "application/pdf");
            }
            return key;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Import] Failed to save PDF to persistent storage for job {JobId}", jobId);
            return null;
        }
    }

    /// <summary>What Mathpix billed for the parser's last read, or null when nothing reached it (PDF and scan import, 20 Nov 2026).</summary>
    private static MathpixCharge? MathpixCharged(object parser) => (parser as IMathpixCharge)?.LastCharge;

    /// <summary>
    /// Pages Mathpix read, against the plan's monthly PDF pages and the site's: an <c>import.pdf</c> operation, whose units
    /// <c>EntitlementService.PdfPagesThisMonthAsync</c> sums. <paramref name="format"/> says pdf or image. And their
    /// credits, 10 a page by default, from the day's allowance then packs (20 Nov 2026). Mathpix's own count when it gave
    /// one, even above the count from the file: that is what it billed. With <paramref name="capToLeft"/> (a PDF whose pages
    /// couldn't be counted before Mathpix, so the pre-check asked for one page), the pages stop at what the month has left
    /// and the credits at what the author has, never below zero (the review of API #670, 20 Nov 2026).
    /// </summary>
    private async Task RecordPdfPagesAsync(string userId, string format, int pages, bool capToLeft = false)
    {
        if (capToLeft && _entitlements is not null && await _entitlements.PdfPagesLeftThisMonthAsync(userId) is { } left)
            pages = Math.Min(pages, Math.Max(1, left));
        if (_operations is not null)
            await _operations.RecordAsync(userId, null, "import.pdf", "screens", format, pages);
        if (_credits is not null)
        {
            try { await _credits.ChargePagesAsync(userId, pages, capToAvailable: capToLeft); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "[Import] Could not charge {Pages} page(s) of credits to {UserId}", pages, userId);
            }
        }
    }

    /// <summary>
    /// Pages Mathpix read as Markdown (a PDF without a usable tex.zip, or a scanned image) into a review session; with
    /// <c>SkipReview</c> (the connector, its drop page) finalized at once into the document, as Word's and the tex.zip's
    /// are. Before, a PDF that fell back to the Markdown made only a review, so the connector answered "no document"
    /// (PDF and scan import, 20 Nov 2026).
    /// </summary>
    private async Task<(Guid SessionId, Lilia.Core.Entities.Document? Document)> ImportReadPagesAsync(
        string userId, Job job, ImportRequestDto request, ImportDocument importDocument, string? sourceFilePath, ImportProgressTracker tracker)
    {
        var elements = importDocument.Elements;
        tracker.SetTotalBlocks(elements.Count);
        await tracker.ReportExtractingPagesAsync(1, "Extraction complete");

        job.Progress = 60;
        await _context.SaveChangesAsync();

        var title = !string.IsNullOrWhiteSpace(request.Title)
            ? request.Title
            : !string.IsNullOrWhiteSpace(importDocument.Title)
                ? importDocument.Title
                : Path.GetFileNameWithoutExtension(request.Filename);

        // Build review blocks from intermediate elements using shared conversion
        var reviewBlocks = await ConvertElementsToReviewBlocksAsync(elements, tracker);

        // Report saving phase
        await tracker.ReportSavingAsync(1, reviewBlocks.Count);

        var sessionResult = await _reviewService.CreateSessionFromImportAsync(
            userId, job.Id, title, reviewBlocks,
            sourceFilePath: sourceFilePath,
            rawImportData: importDocument.RawImportData);
        var sessionId = sessionResult.Session.Id;
        // Mathpix's reading made safe before anyone sees or finalizes it: no unsettable symbol in a formula, no figure id
        // in the text (figures in imported scans, 20 Nov 2026).
        await ScanImportCleanup.ApplyAsync(_context, sessionId, _logger);

        await tracker.ReportSavingAsync(reviewBlocks.Count, reviewBlocks.Count);

        _logger.LogInformation("[Import] Created {Format} review session {SessionId} with {BlockCount} blocks for job {JobId}",
            request.Format, sessionId, reviewBlocks.Count, job.Id);

        Lilia.Core.Entities.Document? document = null;
        if (request.SkipReview
            && await _reviewService.FinalizeSessionAsync(sessionId, userId, new FinalizeSessionDto(title, Force: true)) is { } finalized)
        {
            document = await _context.Documents.FindAsync(finalized.Document.Id);
            job.DocumentId = finalized.Document.Id;
            _logger.LogInformation("[Import] SkipReview: auto-finalized {Format} import into document {DocId}", request.Format, finalized.Document.Id);
        }
        return (sessionId, document);
    }

    /// <summary>
    /// A PDF that Mathpix turned into a LaTeX project (tex.zip), imported as an uploaded Overleaf zip is
    /// (<c>ImportsController.UploadLatex</c>): the zip kept as <c>imports/{jobId}.zip</c>, where finalize stores its
    /// figures and .bib on the document; an import definition and a review session holding the flattened .tex; then
    /// the LaTeX import job (<see cref="ILatexImportJobExecutor"/>), run here rather than queued, since the PDF import
    /// answers with a review ready to open. The session says "pdf", so the review is titled as a PDF import
    /// (PDF import via tex.zip, 19 Nov 2026).
    /// </summary>
    private async Task<(Guid SessionId, Lilia.Core.Entities.Document? Document)> ImportPdfAsLatexProjectAsync(
        string userId, Job job, ImportRequestDto request, string title, string latexSource, byte[] texZip, string? keptPdf)
    {
        var sessionId = await StagePdfAsLatexProjectAsync(userId, job, request, title, latexSource, texZip, keptPdf);

        var staged = await _context.ImportReviewSessions.AsNoTracking()
            .Where(s => s.Id == sessionId)
            .Select(s => new { s.DocumentId })
            .FirstAsync();
        var documentId = staged.DocumentId;

        // No review asked for and the import wasn't clean enough to finalize itself: finalized anyway, as Word's is.
        if (documentId is null && request.SkipReview)
            documentId = (await _reviewService.FinalizeSessionAsync(sessionId, userId, new FinalizeSessionDto(title, Force: true)))?.Document.Id;

        Lilia.Core.Entities.Document? document = null;
        if (documentId is { } id)
        {
            document = await _context.Documents.FindAsync(id);
            job.DocumentId = id;
        }

        _logger.LogInformation("[Import] PDF imported from its tex.zip: review session {SessionId}, document {DocumentId}, job {JobId}",
            sessionId, documentId, job.Id);
        return (sessionId, document);
    }

    /// <summary>
    /// The staging half of <see cref="ImportPdfAsLatexProjectAsync"/>, shared with bulk import's chunks (21 Nov 2026): the
    /// tex.zip kept as <c>imports/{jobId}.zip</c>, the definition and review session, the LaTeX import run, and the cleanup
    /// of Mathpix's reading. Returns the review session, staged and not finalized.
    /// </summary>
    private async Task<Guid> StagePdfAsLatexProjectAsync(
        string userId, Job job, ImportRequestDto request, string title, string latexSource, byte[] texZip, string? keptPdf)
    {
        if (_latexImportExecutor is null)
            throw new InvalidOperationException("PDF import is not available: the LaTeX import is not configured.");

        // Without the zip the text still imports; finalize then has no figures to store, as for a lost upload zip.
        try
        {
            using var zipStream = new MemoryStream(texZip);
            await _storage.UploadAsync($"imports/{job.Id}.zip", zipStream, "application/zip");
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Import] Failed to keep the PDF's tex.zip for job {JobId}; its figures won't be stored", job.Id);
        }

        var now = DateTime.UtcNow;
        var definitionId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        // The definition says "latex": its source is the .tex, and finalize reads it to keep the preamble.
        var definition = new ImportDefinition
        {
            Id = definitionId,
            OwnerId = userId,
            SourceFileName = request.Filename,
            SourceFormat = "latex",
            RawSource = latexSource,
            CreatedAt = now,
        };
        var session = new ImportReviewSession
        {
            Id = sessionId,
            DefinitionId = definitionId,
            JobId = job.Id,
            OwnerId = userId,
            DocumentTitle = title,
            Status = "parsing",
            // A scan's review says so (the web's review page knows "image" since web #716).
            SourceFormat = request.Format.Equals(ScanImages.Format, StringComparison.OrdinalIgnoreCase) ? "image" : "pdf",
            SourceFilePath = keptPdf,
            RawImportData = latexSource,
            // Never finalized by the LaTeX import itself: the cleanup below runs first, then this method finalizes when no
            // review was asked (20 Nov 2026).
            AutoFinalizeEnabled = false,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now.AddDays(30),
        };
        _context.ImportDefinitions.Add(definition);
        _context.ImportReviewSessions.Add(session);
        await _context.SaveChangesAsync();
        // The job writes the session with SQL updates: a tracked copy would keep "parsing" for the finalize below.
        _context.Entry(session).State = EntityState.Detached;
        _context.Entry(definition).State = EntityState.Detached;

        await _latexImportExecutor.RunAsync(job.Id, sessionId);
        await ScanImportCleanup.ApplyAsync(_context, sessionId, _logger);
        return sessionId;
    }

    public async Task<(Guid SessionId, IReadOnlyList<Guid> BlockIds)> ImportPdfChunkIntoDocumentAsync(
        string userId, string fileName, Guid documentId, Guid? placeholderBlockId, bool applyPreamble,
        string latexSource, byte[] projectZip, string? sourcePdfKey, CancellationToken ct = default)
    {
        // Bulk import (21 Nov 2026): a chunk of a PDF through the same LaTeX project import as one uploaded PDF (staged,
        // cleaned up), then put into the file's document in place of its placeholder. Its own job, so the zip is kept
        // under imports/{jobId}.zip where the assets are staged from. An IMPORT_CHUNK job, never counted as an import: the
        // bulk file is the one import (the review of API #675: a 30-page PDF used 3 of a plan's monthly imports).
        // Since staging (21 Nov 2026) only for a chunk retried after its file's document was made, and for files split
        // before: the others go through StagePdfChunkAsync.
        return await RunChunkJobAsync(userId, fileName, latexSource, projectZip, sourcePdfKey, documentId, async sessionId =>
        {
            var finalizing = System.Diagnostics.Stopwatch.GetTimestamp();
            var blocks = await _reviewService.FinalizeIntoDocumentAsync(sessionId, userId, documentId, placeholderBlockId, applyPreamble, ct);
            if (ImportPlaceTimer.Current is { } t2) t2.FinalizeMs += ImportPlaceTimer.Since(finalizing);
            return blocks;
        }, ct);
    }

    public async Task<Guid> StagePdfChunkAsync(
        string userId, string fileName, string latexSource, byte[] projectZip, string? sourcePdfKey, CancellationToken ct = default)
    {
        // Bulk import staging (21 Nov 2026): the same chunk job and LaTeX project import, its review session left with
        // its blocks; the caller reads them and stages them, and the document is made when the file is finished.
        var (sessionId, _) = await RunChunkJobAsync(userId, fileName, latexSource, projectZip, sourcePdfKey, null,
            _ => Task.FromResult<IReadOnlyList<Guid>>([]), ct);
        return sessionId;
    }

    /// <summary>A chunk's IMPORT_CHUNK job: the LaTeX project import staged for review and cleaned up, then <paramref name="then"/>.</summary>
    private async Task<(Guid SessionId, IReadOnlyList<Guid> BlockIds)> RunChunkJobAsync(
        string userId, string fileName, string latexSource, byte[] projectZip, string? sourcePdfKey, Guid? documentId,
        Func<Guid, Task<IReadOnlyList<Guid>>> then, CancellationToken ct)
    {
        var job = new Job
        {
            Id = Guid.NewGuid(),
            TenantId = userId,
            UserId = userId,
            JobType = JobTypes.ImportChunk,
            Status = JobStatus.Processing,
            Progress = 10,
            SourceFormat = "pdf",
            TargetFormat = "lilia",
            SourceFileName = fileName,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
        _context.Jobs.Add(job);
        await _context.SaveChangesAsync(ct);

        var title = Path.GetFileNameWithoutExtension(fileName);
        var request = new ImportRequestDto("", "PDF", fileName, title, SkipReview: true);
        try
        {
            // Timed for the bulk import timings (21 Nov 2026) when a placement is being measured (ImportPlaceTimer).
            var staged = System.Diagnostics.Stopwatch.GetTimestamp();
            var sessionId = await StagePdfAsLatexProjectAsync(userId, job, request, title, latexSource, projectZip, sourcePdfKey);
            if (ImportPlaceTimer.Current is { } timer) timer.ParseMs += ImportPlaceTimer.Since(staged);
            var blocks = await then(sessionId);
            job.Status = JobStatus.Completed;
            job.Progress = 100;
            job.DocumentId = documentId;
            job.CompletedAt = DateTime.UtcNow;
            job.UpdatedAt = DateTime.UtcNow;
            await _context.SaveChangesAsync(CancellationToken.None);
            return (sessionId, blocks);
        }
        catch (Exception ex)
        {
            job.Status = JobStatus.Failed;
            job.ErrorMessage = ex.Message.Length > 1000 ? ex.Message[..1000] : ex.Message;
            job.UpdatedAt = DateTime.UtcNow;
            try { await _context.SaveChangesAsync(CancellationToken.None); } catch (Exception saveEx) { _logger.LogWarning(saveEx, "[Import] Could not mark job {JobId} failed", job.Id); }
            throw;
        }
    }

    public Task ChargePdfPagesAsync(string userId, int pages) => RecordPdfPagesAsync(userId, "pdf", pages);

    public async Task<JobDto?> RetryJobAsync(Guid jobId, string userId)
    {
        var job = await _context.Jobs.FindAsync(jobId);
        if (job == null || job.UserId != userId)
        {
            return null;
        }

        if (job.Status != JobStatus.Failed)
        {
            throw new InvalidOperationException("Only failed jobs can be retried");
        }

        // Only an export can run again: it is rebuilt from the document, and
        // runs as a new job — the failed one stays the record of what failed.
        // This used to set every failed job PENDING first, and then nothing
        // re-ran an import at all, while an export retry left the old job
        // PENDING beside the new one. An import's file isn't kept to re-read.
        if (job.JobType == JobTypes.Export && job.DocumentId.HasValue)
        {
            return await CreateExportJobAsync(userId, new CreateExportJobDto(
                job.DocumentId.Value,
                job.TargetFormat ?? "latex"
            ));
        }

        throw new InvalidOperationException("This job can't run again — import the file again instead.");
    }

    public async Task<bool> CancelJobAsync(Guid jobId, string userId)
    {
        var job = await _context.Jobs.FindAsync(jobId);
        if (job == null || job.UserId != userId)
        {
            return false;
        }

        if (job.Status == JobStatus.Completed || job.Status == JobStatus.Cancelled)
        {
            return false;
        }

        job.Status = JobStatus.Cancelled;
        job.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync();
        return true;
    }

    public async Task<ExportResultDto?> GetExportResultAsync(Guid jobId, string userId)
    {
        var job = await _context.Jobs.FindAsync(jobId);
        if (job == null || job.UserId != userId)
        {
            return null;
        }

        if (job.Status != JobStatus.Completed || job.Metadata == null)
        {
            return null;
        }

        var content = job.Metadata.RootElement.GetProperty("content").GetString() ?? "";

        return new ExportResultDto(
            job.Id,
            job.Status,
            content,
            job.ResultFileName ?? "export.txt"
        );
    }

    private async Task<string> RenderToLmlAsync(Guid documentId, string userId)
    {
        var document = await _documentService.GetDocumentAsync(documentId, userId);

        if (document == null)
        {
            return "{}";
        }

        var lml = new
        {
            version = "1.0",
            document = new
            {
                id = document.Id,
                title = document.Title,
                createdAt = document.CreatedAt,
                updatedAt = document.UpdatedAt,
                blocks = document.Blocks?.Select(b => new
                {
                    id = b.Id,
                    type = b.Type,
                    content = b.Content,
                    sortOrder = b.SortOrder,
                    depth = b.Depth
                })
            }
        };

        return System.Text.Json.JsonSerializer.Serialize(lml, new System.Text.Json.JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
        });
    }

    private static string SanitizeFilename(string filename)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sanitized = string.Join("", filename.Where(c => !invalid.Contains(c)));

        if (sanitized.Length > 100)
        {
            sanitized = sanitized.Substring(0, 100);
        }

        return sanitized.Trim();
    }

    private static JobDto MapToDto(Job j)
    {
        return new JobDto(
            j.Id,
            j.UserId,
            j.DocumentId,
            j.Document?.Title,
            j.JobType,
            j.Status,
            j.Progress,
            j.SourceFormat,
            j.TargetFormat,
            j.SourceFileName,
            j.ResultFileName,
            j.ResultUrl,
            j.ErrorMessage,
            j.CreatedAt,
            j.UpdatedAt,
            j.CompletedAt
        );
    }

    /// <summary>
    /// Shared method to convert ImportElement list into CreateReviewBlockDto list.
    /// Used by both DOCX and PDF import paths.
    /// </summary>
    /// <summary>
    /// A Word file's Author and Date paragraphs make a title block, first: they were body text, \author was empty and the
    /// PDF printed today's date (launch-bot #195, 18 Nov 2026). No Date paragraph means no date (dateMode "none").
    /// Nothing changes for a file without them.
    /// </summary>
    internal static List<CreateReviewBlockDto> WithWordTitleBlock(List<CreateReviewBlockDto> blocks, string title, Lilia.Import.Models.ImportMetadata? metadata)
    {
        if (metadata is null) return blocks;
        var hasFront = !string.IsNullOrWhiteSpace(metadata.SourceAuthor) || !string.IsNullOrWhiteSpace(metadata.SourceDate);
        // A Word file with its own title (a Title paragraph or its title property) but no Date paragraph has no date: it
        // printed \today, while Markdown and a LaTeX \date{} print none (launch-bot regression note, 18 Nov 2026). Not when
        // its first block is a heading saying the title, which would then print twice.
        var ownTitle = !string.IsNullOrWhiteSpace(metadata.SourceTitle) && !FirstHeadingIs(blocks, metadata.SourceTitle!);
        if (!hasFront && !ownTitle) return blocks;
        var content = new Dictionary<string, object>
        {
            ["title"] = title,
            ["author"] = metadata.SourceAuthor ?? "",
            ["date"] = metadata.SourceDate ?? "",
        };
        if (string.IsNullOrWhiteSpace(metadata.SourceDate)) content["dateMode"] = "none";
        var titleBlock = new CreateReviewBlockDto(
            Id: Guid.NewGuid().ToString(), Type: "title", Content: JsonSerializer.SerializeToElement(content),
            Confidence: 90, Warnings: null, SortOrder: 0, Depth: 0);
        return new[] { titleBlock }.Concat(blocks).Select((b, i) => b with { SortOrder = i }).ToList();
    }

    private static bool FirstHeadingIs(List<CreateReviewBlockDto> blocks, string title) =>
        blocks.FirstOrDefault() is { Type: "heading" } first
        && first.Content.TryGetProperty("text", out var text)
        && string.Equals(text.GetString()?.Trim(), title.Trim(), StringComparison.OrdinalIgnoreCase);

    private static async Task<List<CreateReviewBlockDto>> ConvertElementsToReviewBlocksAsync(
        List<ImportElement> elements,
        ImportProgressTracker tracker)
    {
        var reviewBlocks = new List<CreateReviewBlockDto>();
        var sortOrder = 0;
        var currentListItems = new List<ImportListItem>();
        var currentListIsOrdered = false;
        var currentAbstractTexts = new List<string>();
        var processedCount = 0;
        var totalElements = elements.Count;

        foreach (var element in elements)
        {
            // Flush accumulated abstract paragraphs when we hit a non-abstract element
            if (element is not ImportAbstract && currentAbstractTexts.Any())
            {
                reviewBlocks.Add(CreateMergedAbstractBlock(currentAbstractTexts, sortOrder++));
                tracker.IncrementBlockCount("abstract");
                currentAbstractTexts.Clear();
            }

            // Flush accumulated list items when we hit a non-list element
            if (element is not ImportListItem && currentListItems.Any())
            {
                reviewBlocks.Add(CreateReviewListBlock(currentListItems, currentListIsOrdered, sortOrder++));
                currentListItems.Clear();
            }

            CreateReviewBlockDto? reviewBlock = element switch
            {
                ImportHeading h => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "heading",
                    Content: JsonSerializer.SerializeToElement(new { text = h.Text, level = h.Level }),
                    Confidence: 90,
                    Warnings: null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                ImportParagraph p => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "paragraph",
                    // Bold, italic and underline as the editor's marks (launch-bot #76).
                    Content: JsonSerializer.SerializeToElement(new { text = Lilia.Import.Services.InlineMarkers.Apply(p.Text, p.Formatting) }),
                    Confidence: 95,
                    Warnings: null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                ImportEquation eq => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "equation",
                    // Not EquationBlockContent: the import-review UI reads
                    // displayMode by name (useImportReview.ts, blockFormatters.ts),
                    // so this shape stays. Numbering is added the same way —
                    // written only when false.
                    Content: JsonSerializer.SerializeToElement(eq.Numbered
                        ? (object)new { latex = eq.LatexContent ?? eq.OmmlXml, displayMode = !eq.IsInline }
                        : new { latex = eq.LatexContent ?? eq.OmmlXml, displayMode = !eq.IsInline, numbered = false }),
                    Confidence: eq.LatexContent != null ? 80 : 50,
                    Warnings: eq.LatexContent == null
                        ? JsonSerializer.SerializeToElement(new[]
                        {
                            new { id = Guid.NewGuid().ToString(), type = "EquationConversionFailed", message = "Equation could not be fully converted to LaTeX", severity = "warning" }
                        })
                        : null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                ImportTable t => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "table",
                    Content: JsonSerializer.SerializeToElement(ConvertTableToEditorFormat(t)),
                    Confidence: 85,
                    Warnings: null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                ImportImage img => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "figure",
                    Content: JsonSerializer.SerializeToElement(new
                    {
                        src = img.Data.Length > 0 ? $"data:{img.MimeType};base64,{Convert.ToBase64String(img.Data)}" : "",
                        // The caption paragraph under the image, once (launch-bot #190); else the alt text.
                        caption = Lilia.Import.Services.InlineMarkers.Apply(img.Caption ?? img.AltText ?? "", null),
                        alt = img.AltText ?? img.Caption ?? ""
                    }),
                    Confidence: img.Data.Length > 0 ? 85 : 40,
                    Warnings: img.Data.Length == 0
                        ? JsonSerializer.SerializeToElement(new[]
                        {
                            new { id = Guid.NewGuid().ToString(), type = "ImageExtractionFailed", message = "Image could not be extracted from document", severity = "warning" }
                        })
                        : null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                ImportCodeBlock cb => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "code",
                    Content: JsonSerializer.SerializeToElement(new
                    {
                        code = cb.Text,
                        language = cb.Language ?? ""
                    }),
                    Confidence: 75,
                    Warnings: null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                ImportAbstract => null, // Accumulated below
                ImportBlockquote bq => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "blockquote",
                    Content: JsonSerializer.SerializeToElement(new { text = Lilia.Import.Services.InlineMarkers.Apply(bq.Text, bq.Formatting) }),
                    Confidence: 80,
                    Warnings: null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                ImportTheorem th => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "theorem",
                    Content: JsonSerializer.SerializeToElement(new
                    {
                        text = th.Text,
                        environmentType = th.EnvironmentType.ToString().ToLowerInvariant(),
                        number = th.Number,
                        title = th.Title
                    }),
                    Confidence: 80,
                    Warnings: null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                // A reference written as text stays a paragraph: a "bibliography" block prints only from BibTeX entries, so
                // the list under "References" vanished from the PDF (launch-bot #193, 18 Nov 2026).
                ImportBibliographyEntry bib => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "paragraph",
                    Content: JsonSerializer.SerializeToElement(new { text = bib.Text }),
                    Confidence: 75,
                    Warnings: null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                ImportListItem => null, // Handle below
                ImportPageBreak => new CreateReviewBlockDto(
                    Id: Guid.NewGuid().ToString(),
                    Type: "pageBreak",
                    Content: JsonSerializer.SerializeToElement(new { }),
                    Confidence: 100,
                    Warnings: null,
                    SortOrder: sortOrder++,
                    Depth: 0
                ),
                _ => null
            };

            // Accumulate abstract paragraphs to create a single abstract block
            if (element is ImportAbstract abstractElement)
            {
                if (!string.IsNullOrWhiteSpace(abstractElement.Text))
                {
                    currentAbstractTexts.Add(abstractElement.Text);
                }
            }
            // Accumulate list items to create a single list block
            else if (element is ImportListItem listItem)
            {
                // A sub-list of the other kind stays in its list (launch-bot #194); only a top-level change starts a new one.
                if (currentListItems.Any() && listItem.Level == 0 && currentListIsOrdered != listItem.IsNumbered)
                {
                    reviewBlocks.Add(CreateReviewListBlock(currentListItems, currentListIsOrdered, sortOrder++));
                    currentListItems.Clear();
                }
                if (currentListItems.Count == 0 || listItem.Level == 0) currentListIsOrdered = listItem.IsNumbered;
                currentListItems.Add(listItem);
            }
            else if (reviewBlock != null)
            {
                reviewBlocks.Add(reviewBlock);
                var blockTypeName = element.GetType().Name.Replace("Import", "").ToLowerInvariant();
                tracker.IncrementBlockCount(blockTypeName);
            }

            // Report progress every 10 elements
            processedCount++;
            if (processedCount % 10 == 0 || processedCount == totalElements)
            {
                var blockType = element.GetType().Name.Replace("Import", "");
                await tracker.ReportConvertingBlocksAsync(processedCount, totalElements, blockType);
            }
        }

        // Flush any remaining abstract paragraphs
        if (currentAbstractTexts.Any())
        {
            reviewBlocks.Add(CreateMergedAbstractBlock(currentAbstractTexts, sortOrder++));
            tracker.IncrementBlockCount("abstract");
        }

        // Flush any remaining list items
        if (currentListItems.Any())
        {
            reviewBlocks.Add(CreateReviewListBlock(currentListItems, currentListIsOrdered, sortOrder++));
            tracker.IncrementBlockCount("list");
        }

        return reviewBlocks;
    }

    /// <summary>
    /// Convert ImportTable to editor-expected format { headers: string[], rows: string[][] }
    /// </summary>
    internal static object ConvertTableToEditorFormat(Lilia.Import.Models.ImportTable table)
    {
        if (table.Rows.Count == 0)
        {
            return new
            {
                headers = new[] { "Column 1", "Column 2", "Column 3" },
                rows = new[] { new[] { "", "", "" }, new[] { "", "", "" } }
            };
        }

        // Each cell with its bold and italic, and a merged cell as {content, colspan, rowspan} with the cells it covers left
        // out, as the editor stores merges (launch-bot #189, 18 Nov 2026: merges and bold in cells were lost).
        static object Cell(Lilia.Import.Models.ImportTableCell cell)
        {
            var text = Lilia.Import.Services.InlineMarkers.Apply(cell.Text, cell.Formatting);
            return cell.ColSpan > 1 || cell.RowSpan > 1
                ? new Dictionary<string, object> { ["content"] = text, ["colspan"] = Math.Max(1, cell.ColSpan), ["rowspan"] = Math.Max(1, cell.RowSpan) }
                : text;
        }
        var allRows = table.Rows.Select(row => row.Where(c => !c.MergedAbove).Select(Cell).ToArray()).ToArray();
        var colCount = table.Rows.Max(row => row.Sum(c => Math.Max(1, c.ColSpan)));
        var caption = string.IsNullOrWhiteSpace(table.Caption) ? null : Lilia.Import.Services.InlineMarkers.Apply(table.Caption, null);

        if (table.HasHeaderRow && allRows.Length > 0)
        {
            // First row is headers
            var headers = allRows[0];
            var dataRows = allRows.Skip(1).ToArray();

            // Ensure at least one data row
            if (dataRows.Length == 0)
            {
                dataRows = new[] { Enumerable.Repeat((object)"", colCount).ToArray() };
            }

            return caption is null ? new { headers, rows = dataRows } : new { headers, rows = dataRows, caption };
        }
        else
        {
            // Generate column headers
            var headers = Enumerable.Range(1, colCount).Select(i => (object)$"Column {i}").ToArray();
            return caption is null ? new { headers, rows = allRows } : new { headers, rows = allRows, caption };
        }
    }

    /// <summary>
    /// A list's items with their levels: a deeper item is a child of the item before it, as the editor stores a nested
    /// list ({text, children, childrenOrdered}). Word's w:ilvl was dropped, and sub-items came out flat (launch-bot #194,
    /// 18 Nov 2026). An item without children stays a string.
    /// </summary>
    internal static List<object> NestListItems(IReadOnlyList<Lilia.Import.Models.ImportListItem> items)
    {
        var top = new List<Node>();
        var stack = new List<(int Level, Node Node)>();
        foreach (var li in items)
        {
            var node = new Node(Lilia.Import.Services.InlineMarkers.Apply(li.Text, li.Formatting), li.IsNumbered);
            while (stack.Count > 0 && stack[^1].Level >= li.Level) stack.RemoveAt(stack.Count - 1);
            if (stack.Count == 0) top.Add(node);
            else
            {
                var parent = stack[^1].Node;
                parent.ChildrenOrdered ??= li.IsNumbered;
                parent.Children.Add(node);
            }
            stack.Add((li.Level, node));
        }
        return top.Select(n => n.ToJson()).ToList();
    }

    private sealed class Node(string text, bool ordered)
    {
        public string Text { get; } = text;
        public bool Ordered { get; } = ordered;
        public bool? ChildrenOrdered { get; set; }
        public List<Node> Children { get; } = [];
        public object ToJson() => Children.Count == 0
            ? Text
            : new Dictionary<string, object> { ["text"] = Text, ["children"] = Children.Select(c => c.ToJson()).ToList(), ["childrenOrdered"] = ChildrenOrdered ?? false };
    }

    /// <summary>
    /// Create a review list block DTO from accumulated list items
    /// </summary>
    private static CreateReviewBlockDto CreateReviewListBlock(
        List<Lilia.Import.Models.ImportListItem> items,
        bool ordered,
        int sortOrder)
    {
        return new CreateReviewBlockDto(
            Id: Guid.NewGuid().ToString(),
            Type: "list",
            Content: JsonSerializer.SerializeToElement(new { items = NestListItems(items), ordered }),
            Confidence: 90,
            Warnings: null,
            SortOrder: sortOrder,
            Depth: 0
        );
    }

    /// <summary>
    /// Create a review abstract block DTO from accumulated abstract paragraphs.
    /// Merges consecutive abstract paragraphs into a single block with combined text.
    /// </summary>
    private static CreateReviewBlockDto CreateMergedAbstractBlock(
        List<string> texts,
        int sortOrder)
    {
        var combinedText = string.Join("\n\n", texts);
        return new CreateReviewBlockDto(
            Id: Guid.NewGuid().ToString(),
            Type: "abstract",
            Content: JsonSerializer.SerializeToElement(new { text = combinedText }),
            Confidence: 85,
            Warnings: null,
            SortOrder: sortOrder,
            Depth: 0
        );
    }

    /// <summary>
    /// Create a list block from accumulated list items
    /// </summary>
    private static Lilia.Core.Entities.Block CreateListBlock(
        Guid documentId,
        List<Lilia.Import.Models.ImportListItem> items,
        bool ordered,
        int sortOrder)
    {
        var itemTexts = items.Select(li => Lilia.Import.Services.InlineMarkers.Apply(li.Text, li.Formatting)).ToArray();

        return new Lilia.Core.Entities.Block
        {
            Id = Guid.NewGuid(),
            DocumentId = documentId,
            Type = "list",
            Content = JsonDocument.Parse(JsonSerializer.Serialize(new
            {
                items = itemTexts,
                ordered = ordered
            })),
            SortOrder = sortOrder,
            Depth = 0,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };
    }
}
