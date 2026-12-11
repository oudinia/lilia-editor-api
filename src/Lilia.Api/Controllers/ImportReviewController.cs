using Lilia.Api.Events.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Lilia.Api.Hubs;
using Lilia.Api.Services;
using Lilia.Core.DTOs;
using Lilia.Infrastructure.Data;

namespace Lilia.Api.Controllers;

[ApiController]
[Route("api/lilia/import-review/sessions")]
[Authorize]
public class ImportReviewController : ControllerBase
{
    private readonly IImportReviewService _reviewService;
    private readonly IHubContext<ImportReviewHub> _hubContext;
    private readonly ILatexCatalogService _catalog;
    private readonly ILogger<ImportReviewController> _logger;

    public ImportReviewController(
        IImportReviewService reviewService,
        IHubContext<ImportReviewHub> hubContext,
        ILatexCatalogService catalog,
        ILogger<ImportReviewController> logger)
    {
        _reviewService = reviewService;
        _hubContext = hubContext;
        _catalog = catalog;
        _logger = logger;
    }

    private IClientProxy SessionGroup(Guid sessionId) =>
        _hubContext.Clients.Group($"review-{sessionId}");

    private string? GetUserId() => User.FindFirst("sub")?.Value
        ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    /// <summary>
    /// List the user's review sessions — drives the "Reviews" dashboard
    /// and the History tab. scope=active (default, excludes finalized
    /// and cancelled), scope=history (finalized + cancelled only),
    /// scope=all. Accepts optional format / date / document filters.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<List<ReviewSessionSummaryDto>>> ListSessions(
        [FromQuery] string scope = "active",
        [FromQuery] string? format = null,
        [FromQuery] DateTime? from = null,
        [FromQuery] DateTime? to = null,
        [FromQuery] Guid? documentId = null,
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var sessions = await _reviewService.ListSessionsAsync(userId, scope, format, from, to, documentId, ct);
        return Ok(sessions);
    }

    /// <summary>
    /// Create a new import review session
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<CreateSessionResponseDto>> CreateSession([FromBody] CreateReviewSessionDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        try
        {
            var result = await _reviewService.CreateSessionAsync(userId, dto);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ImportReview] Failed to create session");
            return StatusCode(500, new { message = "Failed to create review session" });
        }
    }

    /// <summary>
    /// FT-SANDBOX-SCOPE: create a real-but-throwaway "playground" review
    /// session seeded with canned blocks — exercises the real review pipeline
    /// without an upload or polluting real data. Excluded from lists/quotas,
    /// can't be finalized, auto-expires.
    /// </summary>
    [HttpPost("playground")]
    public async Task<ActionResult<CreateSessionResponseDto>> CreatePlaygroundSession()
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        try
        {
            var result = await _reviewService.CreatePlaygroundSessionAsync(userId);
            return Ok(result);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ImportReview] Failed to create playground session");
            return StatusCode(500, new { message = "Failed to create playground session" });
        }
    }

    /// <summary>
    /// Load a review session with all data
    /// </summary>
    [HttpGet("{id:guid}")]
    public async Task<ActionResult<SessionDataDto>> GetSession(Guid id)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var session = await _reviewService.GetSessionAsync(id, userId);
        if (session == null) return NotFound();

        return Ok(session);
    }

    /// <summary>
    /// Cancel or permanently delete a review session
    /// </summary>
    [HttpDelete("{id:guid}")]
    public async Task<ActionResult> CancelSession(Guid id, [FromQuery] bool permanent = false)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var result = await _reviewService.CancelSessionAsync(id, userId, permanent);
        if (!result) return NotFound();

        await SessionGroup(id).SendAsync("SessionCancelled", new { userId });

        return NoContent();
    }

    /// <summary>
    /// Finalize a review session — create document from reviewed blocks
    /// </summary>
    [HttpPost("{id:guid}/finalize")]
    public async Task<ActionResult<FinalizeResultDto>> FinalizeSession(Guid id, [FromBody] FinalizeSessionDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        try
        {
            var result = await _reviewService.FinalizeSessionAsync(id, userId, dto);
            if (result == null) return BadRequest(new { message = "Cannot finalize session. Ensure all blocks are reviewed or use force=true." });

            await SessionGroup(id).SendAsync("SessionFinalized", new { documentId = result.Document.Id, userId });

            return Ok(result);
        }
        catch (Lilia.Core.Exceptions.LiliaException)
        {
            // Domain errors (e.g. FT-SANDBOX-SCOPE: playground can't finalize)
            // carry their own status/message — let the global filter map them.
            throw;
        }
        catch (QuotaExceededException)
        {
            // A plan limit (the documents a plan holds, a per-document cap: 7 Dec 2026, #312) is a 402 with its code and
            // message from the global filter, not a 500 "Failed to finalize".
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[ImportReview] Failed to finalize session {SessionId}", id);
            return StatusCode(500, new { message = "Failed to finalize review session" });
        }
    }

    /// <summary>
    /// Update a block's review status or content
    /// </summary>
    [HttpPatch("{id:guid}/blocks/{blockId}")]
    public async Task<ActionResult<BlockReviewDto>> UpdateBlock(Guid id, string blockId, [FromBody] UpdateBlockReviewDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var result = await _reviewService.UpdateBlockReviewAsync(id, blockId, userId, dto);
        if (result == null) return NotFound();

        await SessionGroup(id).SendAsync("BlockUpdated", new
        {
            blockId,
            status = result.Status,
            reviewedBy = result.ReviewedBy,
            reviewedAt = result.ReviewedAt,
            currentContent = result.CurrentContent,
            currentType = result.CurrentType,
            userId
        });

        return Ok(result);
    }

    /// <summary>
    /// Reset a block to its original imported state
    /// </summary>
    [HttpPost("{id:guid}/blocks/{blockId}/reset")]
    public async Task<ActionResult<BlockReviewDto>> ResetBlock(Guid id, string blockId)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var result = await _reviewService.ResetBlockAsync(id, blockId, userId);
        if (result == null) return NotFound();

        await SessionGroup(id).SendAsync("BlockReset", new { blockId, userId });

        return Ok(result);
    }

    /// <summary>
    /// Perform a bulk action on blocks (approveAll, rejectErrors, etc.)
    /// </summary>
    [HttpPost("{id:guid}/bulk-action")]
    public async Task<ActionResult> BulkAction(Guid id, [FromBody] BulkActionDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var affected = await _reviewService.BulkActionAsync(id, userId, dto);

        await SessionGroup(id).SendAsync("BulkActionPerformed", new
        {
            action = dto.Action,
            affectedCount = affected,
            userId
        });

        return Ok(new { affected });
    }

    /// <summary>
    /// Tier 1 bulk-convert against staged blocks in the review session:
    /// fold N into a list / ordered list, merge into paragraph, or re-level
    /// a run of headings. Frontend surfaces this in the review UI so users
    /// can fix "3 headings that should be a list" before finalize.
    /// </summary>
    [HttpPost("{id:guid}/batch-convert")]
    public async Task<ActionResult<BatchConvertResultDto>> BatchConvert(Guid id, [FromBody] BatchConvertReviewBlocksDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (dto.BlockIds == null || dto.BlockIds.Count == 0)
            return BadRequest(new { code = "EMPTY_SELECTION", message = "blockIds is required." });

        var result = await _reviewService.BatchConvertBlockReviewsAsync(id, userId, dto);
        if (result == null)
            return BadRequest(new { code = "INVALID_ACTION_OR_BLOCKS", message = "Unknown action, missing blocks, or reheading level out of range." });

        await SessionGroup(id).SendAsync("BulkConverted", new { action = dto.Action, blockIds = dto.BlockIds, userId });
        return Ok(result);
    }

    /// <summary>
    /// Add a collaborator to the review session
    /// </summary>
    [HttpPost("{id:guid}/collaborators")]
    public async Task<ActionResult<CollaboratorResponseDto>> AddCollaborator(Guid id, [FromBody] AddReviewCollaboratorDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var result = await _reviewService.AddCollaboratorAsync(id, userId, dto);
        if (result == null) return BadRequest(new { message = "Could not add collaborator. User may not exist or is already a collaborator." });

        await SessionGroup(id).SendAsync("CollaboratorAdded", new { collaborator = result });

        return Ok(new CollaboratorResponseDto(result));
    }

    /// <summary>
    /// Remove a collaborator from the review session
    /// </summary>
    [HttpDelete("{id:guid}/collaborators/{targetUserId}")]
    public async Task<ActionResult> RemoveCollaborator(Guid id, string targetUserId)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var result = await _reviewService.RemoveCollaboratorAsync(id, targetUserId, userId);
        if (!result) return NotFound();

        await SessionGroup(id).SendAsync("CollaboratorRemoved", new { userId = targetUserId, removedBy = userId });

        return NoContent();
    }

    /// <summary>
    /// Add a comment to a block in the review
    /// </summary>
    [HttpPost("{id:guid}/comments")]
    public async Task<ActionResult<CommentResponseDto>> AddComment(Guid id, [FromBody] AddReviewCommentDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var result = await _reviewService.AddCommentAsync(id, userId, dto);
        if (result == null) return NotFound();

        await SessionGroup(id).SendAsync("CommentAdded", new { comment = result, blockId = dto.BlockId });

        return Ok(new CommentResponseDto(result));
    }

    /// <summary>
    /// Resolve or unresolve a comment
    /// </summary>
    [HttpPatch("{id:guid}/comments/{commentId:guid}")]
    public async Task<ActionResult> UpdateComment(Guid id, Guid commentId, [FromBody] UpdateReviewCommentDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var result = await _reviewService.UpdateCommentAsync(id, commentId, userId, dto);
        if (!result) return NotFound();

        await SessionGroup(id).SendAsync("CommentUpdated", new { commentId, resolved = dto.Resolved, userId });

        return NoContent();
    }

    /// <summary>
    /// Delete a comment
    /// </summary>
    [HttpDelete("{id:guid}/comments/{commentId:guid}")]
    public async Task<ActionResult> DeleteComment(Guid id, Guid commentId)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var result = await _reviewService.DeleteCommentAsync(id, commentId, userId);
        if (!result) return NotFound();

        await SessionGroup(id).SendAsync("CommentDeleted", new { commentId, userId });

        return NoContent();
    }

    /// <summary>
    /// Get comments for a session, optionally filtered by block
    /// </summary>
    [HttpGet("{id:guid}/comments")]
    public async Task<ActionResult<CommentsListDto>> GetComments(Guid id, [FromQuery] string? blockId = null)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var comments = await _reviewService.GetCommentsAsync(id, userId, blockId);
        return Ok(new CommentsListDto(comments));
    }

    /// <summary>
    /// Get activity feed for a review session
    /// </summary>
    [HttpGet("{id:guid}/activity")]
    public async Task<ActionResult<ActivitiesListDto>> GetActivities(Guid id, [FromQuery] int limit = 50)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var activities = await _reviewService.GetActivitiesAsync(id, userId, limit);
        return Ok(new ActivitiesListDto(activities));
    }

    /// <summary>
    /// Poll for recent activities since a given timestamp
    /// </summary>
    [HttpGet("{id:guid}/activity/recent")]
    public async Task<ActionResult<ActivitiesListDto>> GetRecentActivities(Guid id, [FromQuery] DateTime since)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var activities = await _reviewService.GetRecentActivitiesAsync(id, userId, since);
        return Ok(new ActivitiesListDto(activities));
    }

    /// <summary>
    /// Get paragraph-level diagnostic traces for an import session.
    /// Shows every body element from the DOCX, what rule matched, and what type was detected.
    /// </summary>
    [HttpGet("{id:guid}/traces")]
    public async Task<ActionResult> GetParagraphTraces(Guid id)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var traces = await _reviewService.GetParagraphTracesAsync(id, userId);
        if (traces == null) return NotFound();

        return Ok(traces);
    }

    /// <summary>
    /// List all diagnostics (parser issues, load-order traps, shim notifications)
    /// for an import session. Ordered by severity then source line.
    /// </summary>
    [HttpGet("{id:guid}/diagnostics")]
    public async Task<ActionResult<List<ImportDiagnosticDto>>> GetDiagnostics(Guid id)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var diagnostics = await _reviewService.GetDiagnosticsAsync(id, userId);
        return Ok(diagnostics);
    }

    /// <summary>
    /// LaTeX coverage breakdown for this session — what tokens the
    /// document used, how we handle each, and which ones are
    /// unsupported. Powers the Coverage tab in the review UI.
    /// </summary>
    [HttpGet("{id:guid}/coverage")]
    public async Task<ActionResult<SessionCoverage>> GetCoverage(Guid id, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        // Existence + ownership check piggy-backs on GetSessionAsync —
        // returns null when the user can't see the session, which keeps
        // catalog usage private per-session.
        var session = await _reviewService.GetSessionAsync(id, userId);
        if (session == null) return NotFound();

        var coverage = await _catalog.GetSessionCoverageAsync(id, ct);
        return Ok(coverage);
    }

    /// <summary>
    /// A figure's image from the import's kept zip, before finalize makes it an asset: the review's thumbnail and preview
    /// (the launch bot's retest of API #672, 20 Nov 2026). 404 when there is none to show.
    /// </summary>
    [HttpGet("{id:guid}/figure-image")]
    public async Task<IActionResult> GetFigureImage(Guid id, [FromQuery] string src, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (await _reviewService.GetFigureImageAsync(id, src, userId, ct) is not { } image) return NotFound();
        Response.Headers["X-Content-Type-Options"] = "nosniff";
        Response.Headers.CacheControl = "private, max-age=3600";
        return File(image.Bytes, image.ContentType);
    }

    /// <summary>
    /// Raw LaTeX source slice for a single block — drives the "Source"
    /// sub-tab on the .tex redesign. Prefers the parser-populated
    /// SourceRange; falls back to rendering the block's current content
    /// back to LaTeX when the range isn't available (legacy sessions
    /// before the redesign migration).
    /// </summary>
    [HttpGet("{id:guid}/blocks/{blockId}/source")]
    public async Task<ActionResult<object>> GetBlockSource(Guid id, string blockId, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var source = await _reviewService.GetBlockSourceAsync(id, blockId, userId, ct);
        if (source == null) return NotFound();
        return Ok(source);
    }

    /// <summary>
    /// Per-tab progress update — drives the tab strip in the redesigned
    /// review. Sets the tab_progress jsonb for a named tab + updates
    /// last_focused_tab so returning users land back in context.
    /// Non-sequential: any tab can be set to any state at any time.
    /// </summary>
    [HttpPut("{id:guid}/tab-progress")]
    public async Task<ActionResult> SetTabProgress(Guid id, [FromBody] SetTabProgressDto dto, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var ok = await _reviewService.SetTabProgressAsync(id, userId, dto, ct);
        return ok ? NoContent() : NotFound();
    }

    /// <summary>
    /// Server-computed hierarchical tree — headings cascade children
    /// via heading level. Drives the TreePane in the redesigned .tex
    /// review UI and is available to CLI consumers that want an
    /// outline.
    /// </summary>
    [HttpGet("{id:guid}/tree")]
    public async Task<ActionResult<SessionTreeDto>> GetTree(Guid id, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var tree = await _reviewService.GetSessionTreeAsync(id, userId, ct);
        return tree == null ? NotFound() : Ok(tree);
    }

    /// <summary>
    /// The numbers the review's references print (4 Dec 2026, the tester's retest): the editor shows "Section 2" for
    /// <c>\ref{sec:plain}</c> since #755, the review still showed "Section sec:plain". The same count as the editor's before
    /// any compile (<see cref="DocumentExportService.WordNumbers"/> with the preamble's counters), over the review's blocks
    /// as they stand (edits included, rejected blocks left out), with the class and preamble the source declares.
    /// <c>{ "numbers": { "sec:plain": "2", "eq:first": "1.1" } }</c>.
    /// </summary>
    [HttpGet("{id:guid}/references")]
    public async Task<IActionResult> GetReferenceNumbers(Guid id, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var db = HttpContext.RequestServices.GetRequiredService<LiliaDbContext>();
        var session = await db.ImportReviewSessions.AsNoTracking().Include(s => s.Collaborators).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (session is null || (session.OwnerId != userId && session.Collaborators.All(c => c.UserId != userId))) return NotFound();
        var reviews = await db.ImportBlockReviews.AsNoTracking().Where(b => b.SessionId == id && b.Status != "rejected")
            .OrderBy(b => b.SortOrder).ToListAsync(ct);
        var preamble = session.SourceFormat == "tex" ? LatexPreambleExtractor.Extract(session.RawImportData) : new LatexPreambleExtractor.Result(null, null, null);
        var doc = new Lilia.Core.Entities.Document
        {
            Id = id, OwnerId = session.OwnerId, Title = session.DocumentTitle, HeadingNumbering = session.HeadingNumbering,
            LatexDocumentClass = preamble.DocumentClass, CustomPreamble = preamble.CustomPreamble,
        };
        doc.Blocks = reviews.Select(r => new Lilia.Core.Entities.Block
        {
            Id = Guid.TryParse(r.BlockId, out var g) ? g : r.Id,
            DocumentId = id,
            Type = r.CurrentType ?? r.OriginalType,
            SortOrder = r.SortOrder,
            Content = System.Text.Json.JsonDocument.Parse((r.CurrentContent ?? r.OriginalContent).RootElement.GetRawText()),
        }).ToList();
        var labels = DocumentExportService.WordNumbers(doc, asThePreambleSays: true).Labels;
        return Ok(new { numbers = labels });
    }

    /// <summary>
    /// The maths macros the review renders its equations with (11 Dec 2026): what the editor's
    /// <c>/documents/{id}/preview/math-macros</c> gives a document (MathMacros.ForEditor), with the custom preamble the source
    /// declares, as the finalized document will have it. The review had no such endpoint, so an equation using the paper's
    /// own \newcommand showed it as an unknown command. <c>{ "macros": { "\\R": "\\mathbb{R}", … } }</c>.
    /// </summary>
    [HttpGet("{id:guid}/math-macros")]
    public async Task<IActionResult> GetMathMacros(Guid id, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var db = HttpContext.RequestServices.GetRequiredService<LiliaDbContext>();
        var session = await db.ImportReviewSessions.AsNoTracking().Include(s => s.Collaborators).FirstOrDefaultAsync(s => s.Id == id, ct);
        if (session is null || (session.OwnerId != userId && session.Collaborators.All(c => c.UserId != userId))) return NotFound();
        var preamble = session.SourceFormat == "tex" ? LatexPreambleExtractor.Extract(session.RawImportData).CustomPreamble : null;
        return Ok(new { macros = Lilia.Engines.MathMacros.ForEditor(preamble) });
    }

    /// <summary>
    /// Aspect-filtered blocks — each aspect tab fetches the blocks it
    /// renders via this endpoint instead of pulling the whole session
    /// and filtering client-side. Also lets a CLI consumer do
    /// `lilia review {id} show --tab=tables`.
    /// </summary>
    [HttpGet("{id:guid}/blocks")]
    public async Task<ActionResult<List<BlockReviewDto>>> GetBlocksByAspect(
        Guid id,
        [FromQuery] string aspect = "all",
        CancellationToken ct = default)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var blocks = await _reviewService.ListBlocksByAspectAsync(id, userId, aspect, ct);
        return Ok(blocks);
    }

    /// <summary>
    /// Per-tab counters + progress state. Drives the progress strip
    /// in the redesigned review.
    /// </summary>
    [HttpGet("{id:guid}/tab-stats")]
    public async Task<ActionResult<TabStatsDto>> GetTabStats(Guid id, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var stats = await _reviewService.GetTabStatsAsync(id, userId, ct);
        return stats == null ? NotFound() : Ok(stats);
    }

    /// <summary>
    /// End-of-review snapshot — block totals, diagnostics breakdown,
    /// coverage percentage, top unsupported tokens, timing. Drives
    /// the per-session report page in the History tab + available to
    /// CLI consumers for markdown/JSON/CSV export.
    /// </summary>
    [HttpGet("{id:guid}/report")]
    public async Task<ActionResult<SessionReportDto>> GetReport(Guid id, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var report = await _reviewService.GetSessionReportAsync(id, userId, ct);
        return report == null ? NotFound() : Ok(report);
    }

    /// <summary>
    /// Pre-checkout summary (FT-IMP-001 §Summary sheet content). Drives
    /// the /import-summary/:sessionId page shown when the user ticked
    /// "show summary before importing" on upload. Returns source signals
    /// (file + format + lines + packages + class + engine), content
    /// breakdown (block-type counts), coverage %, quality (error /
    /// warning / score), and an estimated review time heuristic.
    /// </summary>
    [HttpGet("{id:guid}/summary")]
    public async Task<ActionResult<SessionSummaryDto>> GetSummary(Guid id, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var summary = await _reviewService.GetSessionSummaryAsync(id, userId, ct);
        return summary == null ? NotFound() : Ok(summary);
    }

    /// <summary>
    /// Session-scoped rerun (FT-IMP-001 stage 5). Convenience wrapper
    /// around the definition-scoped <c>POST /import-definitions/{id}/rerun</c>
    /// for clients holding a sessionId (= the current review page).
    /// Resolves the session's definitionId and delegates. Returns the
    /// new session id so the client can navigate to it.
    /// </summary>
    [HttpPost("{id:guid}/rerun")]
    public async Task<ActionResult<object>> Rerun(Guid id, [FromServices] LiliaDbContext db, [FromServices] Wolverine.IMessageBus bus, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var session = await db.ImportReviewSessions
            .FirstOrDefaultAsync(s => s.Id == id, ct);
        if (session == null) return NotFound();
        if (session.OwnerId != userId) return Forbid();
        if (session.DefinitionId == null)
            return BadRequest(new { message = "Session predates the FT-IMP-001 migration — no definition attached. Re-upload to use rerun." });

        var definition = await db.ImportDefinitions
            .FirstOrDefaultAsync(d => d.Id == session.DefinitionId.Value, ct);
        if (definition == null) return NotFound(new { message = "Definition missing." });

        // Mark prior non-terminal instances superseded, spawn a new one.
        // Same logic as ImportDefinitionsController.Rerun — could factor
        // into a shared service method later; inline for now to keep the
        // PR small.
        var supersedeStates = new[] { "parsing", "pending_review", "auto_finalized", "in_progress", "failed" };
        var supersededCount = await db.ImportReviewSessions
            .Where(s => s.DefinitionId == definition.Id && supersedeStates.Contains(s.Status))
            .ExecuteUpdateAsync(s => s
                .SetProperty(x => x.Status, "superseded")
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow), ct);

        var now = DateTime.UtcNow;
        var newJobId = Guid.NewGuid();
        var newSessionId = Guid.NewGuid();

        db.Jobs.Add(new Lilia.Core.Entities.Job
        {
            Id = newJobId,
            TenantId = userId,
            UserId = userId,
            JobType = Lilia.Core.Entities.JobTypes.Import,
            Status = Lilia.Core.Entities.JobStatus.Pending,
            Progress = 0,
            SourceFormat = definition.SourceFormat,
            TargetFormat = "lilia",
            SourceFileName = definition.SourceFileName,
            Direction = "INBOUND",
            CreatedAt = now,
            UpdatedAt = now,
        });
        db.ImportReviewSessions.Add(new Lilia.Core.Entities.ImportReviewSession
        {
            Id = newSessionId,
            DefinitionId = definition.Id,
            JobId = newJobId,
            OwnerId = userId,
            DocumentTitle = System.IO.Path.GetFileNameWithoutExtension(definition.SourceFileName),
            Status = "parsing",
            RawImportData = definition.RawSource,
            CreatedAt = now,
            UpdatedAt = now,
            ExpiresAt = now.AddDays(30),
            SourceFormat = definition.SourceFormat,
        });
        await db.SaveChangesAsync(ct);

        // Same message as the upload and definition-rerun paths. The executor
        // holds the idempotency guard, so every publisher inherits it.
        await bus.PublishAsync(new RunImportJobEvent(newJobId, newSessionId));

        return Ok(new { sessionId = newSessionId, jobId = newJobId, supersededCount });
    }

    /// <summary>
    /// Dismiss a diagnostic (acknowledge; it still exists for audit but no
    /// longer shows up in active badge counts).
    /// </summary>
    [HttpPost("{id:guid}/diagnostics/{diagnosticId:guid}/dismiss")]
    public async Task<ActionResult<ImportDiagnosticDto>> DismissDiagnostic(Guid id, Guid diagnosticId)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var result = await _reviewService.DismissDiagnosticAsync(id, diagnosticId, userId);
        if (result == null) return NotFound();
        return Ok(result);
    }

    /// <summary>
    /// List structural findings for a session. Rows are persisted in
    /// import_structural_findings — this endpoint is a pure SELECT.
    /// Call POST .../hints/compute to (re)run the rule pipeline.
    /// </summary>
    [HttpGet("{id:guid}/hints")]
    public async Task<ActionResult<List<ImportStructuralFindingDto>>> ListHints(Guid id, [FromServices] IImportHintService hintService)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var hints = await hintService.ListForSessionAsync(id, userId);
        return Ok(hints);
    }

    /// <summary>Recompute findings for this session. Clears pending rows, re-runs rules, bulk-inserts the new set.</summary>
    [HttpPost("{id:guid}/hints/compute")]
    public async Task<ActionResult<ComputeHintsResponseDto>> ComputeHints(Guid id, [FromServices] IImportHintService hintService)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var count = await hintService.ComputeForSessionAsync(id, userId);
        return Ok(new ComputeHintsResponseDto(count));
    }

    /// <summary>Mark a structural finding applied.</summary>
    [HttpPost("{id:guid}/hints/{findingId:guid}/apply")]
    public async Task<IActionResult> ApplyHint(Guid id, Guid findingId, [FromServices] IImportHintService hintService)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var ok = await hintService.ApplyAsync(findingId, userId);
        return ok ? Ok() : NotFound();
    }

    /// <summary>Dismiss a structural finding.</summary>
    [HttpPost("{id:guid}/hints/{findingId:guid}/dismiss")]
    public async Task<IActionResult> DismissHint(Guid id, Guid findingId, [FromServices] IImportHintService hintService)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var ok = await hintService.DismissAsync(findingId, userId);
        return ok ? Ok() : NotFound();
    }

    /// <summary>Set the document category on a session (cv | thesis | report | research | business). Nullable.</summary>
    [HttpPatch("{id:guid}/category")]
    public async Task<IActionResult> SetSessionCategory(Guid id, [FromBody] SetDocumentCategoryDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var updated = await _reviewService.SetSessionCategoryAsync(id, userId, dto.Category);
        return updated ? Ok() : NotFound();
    }
}
