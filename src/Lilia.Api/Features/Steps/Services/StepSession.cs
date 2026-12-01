using System.Security.Claims;
using System.Text.RegularExpressions;
using Lilia.Api.Features.Steps.Contracts;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// A request's session and source, worked out once and kept on the request (30 Nov 2026). The web sends its tab's
/// session (<c>X-Lilia-Session</c>); the connector the MCP transport's <c>Mcp-Session-Id</c> when there is one (it runs
/// stateless, so mostly not); without either, the server keeps one per person and source until 30 minutes of silence.
/// The first request of a session records <c>session.start</c> (with the device class), and a connected app's first
/// call seen records <c>connector.connected</c>.
/// </summary>
public sealed partial class StepSession(StepCoalescer coalescer)
{
    public const string WebHeader = "X-Lilia-Session";
    public const string McpHeader = "Mcp-Session-Id";
    private const string ItemKey = "lilia.steps.session";

    [GeneratedRegex("^[A-Za-z0-9_-]{8,64}$")] private static partial Regex Valid();

    public sealed record SessionOfRequest(string UserId, string SessionId, string Source);

    public static string? UserIdOf(ClaimsPrincipal? user) =>
        user?.Identity?.IsAuthenticated == true
            ? user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value
            : null;

    /// <summary>The request's session, or null when nobody is signed in. Records the session's first steps through <paramref name="steps"/>.</summary>
    public SessionOfRequest? Resolve(HttpContext http, IUserSteps steps)
    {
        if (http.Items.TryGetValue(ItemKey, out var known)) return known as SessionOfRequest;
        var userId = UserIdOf(http.User);
        if (string.IsNullOrEmpty(userId)) return null;

        var clientId = http.User.FindFirst("client_id")?.Value;
        var connector = clientId is not null || http.Request.Path.StartsWithSegments("/api/mcp");
        var source = connector ? StepSources.Connector : StepSources.Web;
        var header = http.Request.Headers[connector ? McpHeader : WebHeader].FirstOrDefault();
        var sessionId = header is not null && Valid().IsMatch(header) ? header : coalescer.SessionFor(userId, source);
        var info = new SessionOfRequest(userId, sessionId, source);
        http.Items[ItemKey] = info;

        var agent = http.Request.Headers.UserAgent.ToString();
        if (coalescer.Allow($"session|{userId}|{sessionId}", TimeSpan.FromDays(1)))
            steps.Record(new StepEntry(userId, StepKinds.SessionStart, Detail: connector ? DeviceClass.AppOf(agent) : DeviceClass.Of(agent),
                Source: source, SessionId: sessionId));
        // Where the app was found: the connector URL published per listing carries ?ref= (1 Dec 2026). Kept from the first
        // request that carried it, per app and person, in case an app drops the query later; none → "direct".
        var refSeen = connector ? ConnectorRef.Parse(http.Request.Query["ref"].FirstOrDefault()) : null;
        var reference = clientId is null ? refSeen : coalescer.Remember($"ref|{userId}|{clientId}", refSeen);
        if (clientId is not null && coalescer.Allow($"client|{userId}|{clientId}", TimeSpan.FromDays(7)))
            steps.Record(new StepEntry(userId, StepKinds.ConnectorConnected,
                Detail: $"{DeviceClass.AppOf(agent)} ({Short(clientId)}); ref={reference ?? ConnectorRef.Direct}",
                Source: source, SessionId: sessionId, OnlyIfFirst: true));
        return info;
    }

    /// <summary>The app's registration id, cut to its last 12 characters: enough to tell two apps apart.</summary>
    private static string Short(string clientId)
    {
        var safe = new string(clientId.Where(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_').ToArray());
        return safe.Length <= 12 ? safe : safe[^12..];
    }
}
