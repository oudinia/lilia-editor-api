using System.Text.RegularExpressions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Features.Platform.Contracts;
using Lilia.Api.Filters;
using Lilia.Core.Entities;
using Lilia.Core.Interfaces;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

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
/// empty column headers written as plain cells) is in <c>X-Lilia-Epub-Warnings</c>, and since 4 Dec 2026 the warnings
/// themselves in <c>X-Lilia-Epub-Warning-List</c> (<see cref="EpubV2WarningList"/>; <c>exportWarnings</c> in a 422 or 503).</para>
///
/// <para>Since 3 Dec 2026 the export is a job (<see cref="EpubV2ExportJobs"/>): a book not ready within
/// <c>EpubExport:WaitSeconds</c> (60 s) is answered 202 with <c>Retry-After</c>, and the same URL asked again gives it
/// once it is ready, so a long book with its check never meets Cloudflare's 100 s cut.</para>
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
    private readonly EpubV2ExportJobs _jobs;

    public EpubExportV2Controller(EpubV2Exporter exporter, LiliaDbContext db, IStorageService storage, EpubV2Gate gate, IConfiguration config,
        EpubV2ExportJobs jobs)
    {
        _jobs = jobs;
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
    // Over a per-document cap of the owner's plan (8 Dec 2026, #312): a clean export, refused.
    [Lilia.Api.Filters.CapLocked(Lilia.Api.Services.DocumentCapLock.Refused.Export)]
    [HttpGet("epub")]
    [RequireDocumentAccess(Permissions.Read)]
    public async Task<IActionResult> Export(Guid docId, [FromQuery] string? version, [FromQuery] bool? check, CancellationToken ct,
        [FromQuery] bool? ace = null)
    {
        // The download's [Activity] line (15 Dec 2026, "Trace download actions from ui"). EPUB has no price in the plans'
        // creditPoints, so the one wallet doesn't charge it.
        if (bool.TryParse(Request.Query["download"], out var asDownload) && asDownload)
            Lilia.Api.Features.Steps.Activity.WebActivityMiddleware.Name(HttpContext, "export epub");
        var (target, error) = await _exporter.ResolveTargetAsync(version, ct);
        if (target is null) return BadRequest(new { error = "epub_version", message = error });

        var user = User.FindFirst("sub")?.Value ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (!await _db.Documents.AnyAsync(d => d.Id == docId, ct)) return NotFound();
        var runCheck = check ?? _config.GetValue<bool?>("EpubExport:CheckByDefault") ?? false;
        // ace=false (4 Dec 2026): checked by EPUBCheck only, the writer's choice after Ace ran out of time on their book.
        var runAce = ace ?? true;

        // The export as a job (3 Dec 2026, the big-book 524): keyed by the document's version, so an edit starts a new
        // one and asking again while it runs joins it.
        var documentVersion = HttpContext.RequestServices.GetService<Lilia.Api.Services.DocumentVersions>() is { } versions
            ? await versions.OfAsync(docId, ct) : null;
        var key = $"{user}|{docId}|{documentVersion ?? DateTime.UtcNow.Ticks.ToString()}|{target.Slug}|{runCheck}|{runAce}";
        var scopes = HttpContext.RequestServices.GetRequiredService<IServiceScopeFactory>();
        var slug = target.Slug;
        var job = _jobs.GetOrStart(key, () => RunAsync(scopes, docId, user, slug, runCheck, runAce));

        var wait = TimeSpan.FromSeconds(Math.Clamp(_config.GetValue<double?>("EpubExport:WaitSeconds") ?? 60, 0, 90));
        if (!job.IsCompleted && (wait <= TimeSpan.Zero || await Task.WhenAny(job, Task.Delay(wait, ct)) != job))
        {
            Response.Headers.RetryAfter = EpubV2ExportJobs.RetryAfterSeconds.ToString();
            Response.Headers.CacheControl = "no-store";
            return StatusCode(StatusCodes.Status202Accepted, new
            {
                status = "preparing",
                message = runCheck ? "Your EPUB is still being made and checked. A long book takes a minute or two." : "Your EPUB is still being made.",
                retryAfterSeconds = EpubV2ExportJobs.RetryAfterSeconds,
            });
        }
        var outcome = await job;
        // Exactly one caller takes a finished book; another arriving at the same moment starts the export again.
        if (!_jobs.Take(key, job)) return await Export(docId, version, check, ct, ace);
        outcome.Error?.Throw();
        foreach (var (name, value) in outcome.Headers) Response.Headers[name] = value;
        if (outcome.Status is { } status)
        {
            outcome.Discard();
            return StatusCode(status, outcome.Body);
        }
        var file = new FileStream(outcome.Path!, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024,
            FileOptions.Asynchronous | FileOptions.DeleteOnClose);
        return File(file, "application/epub+zip", outcome.FileName);
    }

    /// <summary>One export (and its check) in a scope of its own, outside the request: the book in a temp file, or the answer to give.</summary>
    private static async Task<EpubV2JobOutcome> RunAsync(IServiceScopeFactory scopes, Guid docId, string? user, string slug, bool runCheck,
        bool runAce = true)
    {
        Lilia.Engines.CompileSlots.Detach();
        // The job's caches (pictures, fragments, the check's verdict) are the person's (4 Dec 2026): said here, where the
        // job runs detached from its request, rather than left to what the request's context carried over.
        Lilia.Api.Services.CacheOwner.Set(user);
        await using var scope = scopes.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var exporter = sp.GetRequiredService<EpubV2Exporter>();
        var (target, error) = await exporter.ResolveTargetAsync(slug);
        if (target is null) return new EpubV2JobOutcome { Status = StatusCodes.Status400BadRequest, Body = new { error = "epub_version", message = error } };
        var source = await EpubV2DbDocumentSource.OpenAsync(sp.GetRequiredService<LiliaDbContext>(), sp.GetRequiredService<IStorageService>(), docId, default, user);
        if (source is null) return new EpubV2JobOutcome { Status = StatusCodes.Status404NotFound, Body = new { error = "not_found" } };

        var path = Path.Combine(Path.GetTempPath(), $"lilia-epub-{Guid.NewGuid():N}.epub");
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            EpubV2ExportResult result;
            // Shared for reading: the checkers read the file by its path while it is open.
            await using (var file = new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.Read, 64 * 1024, FileOptions.Asynchronous))
            {
                result = await exporter.ExportAsync(source, target, file);
                await file.FlushAsync();
            }
            headers["X-Lilia-Epub-Version"] = result.Target;
            headers["X-Lilia-Epub-Warnings"] = result.Warnings.Count.ToString();
            // The warnings themselves (4 Dec 2026), so the writer sees why: short lines, URL-encoded, capped.
            if (result.Warnings.Count > 0) headers["X-Lilia-Epub-Warning-List"] = EpubV2WarningList.Header(result.Warnings);
            headers["X-Lilia-Epub-Seconds"] = (result.Timings.Where(t => t.Key is "outline" or "prepass" or "write" or "package").Sum(t => t.Value) / 1000.0)
                .ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            if (runCheck)
            {
                var report = await sp.GetRequiredService<EpubV2Gate>().CheckAsync(path, result, target, runAce: runAce);
                // Ace out of time with EPUBCheck errors: the errors are the answer (422 below), as for any failed check.
                if (report.TimedOut is { } slow && (slow != "ace" || report.EpubCheckPassed))
                {
                    // A checker that ran out of time on a big book isn't a checker missing from the server (4 Dec 2026): its
                    // own answer, with EPUBCheck's verdict, so the web can offer the book checked by EPUBCheck only.
                    System.IO.File.Delete(path);
                    return new EpubV2JobOutcome
                    {
                        Headers = headers, Status = StatusCodes.Status503ServiceUnavailable,
                        Body = new
                        {
                            error = "epub_check_timed_out", checker = slow, epubcheckPassed = report.EpubCheckPassed,
                            message = slow == "ace"
                                ? "The accessibility check (Ace) didn't finish for a book this size. EPUBCheck found no errors: you can download the book checked by EPUBCheck only."
                                : "The EPUB check (EPUBCheck) didn't finish for a book this size.",
                            version = result.Target, exportWarnings = EpubV2WarningList.Lines(result.Warnings),
                        },
                    };
                }
                if (report.Unavailable is { } why && report.TimedOut is null)
                {
                    System.IO.File.Delete(path);
                    return new EpubV2JobOutcome
                    {
                        Headers = headers, Status = StatusCodes.Status503ServiceUnavailable,
                        Body = new { error = "epub_check_unavailable", message = why, version = result.Target, exportWarnings = EpubV2WarningList.Lines(result.Warnings) },
                    };
                }
                if (!report.Passed)
                {
                    System.IO.File.Delete(path);
                    return new EpubV2JobOutcome
                    {
                        Headers = headers, Status = StatusCodes.Status422UnprocessableEntity,
                        Body = new
                        {
                            error = "epub_check_failed",
                            message = $"The EPUB was made but didn't pass the checks ({report.Errors} blocking, {report.Warnings} other): it isn't offered.",
                            version = result.Target, tools = report.Tools, errors = report.Errors, warnings = report.Warnings,
                            exportWarnings = EpubV2WarningList.Lines(result.Warnings),
                            findings = report.Findings.Select(f => new
                            {
                                f.Tool, f.Severity, f.Id, f.Message, f.File, f.Line, f.Block, f.BlockId, f.BlockType, f.Variant, f.Construct, blocking = f.Blocks,
                            }),
                        },
                    };
                }
                // 12 Dec 2026 (the accessible-maths audit): a book that passed the full check says so in its metadata,
                // the conformance claim the European Accessibility Act expects (EpubV2Conformance says when, and what).
                if (EpubV2Conformance.CanClaim(report, target.IsEpub2))
                {
                    EpubV2Conformance.Claim(path, EpubV2Conformance.CertifiedBy(report.Tools));
                    headers["X-Lilia-Epub-Conforms-To"] = EpubV2Conformance.ConformsTo;
                }
                headers["X-Lilia-Epub-Check"] = "passed";
                headers["X-Lilia-Epub-Check-Warnings"] = report.Warnings.ToString();
                headers["X-Lilia-Epub-Check-Tools"] = string.Join("; ", report.Tools.Select(t => $"{t.Key}={t.Value}"));
            }
            else headers["X-Lilia-Epub-Check"] = "not-run";
            var name = Regex.Replace(source.Document.Title, @"[\\/:*?""<>|\x00-\x1F]", "_").Trim();
            return new EpubV2JobOutcome { Path = path, Headers = headers, FileName = (name.Length == 0 ? "document" : name) + ".epub" };
        }
        catch
        {
            try { System.IO.File.Delete(path); } catch { /* a temp file */ }
            throw;
        }
    }
}

