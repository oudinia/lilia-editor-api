namespace Lilia.Core.Entities;

/// <summary>
/// One action someone took (14 Dec 2026, the owner: "strong tracing", a pulse of what people do), the same as the API's
/// <c>[Activity]</c> log line: a connector (MCP) call, a write through the API, or a document opened in the editor.
/// Written in the background by the API (<c>Features/Steps/Activity</c>), never on a request's path; kept 90 days
/// (<c>Activity:RetentionDays</c>); read by the admin console's Activity log.
///
/// <para>No content, ever: no document text, titles, formulas, search words, tool arguments, emails or addresses. The
/// action is a tool's name, an MCP method, or a route template (<c>PUT /api/documents/{id}</c>), never a raw path.</para>
/// </summary>
public class ActivityEntry
{
    /// <summary>
    /// The connector calls that set a connection up rather than do something the person asked for: the admin's "hide
    /// setup calls" leaves them out.
    /// </summary>
    public static readonly string[] SetupActions =
        ["initialize", "tools/list", "prompts/list", "resources/list", "resources/templates/list", "logging/setLevel"];

    /// <summary>
    /// Rows copied from before the log existed (14 Dec 2026: user_steps, audit_logs, connected_app_approvals and
    /// ai_conversations up to its first live row): <c>source</c> is "history", a connector step's action starts with
    /// "mcp ", and there's no duration.
    /// </summary>
    public const string HistorySource = "history";

    /// <summary>The setup calls as the copied history names them ("mcp tools/list").</summary>
    public static readonly string[] HistorySetupActions = SetupActions.Select(a => "mcp " + a).ToArray();

    /// <summary>Whether a row is a setup call, live or copied.</summary>
    public static bool IsSetup(string source, string action) =>
        (source == "mcp" && SetupActions.Contains(action)) || (source == HistorySource && HistorySetupActions.Contains(action));

    /// <summary>Whether a row came from a connected app, live or copied.</summary>
    public static bool IsConnector(string source, string action) =>
        source == "mcp" || (source == HistorySource && action.StartsWith("mcp ", StringComparison.Ordinal));

    public long Id { get; set; }

    /// <summary>When it ended (a setup call: when it arrived), UTC.</summary>
    public DateTime At { get; set; }

    /// <summary>The person; null for a write nobody was signed in for (a sign-in email asked for).</summary>
    public string? UserId { get; set; }

    /// <summary><c>mcp</c>, <c>web</c> or <c>hub</c>.</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>The tool (<c>add_block</c>), the MCP method (<c>tools/list</c>), <c>PUT /api/documents/{id}</c>, or the hub method.</summary>
    public string Action { get; set; } = string.Empty;

    /// <summary>The document the action was about, when the call or route names one: its id only.</summary>
    public Guid? DocumentId { get; set; }

    /// <summary>The connected app for a connector call: Claude, ChatGPT, … or <c>other</c>; null otherwise.</summary>
    public string? App { get; set; }

    /// <summary><c>ok</c>, <c>error</c>, <c>refused</c>, <c>limit</c>, or (web) the status code; null for an MCP setup call.</summary>
    public string? Result { get; set; }

    /// <summary>How long it took; null for an MCP setup call (logged as it arrives).</summary>
    public int? ElapsedMs { get; set; }
}
