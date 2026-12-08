using Lilia.Api.Features.Platform.Contracts;
using Lilia.Api.Events.Common;
using Lilia.Api.Services;
using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Import.Interfaces;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Lilia.Engines;
using Lilia.Api.Features.Platform.Services;

namespace Lilia.Api.Controllers;

[ApiController]
[Route("api/documents/{docId:guid}/[controller]")]
[Authorize]
public class BlocksController : ControllerBase
{
    private readonly IBlockService _blockService;
    private readonly IDocumentService _documentService;
    private readonly IBlockTypeService _blockTypeService;
    private readonly IRenderService _renderService;
    private readonly Wolverine.IMessageBus _bus;
    private readonly ILatexFragmentParser _latexFragmentParser;
    private readonly ISyncTelemetrySink _syncTelemetry;
    private readonly ILogger<BlocksController> _logger;

    public BlocksController(IBlockService blockService, IDocumentService documentService, IBlockTypeService blockTypeService, IRenderService renderService, Wolverine.IMessageBus bus, ILatexFragmentParser latexFragmentParser, ISyncTelemetrySink syncTelemetry, ILogger<BlocksController> logger)
    {
        _blockService = blockService;
        _documentService = documentService;
        _blockTypeService = blockTypeService;
        _renderService = renderService;
        _bus = bus;
        _latexFragmentParser = latexFragmentParser;
        _syncTelemetry = syncTelemetry;
        _logger = logger;
    }

