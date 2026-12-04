using System.Globalization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lilia.Api.Filters;

/// <summary>
/// How big a file the editor's import takes (4 Dec 2026), stated once: <c>Imports:MaxUploadMegabytes</c>, 50 by default.
/// It is the file's size; the request may be a little bigger (the multipart form around it, or base64 in JSON).
/// Cloudflare refuses a request body over 100 MB (free plan), so this stays under that.
/// </summary>
public sealed class ImportUploadOptions
{
    public const string Section = "Imports";

    public int MaxUploadMegabytes { get; set; } = 50;

    public long MaxUploadBytes => Math.Max(1, MaxUploadMegabytes) * 1024L * 1024L;

    /// <summary>The section as configured (environment, Doppler or appsettings), defaults where unset.</summary>
    public static ImportUploadOptions From(IConfiguration config)
    {
        var options = new ImportUploadOptions();
        config.GetSection(Section).Bind(options);
        return options;
    }
}

/// <summary>
/// The size cap of an import upload, with an answer a person can read (4 Dec 2026, the tester's 18.6 MB Tenniel Alice).
///
/// <para>Before: each route had its own <c>[RequestSizeLimit]</c> (15 MB for <c>imports/latex</c> and <c>imports/epub</c>,
/// Kestrel's 30 MB default elsewhere). A bigger upload broke while the form was read, ASP.NET turned that into a model
/// error, and <c>[ApiController]</c> answered 400 "One or more validation errors occurred." with no <c>message</c>: the
/// import page showed nothing readable.</para>
///
/// <para>Now: one limit from <see cref="ImportUploadOptions"/>; the request's body limit is set from it before anything
/// reads the body; a request whose declared length is over is refused before it is read; the form is read here, so a body
/// cut short by the limit (no length declared) is caught here too; and each file is measured. Every refusal is a 413
/// with <c>code: "UPLOAD_TOO_LARGE"</c>, the file's size and the limit, and a sentence saying both.</para>
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class ImportUploadLimitAttribute : Attribute, IFilterFactory, IOrderedFilter
{
    /// <summary>The file travels as base64 inside a JSON body (<c>POST /api/lilia/jobs/import</c>): a third bigger.</summary>
    public bool Base64Json { get; init; }

    // Before model binding, and before MVC's own request-size filters.
    public int Order => -3000;

    public bool IsReusable => true;

    public IFilterMetadata CreateInstance(IServiceProvider services) =>
        new ImportUploadLimitFilter(ImportUploadOptions.From(services.GetRequiredService<IConfiguration>()).MaxUploadBytes, Base64Json);

    /// <summary>What a multipart form adds around the file (boundaries, headers, small fields).</summary>
    public const long FormOverheadBytes = 1024 * 1024;

    /// <summary>The largest request body for a file of <paramref name="maxFileBytes"/>.</summary>
    public static long BodyLimit(long maxFileBytes, bool base64Json) =>
        base64Json ? (maxFileBytes + 2) / 3 * 4 + FormOverheadBytes : maxFileBytes + FormOverheadBytes;

    /// <summary>"18.6 MB", "50 MB".</summary>
    public static string Megabytes(long bytes)
    {
        var mb = bytes / 1024.0 / 1024.0;
        return (Math.Abs(mb - Math.Round(mb)) < 0.05 ? Math.Round(mb).ToString("0", CultureInfo.InvariantCulture)
            : mb.ToString("0.0", CultureInfo.InvariantCulture)) + " MB";
    }

    /// <summary>The 413's sentence: the file's size when known, and the limit.</summary>
    public static string Message(long? fileBytes, long maxFileBytes) => fileBytes is { } size
        ? $"This file is {Megabytes(size)}; Lilia imports files up to {Megabytes(maxFileBytes)}."
        : $"This file is over {Megabytes(maxFileBytes)}; Lilia imports files up to {Megabytes(maxFileBytes)}.";

    public static IActionResult TooLarge(long? fileBytes, long maxFileBytes) => new ObjectResult(new
    {
        message = Message(fileBytes, maxFileBytes),
        code = "UPLOAD_TOO_LARGE",
        sizeBytes = fileBytes,
        limitBytes = maxFileBytes,
    })
    { StatusCode = StatusCodes.Status413PayloadTooLarge };

    private sealed class ImportUploadLimitFilter(long maxFileBytes, bool base64Json) : IAsyncResourceFilter
    {
        public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
        {
            var http = context.HttpContext;
            var request = http.Request;
            var bodyLimit = BodyLimit(maxFileBytes, base64Json);
            if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } size) size.MaxRequestBodySize = bodyLimit;

            if (request.ContentLength is { } length && length > bodyLimit)
            {
                context.Result = TooLarge(base64Json ? length / 4 * 3 : length, maxFileBytes);
                return;
            }

            if (!base64Json && request.HasFormContentType)
            {
                IFormCollection form;
                try
                {
                    form = await request.ReadFormAsync(http.RequestAborted);
                }
                catch (Exception ex) when (ex is BadHttpRequestException { StatusCode: StatusCodes.Status413PayloadTooLarge }
                                               or InvalidDataException && ex.Message.Contains("limit", StringComparison.OrdinalIgnoreCase))
                {
                    context.Result = TooLarge(null, maxFileBytes);
                    return;
                }
                if (form.Files.FirstOrDefault(f => f.Length > maxFileBytes) is { } big)
                {
                    context.Result = TooLarge(big.Length, maxFileBytes);
                    return;
                }
            }

            await next();
        }
    }
}