/// <summary>
/// The export's warnings as a short list (4 Dec 2026, the comparison's fix 9): the count alone
/// (<c>X-Lilia-Epub-Warnings: 2</c>) didn't say what to fix. At most <see cref="MaxLines"/> distinct lines of at most
/// <see cref="MaxLength"/> characters, then "… and N more". In a header it is URL-encoded, lines joined by a newline
/// (<c>decodeURIComponent(h).split("\n")</c>), and kept under 4 KB.
/// </summary>
public static class EpubV2WarningList
{
    public const int MaxLines = 20;
    public const int MaxLength = 160;
    private const int MaxHeader = 4000;

    public static List<string> Lines(IReadOnlyList<string> warnings)
    {
        var distinct = warnings.Distinct(StringComparer.Ordinal).ToList();
        var lines = distinct.Take(MaxLines).Select(w => w.Length <= MaxLength ? w : w[..(MaxLength - 1)] + "…").ToList();
        if (distinct.Count > lines.Count) lines.Add($"… and {distinct.Count - lines.Count} more");
        return lines;
    }

    public static string Header(IReadOnlyList<string> warnings)
    {
        var lines = Lines(warnings);
        var more = lines.Count > 0 && lines[^1].StartsWith("… and ", StringComparison.Ordinal) ? lines.Count - 1 : lines.Count;
        var total = warnings.Distinct(StringComparer.Ordinal).Count();
        while (true)
        {
            var kept = lines.Take(more).ToList();
            if (total > more) kept.Add($"… and {total - more} more");
            var encoded = Uri.EscapeDataString(string.Join("\n", kept));
            if (encoded.Length <= MaxHeader || more == 0) return encoded;
            more--;
        }
    }
}
