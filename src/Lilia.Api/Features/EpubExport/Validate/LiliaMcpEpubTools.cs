using System.ComponentModel;
using Lilia.Api.Features.Platform.Contracts;
using Lilia.Api.Mcp;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lilia.Api.Features.EpubValidate;

/// <summary>
/// <c>validate_epub</c> (12 Dec 2026, the EPUB validator, step 3): checks an EPUB the assistant has with EPUBCheck and
/// DAISY Ace, the same validator as <c>POST /api/epub/validate</c> (the same one-at-a-time slot, line and memory cap),
/// and answers the findings grouped by category in plain words (<see cref="EpubValidationView"/>). It creates no
/// document and keeps nothing: the book is deleted right after the check.
///
/// <list type="bullet">
/// <item>The file comes as <c>import_document</c> takes one: a file name and its bytes in base64 (a <c>data:</c> prefix is
/// fine), up to 10 MB (and never past the validator's own <c>EpubValidate:MaxUploadMegabytes</c>).</item>
/// <item>Behind <c>Features:EpubValidate</c>, as the endpoint: off (production), the tool is left out of the tool list
/// and a call is answered as an unknown tool before anything is counted (<see cref="ListToolsFilter"/>, <see cref="CallToolFilter"/>).</item>
/// <item>Busy (the slot taken and the line full, or no slot within <c>Connector:EpubValidateWaitSeconds</c>, 20 s): the
/// reply says <c>"status": "busy"</c> with <c>retryAfterSeconds</c>, which <see cref="ConnectorAllowance"/> doesn't charge,
/// as the accessible PDF's "preparing". A refusal (not an EPUB, DRM, too big) is an error, not charged either.</item>
/// <item>Priced as <c>epub.validate</c> (<see cref="ConnectorCredits.EpubValidateKey"/>): a plan that doesn't set it pays
/// its compile-or-check price.</item>
/// </list>
/// </summary>
[McpServerToolType]
public sealed class LiliaMcpEpubTools(
    IConfiguration config,
    EpubUploadValidator validator,
    ILogger<LiliaMcpEpubTools> logger)
{
    public const string ToolName = "validate_epub";

    /// <summary>The setting the tool is behind, as the endpoint.</summary>
    public const string Setting = "Features:EpubValidate";

    /// <summary>Base64 for 10 MB, as import_document.</summary>
    private const int MaxBase64Chars = 14_000_000;

    /// <summary>The largest book the connector takes: 10 MB, as import_document, or the validator's own limit if lower.</summary>
    private long MaxBytes => Math.Min(10L * 1024 * 1024, validator.MaxUploadBytes);

    /// <summary>How long a call waits for the check slot before answering busy: <c>Connector:EpubValidateWaitSeconds</c>, 20 s.</summary>
    private TimeSpan SlotWait => TimeSpan.FromSeconds(Math.Clamp(config.GetValue<double?>("Connector:EpubValidateWaitSeconds") ?? 20, 0.1, 120));

    /// <summary>Places given per issue (the endpoint gives 20): the reply stays readable and small.</summary>
    internal const int PlacesPerIssue = 5;

    /// <summary>Issues given per category.</summary>
    internal const int IssuesPerGroup = 25;

    public static bool IsOn(IConfiguration config) => FeatureGateAttribute.IsOn(config, Setting);

    [McpServerTool(Name = ToolName, Title = "Check an EPUB", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Check an EPUB e-book you have (any EPUB, not only one made with Lilia) the way stores do: EPUBCheck (what Apple Books, Google Play, Kobo and Amazon refuse) and DAISY Ace (accessibility). Send it as base64, up to 10 MB. The reply groups the findings by category (blocks stores, warning, accessibility) with counts; each issue has a plain title, what it means for a reader or a store, how to fix it, and where (\"file, line N\"). It creates no document and Lilia keeps nothing. A check takes about 15 to 30 seconds. When the reply has status \"busy\", nothing was charged: call validate_epub again with the same file after retryAfterSeconds. Books under DRM are refused.")]
    public async Task<object> ValidateEpub(
        [Description("The file name, e.g. my-novel.epub.")] string filename,
        [Description("The .epub file, base64 (a data: prefix is fine).")] string content,
        CancellationToken ct = default)
    {
        if (!IsOn(config)) return new { error = $"Unknown tool: '{ToolName}'.", category = "unavailable" };
        var name = string.IsNullOrWhiteSpace(filename) ? "book.epub" : Path.GetFileName(filename.Trim());
        if (string.IsNullOrWhiteSpace(content)) return new { error = "content is empty: give the .epub file as base64.", category = "invalid" };
        if (content.Length > MaxBase64Chars) return new { error = TooLarge(), category = "invalid" };
        var comma = content.IndexOf(',');
        if (content.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0) content = content[(comma + 1)..];
        byte[] bytes;
        try { bytes = Convert.FromBase64String(content.Trim()); }
        catch (FormatException) { return new { error = "An .epub goes as base64: this isn't valid base64.", category = "invalid" }; }
        if (bytes.Length == 0) return new { error = "content is empty: give the .epub file as base64.", category = "invalid" };
        if (bytes.Length > MaxBytes) return new { error = TooLarge(), category = "invalid" };
        if (validator.Busy) return Busy(validator.Queue.RetryAfterSeconds);

        var work = validator.NewWorkFolder();
        var handed = false;
        try
        {
            await File.WriteAllBytesAsync(Path.Combine(work, "book.epub"), bytes, ct);
            handed = true;
            var report = await validator.ValidateAsync(work, ct, SlotWait);
            logger.LogInformation("[Mcp] validate_epub {File} ({Bytes} bytes): {Errors} blocking, {Warnings} other{Unavailable}",
                name, bytes.Length, report.Errors, report.Warnings, report.Unavailable is null ? "" : " (not fully checked)");
            return Reply(name, bytes.Length, report);
        }
        catch (EpubUploadRefusedException ex)
        {
            return new
            {
                error = ex.Message,
                code = ex.Code,
                category = ex.Code == "epub_drm" ? "drm" : "invalid",
            };
        }
        catch (EpubCheckBusyException ex)
        {
            return Busy(ex.RetryAfterSeconds);
        }
        finally
        {
            if (!handed) validator.Remove(work);
        }
    }

    private string TooLarge() =>
        $"This book is over {Lilia.Api.Filters.ImportUploadLimitAttribute.Megabytes(MaxBytes)}, the most the connector takes.";

    /// <summary>The slot is taken: not an error and not charged (ConnectorAllowance.Pending); the assistant calls again.</summary>
    private static object Busy(int seconds) => new
    {
        status = "busy",
        retryAfterSeconds = seconds,
        message = $"Another book is being checked. Call validate_epub again with the same file in {seconds} s. Nothing was charged.",
    };

    private static object Reply(string name, int size, EpubValidationReport report)
    {
        var catalog = EpubMessageCatalog.Default;
        var summary = EpubValidationView.Count(report.Findings);
        var groups = EpubValidationView.Groups(report.Findings, catalog, maxPlaces: PlacesPerIssue, maxIssues: IssuesPerGroup, exampleChars: 300);
        return new
        {
            file = name,
            sizeBytes = size,
            passed = report.Passed,
            verdict = EpubValidationView.Verdict(report, summary),
            epubVersion = report.EpubVersion,
            tools = report.Tools,
            summary,
            groups = groups.Select(g => new
            {
                g.Category,
                g.Label,
                g.Description,
                g.Count,
                issues = g.Issues.Select(i => new
                {
                    i.Id, i.Tool, i.Blocking, i.Title, i.Meaning, i.Fix, i.Count, i.Places,
                    morePlaces = i.MorePlaces > 0 ? i.MorePlaces : (int?)null,
                    // The checker's own words for an id the plain texts don't cover yet.
                    checkerMessage = i.Known ? null : i.Example,
                }),
                moreIssues = g.MoreIssues > 0 ? g.MoreIssues : (int?)null,
            }),
            unavailable = report.Unavailable,
            aceChapters = report.AceSampled ? new { read = report.AceChaptersRead, of = report.AceChaptersOf } : null,
            next = report.Findings.Count == 0 && report.Unavailable is null
                ? "Tell the author the book passed both checks."
                : "Tell the author the verdict, then each group's issues as a table (title, how many, where, how to fix), blocking ones first. Offer to explain a fix in more detail.",
        };
    }

    /// <summary>
    /// The tool list without <c>validate_epub</c> while <c>Features:EpubValidate</c> is off (production).
    /// </summary>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ListToolsFilter(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) => async (request, ct) =>
    {
        var result = await next(request, ct);
        if (!On(request.Services)) result.Tools = result.Tools.Where(t => t.Name != ToolName).ToList();
        return result;
    };

    /// <summary>
    /// A call to <c>validate_epub</c> while <c>Features:EpubValidate</c> is off, answered as an unknown tool. This filter
    /// runs before the credits filter, so nothing is counted.
    /// </summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> CallToolFilter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (request, ct) =>
    {
        if (request.Params?.Name == ToolName && !On(request.Services))
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = $"Unknown tool: '{ToolName}'" }] };
        return await next(request, ct);
    };

    private static bool On(IServiceProvider? services) =>
        services?.GetService<IConfiguration>() is { } config && IsOn(config);
}
