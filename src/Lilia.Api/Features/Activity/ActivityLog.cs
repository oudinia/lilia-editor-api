using System.Security.Claims;
using Lilia.Api.Features.Steps.Services;
using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Features.Activity;

/// <summary>
/// One action someone took (14 Dec 2026, the owner: "strong tracing", one log line per action, to get a pulse of what
/// people do): a connector call, a write through the API, or opening a document in the editor. Ids and names only, never
/// content: no document text, titles, formulas, search words, tool arguments or emails.
/// </summary>
/// <param name="Source"><c>mcp</c>, <c>web</c> or <c>hub</c>.</param>
/// <param name="Action">The tool, the MCP method, <c>POST /api/documents/{id}</c> (the route template), or the hub method.</param>
/// <param name="Result"><c>ok</c>, <c>error</c>, <c>refused</c>, <c>limit</c>, or (web) the status code; null for an MCP setup call.</param>
public sealed record ActivityEvent(
    string Source,
    string Action,
    string? UserId,
    string? App,
    Guid? DocumentId,
    string? Result,
    int? ElapsedMs)
{
    public DateTimeOffset At { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>An MCP call that sets the connection up (initialize, tools/list…), not one the person asked for.</summary>
    public bool Setup => Source == ActivityLog.Mcp && Result is null;
}

/// <summary>Something else that wants each action (the activity table comes next); called after the line is written.</summary>
public interface IActivityObserver
{
    void Observe(ActivityEvent activity);
}

/// <summary>
/// Writes each <see cref="ActivityEvent"/> as one Information line starting <c>[Activity]</c>, under its own category
/// (<see cref="Category"/>) so the activity file (<see cref="ActivityFile"/>) keeps those lines only. Never throws: an
/// action is never worth a failed request.
/// </summary>
public sealed class ActivityLog(ILoggerFactory loggers, IEnumerable<IActivityObserver> observers)
{
    public const string Category = "Lilia.Activity";
    public const string Mcp = "mcp", Web = "web", Hub = "hub";

    private readonly ILogger _log = loggers.CreateLogger(Category);
    private readonly IActivityObserver[] _observers = observers.ToArray();

    public void Record(ActivityEvent e)
    {
        try
        {
            var user = e.UserId ?? "-";
            var doc = e.DocumentId?.ToString() ?? "-";
            var app = e.App ?? "-";
            var ms = e.ElapsedMs ?? 0;
            switch (e.Source)
            {
                case Web:
                    _log.LogInformation("[Activity] web {Action} user={UserId} doc={DocId} status={Result} {ElapsedMs}ms",
                        e.Action, user, doc, e.Result ?? "-", ms);
                    break;
                case Hub:
                    _log.LogInformation("[Activity] hub {Action} user={UserId} doc={DocId} result={Result} {ElapsedMs}ms",
                        e.Action, user, doc, e.Result ?? "-", ms);
                    break;
                default:
                    if (e.Setup)
                        _log.LogInformation("[Activity] mcp {Action} user={UserId} app={App}", e.Action, user, app);
                    else
                        _log.LogInformation("[Activity] mcp {Action} user={UserId} app={App} doc={DocId} result={Result} {ElapsedMs}ms",
                            e.Action, user, app, doc, e.Result, ms);
                    break;
            }
        }
        catch
        {
            // A log line is never worth a failed request.
        }
        foreach (var o in _observers)
        {
            try { o.Observe(e); }
            catch { }
        }
    }

    /// <summary>
    /// The connected app, as a short word: Claude, ChatGPT, Mistral, Cursor, else the client's own short name, else
    /// <c>other</c>. From, in order: the client's name this call carries, the one its <c>initialize</c> gave (remembered per
    /// person and app, the server being stateless), the name the connector's sign-in gave (cached when a tool asked
    /// Stytch for it; never fetched here), and the User-Agent. Never a network call.
    /// </summary>
    internal static string AppOf(IServiceProvider? services, ClaimsPrincipal? user, string? clientName)
    {
        var name = ConnectorSteps.Clean(clientName);
        var userId = StepSession.UserIdOf(user);
        if (name is null && userId is not null && services?.GetService<StepCoalescer>() is { } memory)
            name = memory.Remember(ConnectorSteps.ClientKey(userId, user), null);
        if (name is null && user?.FindFirst("client_id")?.Value is { } clientId
            && services?.GetService<IMemoryCache>() is { } cache && cache.TryGetValue($"mcp-app:{clientId}", out string? signedIn))
            name = ConnectorSteps.Clean(signedIn);
        var known = DeviceClass.AppOf(name);
        if (known != "app") return known;
        var agent = services?.GetService<IHttpContextAccessor>()?.HttpContext?.Request.Headers.UserAgent.ToString();
        known = DeviceClass.AppOf(agent);
        if (known != "app") return known;
        return name?.Replace(' ', '_') ?? "other";
    }
}

/// <summary>
/// How an MCP call ended when an inner filter knows better than the reply's error flag: the daily or monthly allowance
/// refused it (<c>limit</c>). Carried down the call by an <see cref="AsyncLocal{T}"/> box the outer filter opens.
/// </summary>
public static class ActivityOutcome
{
    private static readonly AsyncLocal<Box?> Current = new();

    public sealed class Box
    {
        public string? Result { get; set; }
    }

    /// <summary>Opens the box for one call; <see cref="Mark"/> fills it.</summary>
    public static Box Open() => Current.Value = new Box();

    /// <summary>Says how the current call ended (<c>limit</c>, <c>refused</c>). Nothing happens outside an opened call.</summary>
    public static void Mark(string result)
    {
        if (Current.Value is { } box) box.Result = result;
    }
}

/// <summary>
/// Where the activity lines are kept across restarts (14 Dec 2026): production's console log starts over at every
/// restart, and the request log keeps 7 days. <c>Logging:ActivityPath</c> sets the file (a rolling name: the date goes
/// before the extension); empty turns it off. Unset: production keeps them in
/// <c>~/.local/share/lilia/logs/activity-YYYYMMDD.log</c>, outside every build folder; other environments (the test
/// copy, development, tests) keep none, so their lines never mix with production's.
/// </summary>
public static class ActivityFile
{
    public const string Setting = "Logging:ActivityPath";
    public const int RetainedDays = 90;
    public const string OutputTemplate = "{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Message:lj}{NewLine}";

    public static string? PathFrom(IConfiguration config, IHostEnvironment env)
    {
        var configured = config[Setting];
        if (configured is not null) return configured.Trim() is { Length: > 0 } p ? Expand(p) : null;
        return env.IsProduction() ? Expand("~/.local/share/lilia/logs/activity-.log") : null;
    }

    internal static string Expand(string path) =>
        path == "~" || path.StartsWith("~/", StringComparison.Ordinal)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), path.Length > 2 ? path[2..] : "")
            : path;
}
