namespace Lilia.Api.Features.TypstApp.Services;

/// <summary>A limit a request ran into: its code (for the client), the sentence to show, and the limit itself.</summary>
public sealed record TypstLimitError(string Code, string Message, long Limit);

/// <summary>A request past one of the Beta's limits (the hub turns it into its error).</summary>
public sealed class TypstLimitException(TypstLimitError error) : Exception(error.Message)
{
    public TypstLimitError Error { get; } = error;
}

/// <summary>The codes of the Beta's limits, in a 4xx body's <c>code</c> and at the start of a hub error.</summary>
public static class TypstLimitCodes
{
    /// <summary>A block over <see cref="TypstDocumentStore.MaxSourceLength"/> characters or <see cref="TypstDocumentStore.MaxSourceBytes"/> bytes (400).</summary>
    public const string BlockTooLong = "TYPST_BLOCK_TOO_LONG";
    /// <summary>A document already at <see cref="TypstLimits.MaxBlocksPerDocument"/> blocks (422).</summary>
    public const string BlockLimit = "TYPST_BLOCK_LIMIT";
    /// <summary>A change that would take a document over <see cref="TypstLimits.MaxDocumentChars"/> characters (422).</summary>
    public const string DocumentTooLong = "TYPST_DOCUMENT_TOO_LONG";
    /// <summary>A person who already owns <see cref="TypstLimits.MaxDocumentsPerUser"/> Typst documents (422).</summary>
    public const string DocumentLimit = "TYPST_DOCUMENT_LIMIT";
    /// <summary>A compile stopped by its memory cap (<see cref="TypstLimits.MemoryMaxMb"/>) (422 on the PDF).</summary>
    public const string TooLarge = "TYPST_TOO_LARGE";
    /// <summary>A compile with more than <see cref="TypstLimits.MaxPages"/> pages (422 on the PDF).</summary>
    public const string PageLimit = "TYPST_PAGE_LIMIT";
    /// <summary>A compile whose output is over <see cref="TypstLimits.MaxOutputMb"/> MB (422 on the PDF).</summary>
    public const string OutputLimit = "TYPST_OUTPUT_LIMIT";
    /// <summary>More documents open at once than <see cref="TypstLimits.MaxOpenPerUser"/> (the hub's join).</summary>
    public const string OpenLimit = "TYPST_OPEN_LIMIT";
    /// <summary><c>TypstApp:Cap</c> is <c>required</c> and the user's systemd can't cap Typst here: nothing is compiled (503 on the PDF).</summary>
    public const string CapUnavailable = "TYPST_CAP_UNAVAILABLE";
}

/// <summary>
/// The Typst app's resource limits for a production Beta (13 Dec 2026, the audit's B1–B3 at f61311dd: production shares
/// a 24 GB, swapless server with the LaTeX app, where one runaway compile's OOM would kill everything). Every value is a
/// setting under <c>TypstApp:</c>, read each time (a restart is not needed to change one), clamped to a sane range.
///
/// <list type="bullet">
/// <item><b>Each Typst process</b> (the live <c>typst watch</c> and the PDF's <c>typst compile</c>) runs in its own
/// systemd scope (<see cref="TypstSandbox"/>): <c>MemoryMaxMb</c> (512), <c>CpuQuotaPercent</c> (100: one core),
/// <c>TasksMax</c> (64), and Typst's own <c>--jobs</c> (<c>Jobs</c>, 2). Every scope of one instance is in one slice,
/// <c>lilia-typst-&lt;instance&gt;.slice</c>, capped as a whole at <c>SliceMemoryMaxMb</c> (3,072) with a lower CPU weight
/// (50) than the API's. <c>Cap</c>: <c>auto</c> (the default: capped wherever the user's systemd answers, else uncapped
/// with a warning), <c>required</c> (never uncapped: without the user's systemd nothing is compiled; production's) or
/// <c>none</c>.</item>
/// <item><b>Its output</b>: <c>MaxPages</c> (300) and <c>MaxOutputMb</c> (20); past either the watch is stopped and the
/// document says so (<see cref="PagesMessage"/>).</item>
/// <item><b>The warm compilers</b>: <c>MaxWarm</c> (6) for the API, <c>MaxWarmPerUser</c> (2) per person, and
/// <c>IdleStopMinutes</c> (10): a compiler with no edit for that long stops even with a viewer connected. A person (and a
/// connection) has at most <c>MaxOpenPerUser</c> (3) documents open at once.</item>
/// <item><b>Content</b>: <c>MaxBlocksPerDocument</c> (2,000), <c>MaxDocumentChars</c> (1,000,000) and
/// <c>MaxDocumentsPerUser</c> (50, the Typst documents a person owns), refused with <see cref="TypstLimitCodes"/>.</item>
/// </list>
/// </summary>
public sealed class TypstLimits
{
    private readonly IConfiguration _config;

