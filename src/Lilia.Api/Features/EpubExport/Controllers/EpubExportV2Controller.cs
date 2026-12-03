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
/// (blocks shown as placeholders, maths kept as LaTeX, unknown references, links without text given their address,
/// empty column headers written as plain cells) is in <c>X-Lilia-Epub-Warnings</c>.</para>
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
    private readonly EpubV2Gate _gate;
    private readonly IConfiguration _config;

    public EpubExportV2Controller(EpubV2Exporter exporter, LiliaDbContext db, IStorageService storage, EpubV2Gate gate, IConfiguration config)
    {
        _exporter = exporter;
        _db = db;
        _storage = storage;
        _gate = gate;
        _config = config;
    }

    /// <summary>
    /// The book. <paramref name="check"/> (piece 2): <c>true</c> runs EPUBCheck and Ace on it before it is sent, and a
    /// file that fails is not sent (422, with what failed per block and construct; 503 when a checker isn't there).
    /// Without it, <c>EpubExport:CheckByDefault</c> decides (false unless set); <c>check=false</c> always skips.
    ///
    /// <para>Why on request rather than on every export: a check starts a JVM and a headless Chromium (about 15 to 30 s
    /// and a few hundred MB on this server, which has no swap), so it runs when the caller asks for a checked file (the
    /// web's download, piece 6) or where the setting turns it on (the test copy, by adding
    /// <c>EPUBEXPORT__CHECKBYDEFAULT=true</c> to its settings); the nightly tests check every fixture. The answer always
    /// says which: <c>X-Lilia-Epub-Check: passed</c> or <c>not-run</c>, never a silent pass.</para>
    /// </summary>
    [HttpGet("epub")]
    [RequireDocumentAccess(Permissions.Read)]
    public async Task<IActionResult> Export(Guid docId, [FromQuery] string? version, [FromQuery] bool? check, CancellationToken ct)
    {
        var (target, error) = await _exporter.ResolveTargetAsync(version, ct);
        if (target is null) return BadRequest(new { error = "epub_version", message = error });

        var user = User.FindFirst("sub")?.Value ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var source = await EpubV2DbDocumentSource.OpenAsync(_db, _storage, docId, ct, user);
        if (source is null) return NotFound();
        var runCheck = check ?? _config.GetValue<bool?>("EpubExport:CheckByDefault") ?? false;

        var path = Path.Combine(Path.GetTempPath(), $"lilia-epub-{Guid.NewGuid():N}.epub");
        // Shared for reading: the checkers read the file by its path while it is open.
        var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        try
        {
            var result = await _exporter.ExportAsync(source, target, file, ct);
            await file.FlushAsync(ct);
            Response.Headers["X-Lilia-Epub-Version"] = result.Target;
            Response.Headers["X-Lilia-Epub-Warnings"] = result.Warnings.Count.ToString();
            if (runCheck)
            {
                var report = await _gate.CheckAsync(path, result, target, ct);
                if (report.Unavailable is { } why)
                {
                    await file.DisposeAsync();
                    return StatusCode(StatusCodes.Status503ServiceUnavailable, new { error = "epub_check_unavailable", message = why, version = result.Target });
                }
                if (!report.Passed)
                {
                    await file.DisposeAsync();
                    return UnprocessableEntity(new
                    {
                        error = "epub_check_failed",
                        message = $"The EPUB was made but didn't pass the checks ({report.Errors} blocking, {report.Warnings} other): it isn't offered.",
                        version = result.Target, tools = report.Tools, errors = report.Errors, warnings = report.Warnings,
                        findings = report.Findings.Select(f => new
                        {
                            f.Tool, f.Severity, f.Id, f.Message, f.File, f.Line, f.Block, f.BlockId, f.BlockType, f.Variant, f.Construct, blocking = f.Blocks,
                        }),
                    });
                }
                Response.Headers["X-Lilia-Epub-Check"] = "passed";
                Response.Headers["X-Lilia-Epub-Check-Warnings"] = report.Warnings.ToString();
                Response.Headers["X-Lilia-Epub-Check-Tools"] = string.Join("; ", report.Tools.Select(t => $"{t.Key}={t.Value}"));
            }
            else Response.Headers["X-Lilia-Epub-Check"] = "not-run";
            file.Position = 0;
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