    private string? GetUserId() => User.FindFirst("sub")?.Value
        ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    [HttpGet]
    public async Task<ActionResult<List<BlockDto>>> GetBlocks(Guid docId)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Read))
            return Forbid();

        var blocks = await _blockService.GetBlocksAsync(docId);
        return Ok(blocks);
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<BlockDto>> GetBlock(Guid docId, Guid id)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Read))
            return Forbid();

        var block = await _blockService.GetBlockAsync(docId, id);
        if (block == null) return NotFound();
        return Ok(block);
    }

    // A document over its owner's per-document caps (8 Dec 2026, #312) refuses every block write but DeleteBlock, the
    // way back under them: [CapLocked] answers 402 PLAN_DOCUMENT_CAP before the action runs.
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Edit)]
    [HttpPost]
    public async Task<ActionResult<BlockDto>> CreateBlock(Guid docId, [FromBody] CreateBlockDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Write))
            return Forbid();

        var block = await _blockService.CreateBlockAsync(docId, dto);
        return CreatedAtAction(nameof(GetBlock), new { docId, id = block.Id }, block);
    }

    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Edit)]
    [HttpPut("{id:guid}")]
    public async Task<ActionResult<BlockDto>> UpdateBlock(Guid docId, Guid id, [FromBody] UpdateBlockDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Write))
            return Forbid();

        var block = await _blockService.UpdateBlockAsync(docId, id, dto);
        if (block == null) return NotFound();
        return Ok(block);
    }

    [HttpDelete("{id:guid}")]
    public async Task<ActionResult> DeleteBlock(Guid docId, Guid id)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Write))
            return Forbid();

        var result = await _blockService.DeleteBlockAsync(docId, id);
        if (!result) return NotFound();
        return NoContent();
    }

    /// <summary>
    /// Whole-document block sync — the write target for the Flow editor's
    /// continuous background sync. When <c>dto.ExpectedVersion</c> is set,
    /// the write is conditional on the document's optimistic-concurrency
    /// token; a concurrent edit elsewhere yields 409 so the client can
    /// pull the latest and resolve. See
    /// architecture/2026-05-21-flow-editor-save-model.md.
    /// </summary>
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Edit)]
    [HttpPost("batch")]
    public async Task<ActionResult<BatchUpdateResultDto>> BatchUpdateBlocks(Guid docId, [FromBody] BatchUpdateBlocksDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Write))
            return Forbid();

        BatchUpdateResultDto result;
        try
        {
            result = await _blockService.BatchUpdateBlocksAsync(docId, dto.Blocks, dto.ExpectedVersion);
        }
        catch (DocumentCapPassedException passed)
        {
            // A save that would take a new document past a per-document cap of its owner's plan (8 Dec 2026, "only new
            // imports"): nothing was written. capPassed tells the editor it is this refusal, not the lock (402 from
            // [CapLocked], which reloads read-only): it keeps the author's change on screen, unsaved, and says why.
            return StatusCode(StatusCodes.Status402PaymentRequired, new
            {
                code = Lilia.Core.Exceptions.LiliaErrorCodes.PlanDocumentCap,
                message = passed.Message,
                statusCode = StatusCodes.Status402PaymentRequired,
                capPassed = passed.Passed,
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            // A concurrent sync (another device or tab) advanced the
            // document past the client's expected version. Surface a 409
            // so the client pulls the latest and resolves the conflict.
            _syncTelemetry.Record(new SyncTelemetryRecord
            {
                EventKind = "conflict",
                Severity = "warn",
                Source = "server",
                DocumentId = docId,
                UserId = userId,
                Detail = $"Stale sync write — client expected version {dto.ExpectedVersion}.",
            });
            return Conflict(new
            {
                code = "VERSION_CONFLICT",
                message = "This document changed elsewhere. Reload the latest version to continue.",
            });
        }

        // Auto-version, on a queue. This replaces `_ = Task.Run(...)` with a
        // hand-rolled DI scope, which existed because the request scope disposes
        // its LiliaDbContext as soon as this method returns — capturing the
        // service would hit "Npgsql: A command is already in progress". The
        // handler gets its own scope from the framework, so the reason for the
        // workaround is gone rather than repeated.
        //
        // Safe to redeliver: CreateAutoVersionAsync throttles to one per
        // document per five minutes, checked rather than assumed.
        await _bus.PublishAsync(new DocumentEditedEvent(docId, userId));

        // A save that took the document past a per-document cap (the editor doesn't refuse one: 8 Dec 2026, #312) says
        // so, and the editor turns read-only at once rather than at the next open.
        if (HttpContext?.RequestServices.GetService<DocumentCapLock>() is { } capLock
            && await capLock.OfAsync(docId, HttpContext.RequestAborted) is { } locked)
            result = result with { CapLock = locked };

        return Ok(result);
    }

    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Edit)]
    [HttpPut("reorder")]
    public async Task<ActionResult<List<BlockDto>>> ReorderBlocks(Guid docId, [FromBody] ReorderBlocksDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Write))
            return Forbid();

        var blocks = await _blockService.ReorderBlocksAsync(docId, dto.BlockIds);
        return Ok(blocks);
    }

    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Edit)]
    [HttpPut("{id:guid}/convert")]
    public async Task<ActionResult<BlockDto>> ConvertBlock(Guid docId, Guid id, [FromBody] ConvertBlockDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Write))
            return Forbid();

        if (!_blockTypeService.IsValidBlockType(dto.NewType))
            return BadRequest(new { message = $"Invalid block type: {dto.NewType}" });

        var block = await _blockService.ConvertBlockAsync(docId, id, dto.NewType);
        if (block == null) return NotFound();
        return Ok(block);
    }

    [HttpGet("{id:guid}/latex")]
    public async Task<ActionResult<object>> GetBlockLatex(Guid docId, Guid id)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Read))
            return Forbid();

        var blockDto = await _blockService.GetBlockAsync(docId, id);
        if (blockDto == null) return NotFound();

        // Create a temporary Block entity for rendering
        var block = new Block
        {
            Id = blockDto.Id,
            DocumentId = docId,
            Type = blockDto.Type,
            Content = System.Text.Json.JsonDocument.Parse(blockDto.Content.GetRawText()),
            SortOrder = blockDto.SortOrder
        };

        var latex = _renderService.RenderBlockToLatex(block);
        return Ok(new { latex });
    }

    /// <summary>
    /// v2 "edit block as LaTeX" round-trip (#68). Parses the posted fragment
    /// via ILatexFragmentParser, validates the top-level element matches the
    /// current block type, and updates the block content. Gated on
    /// <see cref="Document.ExperimentalLatexEdit"/> — 403 when the flag is off.
    /// </summary>
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Edit)]
    [HttpPost("{id:guid}/from-latex")]
    public async Task<ActionResult<BlockDto>> UpdateBlockFromLatex(Guid docId, Guid id, [FromBody] FromLatexRequest request, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Write))
            return Forbid();

        if (!await _documentService.IsExperimentalLatexEditEnabledAsync(docId))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                code = "EXPERIMENTAL_LATEX_EDIT_DISABLED",
                message = "Enable \"Edit blocks as LaTeX (experimental)\" in document settings to use this surface.",
            });
        }

        var existing = await _blockService.GetBlockAsync(docId, id);
        if (existing == null) return NotFound();

        if (string.IsNullOrWhiteSpace(request.Latex))
        {
            return UnprocessableEntity(new
            {
                code = "EMPTY_FRAGMENT",
                diagnostics = new[] { new { severity = "error", code = "EMPTY_FRAGMENT", message = "LaTeX fragment is empty." } },
            });
        }

        try
        {
            using var content = await _latexFragmentParser.ParseFragmentAsync(request.Latex, existing.Type, ct);
            var updated = await _blockService.UpdateBlockAsync(docId, id, new UpdateBlockDto(
                Type: null,
                Content: content.RootElement.Clone(),
                SortOrder: null,
                ParentId: null,
                Depth: null));
            if (updated == null) return NotFound();
            return Ok(updated);
        }
        catch (LatexFragmentParseException ex)
        {
            return UnprocessableEntity(new
            {
                code = ex.Code,
                message = ex.Message,
                diagnostics = ex.Diagnostics,
            });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected failure parsing LaTeX fragment for block {BlockId}", id);
            return StatusCode(StatusCodes.Status500InternalServerError, new
            {
                code = "INTERNAL",
                message = "Failed to parse LaTeX fragment.",
            });
        }
    }

    public sealed record FromLatexRequest(string Latex);

    /// <summary>
    /// Tier 1 bulk-convert: takes N adjacent blocks and folds them into a
    /// list / merged paragraph, or re-levels a run of headings. See
    /// <see cref="IBlockService.BatchConvertAsync"/> for semantics.
    /// Returns 400 when the action is unknown, 404 if any blockId doesn't
    /// belong to the document.
    /// </summary>
    [Lilia.Api.Filters.CapLocked(DocumentCapLock.Refused.Edit)]
    [HttpPost("batch-convert")]
    public async Task<ActionResult<BatchConvertResultDto>> BatchConvert(Guid docId, [FromBody] BatchConvertBlocksDto dto)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (!await _documentService.HasAccessAsync(docId, userId, Permissions.Write))
            return Forbid();

        if (dto.BlockIds == null || dto.BlockIds.Count == 0)
        {
            return BadRequest(new { code = "EMPTY_SELECTION", message = "blockIds is required." });
        }

        var result = await _blockService.BatchConvertAsync(docId, dto);
        if (result == null)
        {
            return BadRequest(new
            {
                code = "INVALID_ACTION_OR_BLOCKS",
                message = "Unknown action, unknown blockId, or missing heading level for reheading.",
            });
        }
        return Ok(result);
    }
}
