using Lilia.Api.Features.Platform.Contracts;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;

namespace Lilia.Api.Features.EpubValidate;

/// <summary>
/// <c>POST /api/epub/validate</c> (multipart, one <c>.epub</c>): EPUBCheck and Ace on any book (12 Dec 2026, the EPUB
/// validator, step 1). Behind <c>Features:EpubValidate</c>, off by default: off, the controller doesn't exist (404 for
/// everyone, before sign-in). Signed-in only for now; the anonymous public page is a later step.
///
/// <para>The upload is streamed straight into a private temp folder (never held in the API's memory), up to
/// <c>EpubValidate:MaxUploadMegabytes</c> (30 MB); the body limit is set from it before the body is read, and a declared
/// length over it is refused unread. A busy server (the check slot taken and the line full) answers 503 with
/// <c>Retry-After</c> before the body is read.</para>
///
/// <para>Step 2 (12 Dec 2026): every finding keeps its raw fields and gains plain ones (category, title, meaning, fix,
/// where, known) from <see cref="EpubMessageCatalog"/>; <c>summary</c> counts the findings per category and <c>groups</c>
/// gives them by category, one issue per message id (<see cref="EpubValidationView"/>).</para>
///
/// <para>Answers: 200 with the report (whether or not the book passes; <c>passed</c> says), 400 not an EPUB, 413 too big
/// (the upload or unpacked), 422 DRM, 503 busy or a checker missing.</para>
/// </summary>
[ApiController]
[FeatureGate("Features:EpubValidate")]
[Route("api/epub")]
[Authorize]
public sealed class EpubValidateController : ControllerBase
{
    private readonly EpubUploadValidator _validator;
    private readonly ILogger<EpubValidateController> _logger;

    public EpubValidateController(EpubUploadValidator validator, ILogger<EpubValidateController> logger)
    {
        _validator = validator;
        _logger = logger;
    }

    [HttpPost("validate")]
    [RequestSizeLimit(100L * 1024 * 1024)]
    public async Task<IActionResult> Validate()
    {
        // No parameters, not even a CancellationToken: with any, MVC builds its value providers, and the form one reads
        // the whole form (the file buffered) before this runs, past the body limit set below.
        var ct = HttpContext.RequestAborted;
        var max = _validator.MaxUploadBytes;
        // The form around the file: boundaries and part headers.
        var bodyLimit = max + 64 * 1024;
        if (HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit) limit.MaxRequestBodySize = bodyLimit;
        if (Request.ContentLength is { } declared && declared > bodyLimit) return TooLarge(declared, max);
        if (_validator.Busy) return Busy(_validator.Queue.RetryAfterSeconds);

        if (!MediaTypeHeaderValue.TryParse(Request.ContentType, out var type) || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 } boundary)
            return BadRequest(new { error = "epub_upload_form", message = "Send the book as a form upload (multipart/form-data) with one .epub file." });

        var work = _validator.NewWorkFolder();
        var handed = false;
        try
        {
            var path = Path.Combine(work, "book.epub");
            long size = 0;
            var files = 0;
            var reader = new MultipartReader(boundary, Request.Body);
            try
            {
                while (await reader.ReadNextSectionAsync(ct) is { } section)
                {
                    if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition) || !disposition.IsFileDisposition())
                        continue;
                    if (++files > 1)
                        return BadRequest(new { error = "epub_upload_form", message = "Send one book at a time." });
                    // The file's name isn't trusted either way: its content says whether it is an EPUB (the inspector).
                    await using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous);
                    var buffer = new byte[64 * 1024];
                    int n;
                    while ((n = await section.Body.ReadAsync(buffer, ct)) > 0)
                    {
                        size += n;
                        if (size > max) return TooLarge(null, max);
                        await file.WriteAsync(buffer.AsMemory(0, n), ct);
                    }
                }
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode == StatusCodes.Status413PayloadTooLarge)
            {
                return TooLarge(null, max);
            }
            catch (IOException ex) when (ex is not FileNotFoundException)
            {
                _logger.LogInformation("[EpubValidate] upload not read: {Error}", ex.Message);
                return BadRequest(new { error = "epub_upload_form", message = "The upload was cut short or isn't a well-formed form. Send the book again." });
            }
            if (files == 0 || size == 0)
                return BadRequest(new { error = "epub_upload_form", message = "No book was sent: attach one .epub file." });

            handed = true;
            var report = await _validator.ValidateAsync(work, ct);
            // Step 2 (12 Dec 2026): each finding also in plain words (EpubMessageCatalog), and the findings grouped by
            // category with counts. English only for now; ?lang= picks another language once its texts exist.
            var catalog = EpubMessageCatalog.Default;
            var lang = Request.Query["lang"].ToString() is { Length: > 0 and < 12 } l ? l.ToLowerInvariant() : null;
            var summary = EpubValidationView.Count(report.Findings);
            return Ok(new
            {
                passed = report.Passed,
                verdict = EpubValidationView.Verdict(report, summary),
                epubVersion = report.EpubVersion,
                tools = report.Tools,
                errors = report.Errors,
                warnings = report.Warnings,
                summary,
                groups = EpubValidationView.Groups(report.Findings, catalog, lang),
                findings = report.Findings.Select(f =>
                {
                    var plain = catalog.Plain(f, lang);
                    return new
                    {
                        f.Tool, f.Severity, f.Id, f.Message, f.File, f.Line, f.Location, blocking = f.Blocking,
                        plain.Category, plain.Title, plain.Meaning, plain.Fix, plain.Where, plain.Known,
                    };
                }),
                unavailable = report.Unavailable,
                timedOut = report.TimedOut,
                overMemory = report.OverMemory,
                aceSampled = report.AceSampled,
                aceChapters = report.AceSampled ? new { read = report.AceChaptersRead, of = report.AceChaptersOf } : null,
                limits = report.Limits,
                timings = report.Timings,
                sizeBytes = size,
            });
        }
        catch (EpubUploadRefusedException ex)
        {
            return StatusCode(ex.Status, new { error = ex.Code, message = ex.Message });
        }
        catch (EpubCheckBusyException ex)
        {
            return Busy(ex.RetryAfterSeconds);
        }
        finally
        {
            // The validator removes the folder it was handed; anything before that (a refused upload) is removed here.
            if (!handed) _validator.Remove(work);
        }
    }

    private ObjectResult Busy(int seconds)
    {
        Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return StatusCode(StatusCodes.Status503ServiceUnavailable, new
        {
            error = "epub_check_busy",
            message = $"Another book is being checked. Try again in {seconds} s.",
            retryAfterSeconds = seconds,
        });
    }

    private ObjectResult TooLarge(long? bytes, long max) => StatusCode(StatusCodes.Status413PayloadTooLarge, new
    {
        error = "epub_too_large",
        message = bytes is { } b
            ? $"This book is {Lilia.Api.Filters.ImportUploadLimitAttribute.Megabytes(b)}; the checker takes books up to {Lilia.Api.Filters.ImportUploadLimitAttribute.Megabytes(max)}."
            : $"This book is over {Lilia.Api.Filters.ImportUploadLimitAttribute.Megabytes(max)}; the checker takes books up to {Lilia.Api.Filters.ImportUploadLimitAttribute.Megabytes(max)}.",
        maxBytes = max,
    });
}