    public TypstLimits(IConfiguration config) => _config = config;

    private int Int(string key, int fallback, int min, int max) =>
        Math.Clamp(_config.GetValue<int?>("TypstApp:" + key) ?? fallback, min, max);

    /// <summary>Whether the systemd scope is wanted (<c>TypstApp:Cap</c> not <c>none</c>).</summary>
    public bool CapWanted => !string.Equals(_config["TypstApp:Cap"], "none", StringComparison.OrdinalIgnoreCase);

    /// <summary><c>TypstApp:Cap</c> = <c>required</c>: Typst never runs uncapped.</summary>
    public bool CapRequired => string.Equals(_config["TypstApp:Cap"], "required", StringComparison.OrdinalIgnoreCase);

    /// <summary>The slice holding every Typst scope of this instance: its memory as a whole (<c>TypstApp:SliceMemoryMaxMb</c>, 3,072).</summary>
    public int SliceMemoryMaxMb => Int("SliceMemoryMaxMb", 3072, 64, 65536);

    public int MemoryMaxMb => Int("MemoryMaxMb", 512, 32, 16384);
    public int CpuQuotaPercent => Int("CpuQuotaPercent", 100, 10, 6400);
    public int TasksMax => Int("TasksMax", 64, 8, 4096);
    public int Jobs => Int("Jobs", 2, 1, 64);

    public int MaxPages => Int("MaxPages", 300, 1, 100_000);
    public int MaxOutputMb => Int("MaxOutputMb", 20, 1, 10_000);
    public long MaxOutputBytes => MaxOutputMb * 1024L * 1024L;

    public int MaxWarm => Int("MaxWarm", 6, 1, 256);
    public int MaxWarmPerUser => Int("MaxWarmPerUser", 2, 1, 256);
    public int MaxOpenPerUser => Int("MaxOpenPerUser", 3, 1, 256);

    /// <summary><c>TypstApp:IdleStopMinutes</c> (10; a fraction is allowed, for the tests).</summary>
    public TimeSpan IdleStop => TimeSpan.FromMinutes(Math.Clamp(_config.GetValue<double?>("TypstApp:IdleStopMinutes") ?? 10, 0.001, 24 * 60));

    public int MaxBlocksPerDocument => Int("MaxBlocksPerDocument", 2000, 1, 1_000_000);
    public int MaxDocumentChars => Int("MaxDocumentChars", 1_000_000, 1, 100_000_000);
    public int MaxDocumentsPerUser => Int("MaxDocumentsPerUser", 50, 1, 1_000_000);

    // ---- what the document says -------------------------------------------------------------------------------------

    public string PagesMessage => $"This document is over the Beta's limit of {MaxPages:N0} pages.";
    public string OutputMessage => $"This document's pages are over the Beta's limit of {MaxOutputMb:N0} MB.";
    public string OpenMessage => $"You have the Beta's limit of {MaxOpenPerUser:N0} Typst documents open: close one to open another.";
    public const string CapUnavailableMessage = "Typst is unavailable right now: the server can't limit its memory. Try again later.";
    public string TooLargeMessage(string what) =>
        $"This document is too large to {what}: it needs more than the Beta's {MemoryMaxMb:N0} MB of memory.";
}
