using System.Text.RegularExpressions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Features.Platform.Contracts;
using Lilia.Api.Filters;
using Lilia.Core.Entities;
using Lilia.Core.Interfaces;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lilia.Api.Features.EpubExport.Controllers;

/// <summary>
/// <c>GET /api/documents/{docId}/export/epub?version=3.4</c>: the EPUB v2 export (piece 1, 3 Dec 2026), behind
/// <c>Features:EpubExportV2</c>, off by default. Off, the controller doesn't exist (404 for everyone, before sign-in).
///
/// <para>Why this route and not <c>POST /api/lilia/epub/v2/export</c>: the new export reads the stored document
/// (blocks, bibliography, label numbers, assets) like the Word and PDF exports, under the same document access check,
/// so it sits with them; the old export takes blocks posted by the browser and stays exactly where it is
/// (<c>POST /api/lilia/epub/export</c>, untouched). Nothing answered on this path before, so no query switch is needed.</para>
///
/// <para>The book is written to a temporary file as it is made (memory stays flat), then sent; the count of warnings
/// (blocks shown as placeholders, maths kept as LaTeX, unknown references) is in <c>X-Lilia-Epub-Warnings</c>.</para>
/// </summary>
[ApiController]
[FeatureGate("Features:EpubExportV2")]
[Route("api/documents/{docId:guid}/export")]
[Authorize]
public sealed class EpubExportV2Controller : ControllerBase
{
    private readonly EpubV2Exporter _exporter;
    private readonly LiliaDbContext _db;
    private readonly IStorageService _storage;

    public EpubExportV2Controller(EpubV2Exporter exporter, LiliaDbContext db, IStorageService storage)
    {
        _exporter = exporter;
        _db = db;
        _storage = storage;
    }

    [HttpGet("epub")]
    [RequireDocumentAccess(Permissions.Read)]
    public async Task<IActionResult> Export(Guid docId, [FromQuery] string? version, CancellationToken ct)
    {
        var (target, error) = await _exporter.ResolveTargetAsync(version, ct);
        if (target is null) return BadRequest(new { error = "epub_version", message = error });

        var source = await EpubV2DbDocumentSource.OpenAsync(_db, _storage, docId, ct);
        if (source is null) return NotFound();

        var path = Path.Combine(Path.GetTempPath(), $"lilia-epub-{Guid.NewGuid():N}.epub");
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            var result = await _exporter.ExportAsync(source, target, file, ct);
            file.Position = 0;
            Response.Headers["X-Lilia-Epub-Version"] = result.Target;
            Response.Headers["X-Lilia-Epub-Warnings"] = result.Warnings.Count.ToString();
            var name = Regex.Replace(source.Document.Title, @"[\\/:*?""<>|\x00-\x1F]", "_").Trim();
            return File(file, "application/epub+zip", (name.Length == 0 ? "document" : name) + ".epub");
        }
        catch
        {
            await file.DisposeAsync();
            throw;
        }
    }
}
