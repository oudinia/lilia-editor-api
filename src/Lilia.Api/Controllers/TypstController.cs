using Lilia.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lilia.Api.Controllers;

[ApiController]
[Route("api/typst")]
[Authorize]
public class TypstController : ControllerBase
{
    private readonly ITypstRenderService _typstService;
    private readonly ILogger<TypstController> _logger;

    public TypstController(
        ITypstRenderService typstService,
        ILogger<TypstController> logger)
    {
        _typstService = typstService;
        _logger = logger;
    }

    // 12 Dec 2026 (Oussama's yes): `POST /api/typst/preview` is removed. It compiled any signed-in user's Typst
    // source outside the compile sandbox, and nothing in the editor called it any more. Typst compiles go through
    // PreviewController (documents) and the Lilia for Typst worker (bubblewrap, no network).

    // NOTE: a `GET /api/documents/{documentId:guid}/preview/typst` route used
    // to live here. It collided with PreviewController.GetTypstPreview, which
    // is the canonical preview endpoint — it goes through TypstExporter
    // (documentclass-aware), supports ?format=svg|pdf|png for inline preview
    // vs download, and returns 503 with structured fallback hints. Removing
    // the duplicate here resolves the AmbiguousMatchException (LILIA-135).
    // Continue using PreviewController for the preview path.

    /// <summary>
    /// Export a document as Typst source (.typ file).
    /// </summary>
    // Over a per-document cap of the owner's plan (8 Dec 2026, #312): a clean export, refused.
    [Lilia.Api.Filters.CapLocked(Lilia.Api.Services.DocumentCapLock.Refused.Export)]
    [HttpGet("/api/documents/{documentId:guid}/export/typst")]
    [Lilia.Api.Filters.RequireDocumentAccess(Lilia.Core.Entities.Permissions.Read)]   // A2: it answered any signed-in user with the document's source
    public async Task<IActionResult> ExportDocumentTypst(Guid documentId)
    {
        try
        {
            var typstSource = await _typstService.RenderToTypstAsync(documentId);
            return Content(typstSource, "text/plain", System.Text.Encoding.UTF8);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to export document {DocumentId} as Typst", documentId);
            return BadRequest(new { error = ex.Message });
        }
    }
}
