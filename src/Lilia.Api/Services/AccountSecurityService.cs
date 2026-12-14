using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Services;

/// <summary>A signed-in session: kind "browser" (Stytch's) or "desktop" (the desktop app's, Dec 2026).</summary>
public record SignInSessionDto(string Id, DateTime? StartedAt, DateTime? LastActiveAt, string? Device, string? Ip, bool Current, string Kind = "browser");
public record SecurityStatusDto(bool TwoStepEnabled, bool SessionsAvailable);

/// <summary>
/// Two-step sign-in and signed-in sessions (Settings → Security, launch redesign 3b). The authenticator
/// itself is Stytch's (enrolled and checked in the browser); the API remembers who turned it on and,
/// from then on, accepts only sessions that used a second factor, so a password alone no longer
/// reaches the account. Sessions are listed and signed out through Stytch's server API, which needs
/// <c>Stytch:Secret</c>; without it the section isn't offered.
/// </summary>
public class AccountSecurityService
{
    public static readonly TimeSpan FreshFactor = TimeSpan.FromMinutes(10);
    private static readonly string[] SecondFactors = ["totp", "recovery_codes", "recovery_code"];

    private readonly LiliaDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly IConfiguration _config;
    private readonly IHttpClientFactory? _http;
    private readonly ILogger<AccountSecurityService> _logger;
    private readonly TwoStepService? _twoStep;

    public AccountSecurityService(LiliaDbContext db, IMemoryCache cache, IConfiguration config, ILogger<AccountSecurityService> logger,
        IHttpClientFactory? http = null, TwoStepService? twoStep = null)
    {
        _db = db; _cache = cache; _config = config; _logger = logger; _http = http; _twoStep = twoStep;
    }

    /// <summary>
    /// When this session last passed the second step: an authenticator or recovery code (Stytch's
    /// session), or an email code (Lilia's, since 25 Oct). Null if it never did.
    /// </summary>
    public async Task<DateTime?> SecondStepAtAsync(ClaimsPrincipal user, string userId, DateTime now, CancellationToken ct = default)
    {
        var stytch = SecondFactorAt(user);
        var email = _twoStep is null ? null : await _twoStep.PassedAtAsync(userId, SessionId(user), now, ct);
        return stytch is null ? email : email is null ? stytch : (stytch > email ? stytch : email);
    }

    /// <summary>Whether this request has passed the second step: a code in this session, or a trusted device.</summary>
    public async Task<bool> PassedAsync(ClaimsPrincipal user, string userId, string? deviceToken, DateTime now, CancellationToken ct = default) =>
        await SecondStepAtAsync(user, userId, now, ct) is not null
        || (_twoStep is not null && await _twoStep.IsTrustedAsync(userId, deviceToken, now, ct));

    /// <summary>
    /// Whether a hub connection (<c>/hubs/*</c>) has passed the second step (13 Dec 2026, the Typst beta audit B4). As
    /// <see cref="PassedAsync"/>, and also a session that passed on <c>/api</c> through a device still trusted: the
    /// device cookie's path is <c>/api</c>, so it never reaches the hubs (see <see cref="TwoStepService.RememberDeviceSessionAsync"/>).
    /// </summary>
    public async Task<bool> PassedForHubAsync(ClaimsPrincipal user, string userId, string? deviceToken, DateTime now, CancellationToken ct = default) =>
        await PassedAsync(user, userId, deviceToken, now, ct)
        || (_twoStep is not null && await _twoStep.DeviceSessionPassedAsync(userId, SessionId(user), now, ct));

    /// <summary>
    /// After an <c>/api</c> request passed: when only its trusted device let it through (no code in this session),
    /// remember the session for the hubs. Nothing to do when the session itself passed: the hubs see that in its token.
    /// </summary>
    public async Task RememberDevicePassAsync(ClaimsPrincipal user, string userId, string? deviceToken, DateTime now, CancellationToken ct = default)
    {
        if (_twoStep is null || string.IsNullOrEmpty(deviceToken) || SessionId(user) is not { } sessionId) return;
        if (await SecondStepAtAsync(user, userId, now, ct) is not null) return;
        if (await _twoStep.IsTrustedAsync(userId, deviceToken, now, ct))
            await _twoStep.RememberDeviceSessionAsync(userId, sessionId, deviceToken, ct);
    }

    /// <summary>A second step in the last 10 minutes: what turning two-step on, or trusting a device, needs.</summary>
    public async Task<bool> FreshSecondStepAsync(ClaimsPrincipal user, string userId, DateTime now, CancellationToken ct = default) =>
        await SecondStepAtAsync(user, userId, now, ct) is { } at && now - at <= FreshFactor;

    public static string CacheKey(string userId) => $"two-step:{userId}";

    /// <summary>Stytch's session claim, parsed; null when the token has none (development identities, apps).</summary>
    public static JsonElement? Session(ClaimsPrincipal user)
    {
        var raw = user.FindFirst("https://stytch.com/session")?.Value;
        if (string.IsNullOrEmpty(raw)) return null;
        try { return JsonDocument.Parse(raw).RootElement.Clone(); } catch (JsonException) { return null; }
    }

    /// <summary>When this session last used a second factor (an authenticator or a recovery code), if ever.</summary>
    public static DateTime? SecondFactorAt(ClaimsPrincipal user)
    {
        if (Session(user) is not { } s || !s.TryGetProperty("authentication_factors", out var factors)) return null;
        DateTime? latest = null;
        foreach (var f in factors.EnumerateArray())
        {
            var type = f.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type is null || !SecondFactors.Contains(type, StringComparer.OrdinalIgnoreCase)) continue;
            if (f.TryGetProperty("last_authenticated_at", out var at) && at.TryGetDateTime(out var when))
                latest = latest is null || when > latest ? when.ToUniversalTime() : latest;
        }
        return latest;
    }

    public static string? SessionId(ClaimsPrincipal user) =>
        Session(user) is { } s && s.TryGetProperty("id", out var id) ? id.GetString() : null;

    public async Task<bool> IsEnabledAsync(string userId, CancellationToken ct = default)
    {
        if (_cache.TryGetValue(CacheKey(userId), out bool on)) return on;
        on = await _db.Users.AsNoTracking().AnyAsync(u => u.Id == userId && u.TwoStepEnabled, ct);
        _cache.Set(CacheKey(userId), on, TimeSpan.FromSeconds(30));
        return on;
    }

    public bool SessionsAvailable => !string.IsNullOrEmpty(_config["Stytch:Secret"]) && !string.IsNullOrEmpty(_config["Stytch:ProjectId"]) && _http is not null;

    public async Task<SecurityStatusDto> StatusAsync(string userId, CancellationToken ct = default) =>
        new(await IsEnabledAsync(userId, ct), SessionsAvailable);

    /// <summary>
    /// Turn it on: only from a session that has just passed a second step (the authenticator's enrolment,
    /// or, since 25 Oct, an email code). Off: from a session that passed one; it also forgets every
    /// trusted device.
    /// </summary>
    public async Task<bool> SetAsync(string userId, ClaimsPrincipal user, bool enabled, DateTime now, CancellationToken ct = default)
    {
        var at = await SecondStepAtAsync(user, userId, now, ct);
        if (at is null || (enabled && now - at > FreshFactor)) return false;
        var row = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (row is null) return false;
        row.TwoStepEnabled = enabled;
        row.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _cache.Remove(CacheKey(userId));
        if (!enabled && _twoStep is not null) await _twoStep.ForgetAsync(userId, null, null, now, ct);
        _logger.LogInformation("[Security] {UserId} turned two-step sign-in {State}", userId, enabled ? "on" : "off");
        return true;
    }

    // ── Connected apps approved from Lilia's page (10 Dec 2026) ─────────────

    public static string AppApprovalKey(string userId, string clientId) => $"app-approval:{userId}:{clientId}";

    /// <summary>
    /// Records that the author approved this app from Lilia's page, just before the page hands the consent
    /// to the sign-in service. The request has been through the two-step check, so for an account with
    /// two-step on this session has passed it: <c>TwoStepPassed</c> is true only then. An approval made
    /// while two-step was off doesn't count once it's turned on: the app has to be approved again.
    /// </summary>
    public async Task ApproveAppAsync(string userId, ClaimsPrincipal user, string clientId, string? deviceToken, DateTime now, CancellationToken ct = default)
    {
        var passed = await IsEnabledAsync(userId, ct)
            && (Session(user) is null || await PassedAsync(user, userId, deviceToken, now, ct));
        var row = await _db.ConnectedAppApprovals.FirstOrDefaultAsync(a => a.UserId == userId && a.ClientId == clientId, ct);
        if (row is null) _db.ConnectedAppApprovals.Add(row = new Lilia.Core.Entities.ConnectedAppApproval { UserId = userId, ClientId = clientId });
        row.TwoStepPassed = passed;
        row.ApprovedAt = now;
        await _db.SaveChangesAsync(ct);
        _cache.Remove(AppApprovalKey(userId, clientId));
        _logger.LogInformation("[Security] {UserId} approved app {ClientId} (two-step passed: {Passed})", userId, clientId, passed);
    }

    /// <summary>Whether this app was approved from a session that had passed two-step (what a two-step account's app tokens need).</summary>
    public async Task<bool> AppApprovedWithTwoStepAsync(string userId, string clientId, CancellationToken ct = default)
    {
        var key = AppApprovalKey(userId, clientId);
        if (_cache.TryGetValue(key, out bool ok)) return ok;
        ok = await _db.ConnectedAppApprovals.AsNoTracking().AnyAsync(a => a.UserId == userId && a.ClientId == clientId && a.TwoStepPassed, ct);
        _cache.Set(key, ok, TimeSpan.FromSeconds(30));
        return ok;
    }

    // ── Sessions, through Stytch's server API ───────────────────────────────

    private HttpClient Client()
    {
        var c = _http!.CreateClient();
        c.BaseAddress = new Uri((_config["Stytch:ApiBase"] ?? "https://api.stytch.com").TrimEnd('/') + "/");
        c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic",
            Convert.ToBase64String(Encoding.UTF8.GetBytes($"{_config["Stytch:ProjectId"]}:{_config["Stytch:Secret"]}")));
        return c;
    }

    public async Task<IReadOnlyList<SignInSessionDto>?> SessionsAsync(string userId, string? currentSessionId, CancellationToken ct = default)
    {
        if (!SessionsAvailable) return null;
        using var res = await Client().GetAsync($"v1/sessions?user_id={Uri.EscapeDataString(userId)}", ct);
        if (!res.IsSuccessStatusCode) { _logger.LogWarning("[Security] Stytch sessions for {UserId}: {Status}", userId, res.StatusCode); return null; }
        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync(ct));
        var list = new List<SignInSessionDto>();
        if (doc.RootElement.TryGetProperty("sessions", out var sessions))
            foreach (var s in sessions.EnumerateArray())
            {
                var id = s.GetProperty("session_id").GetString()!;
                string? ua = null, ip = null;
                if (s.TryGetProperty("attributes", out var a))
                {
                    ua = a.TryGetProperty("user_agent", out var u) ? u.GetString() : null;
                    ip = a.TryGetProperty("ip_address", out var i) ? i.GetString() : null;
                }
                list.Add(new SignInSessionDto(id, Date(s, "started_at"), Date(s, "last_accessed_at"), ua, ip, id == currentSessionId));
            }
        return list.OrderByDescending(s => s.Current).ThenByDescending(s => s.LastActiveAt).ToList();
    }

    /// <summary>Sign out one session, or every one but this. Only the author's own sessions.</summary>
    public async Task<int> RevokeAsync(string userId, string? currentSessionId, string? only, CancellationToken ct = default)
    {
        var mine = await SessionsAsync(userId, currentSessionId, ct);
        if (mine is null) return 0;
        var targets = mine.Where(s => only is null ? !s.Current : s.Id == only).ToList();
        var client = Client();
        var n = 0;
        foreach (var s in targets)
        {
            using var res = await client.PostAsJsonAsync("v1/sessions/revoke", new { session_id = s.Id }, ct);
            if (res.IsSuccessStatusCode) n++;
            else _logger.LogWarning("[Security] revoke {SessionId}: {Status}", s.Id, res.StatusCode);
        }
        return n;
    }

    private static DateTime? Date(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.TryGetDateTime(out var d) ? d.ToUniversalTime() : null;
}

/// <summary>
/// Two-step sign-in, enforced: once an author turns it on, a session that hasn't passed the second step
/// gets 403 TWO_STEP_REQUIRED (the editor then asks for a code). It passes with an authenticator or
/// recovery code, an email code (25 Oct), or a trusted device's cookie (25 Oct). The two email-code
/// routes stay open so the code can be asked for. Tokens without Stytch's session (development
/// identities on a test stack) are let through.
/// Apps connected over the connector (10 Dec 2026): the consent goes from the browser straight to the
/// sign-in service, so it proves nothing about two-step. For an account with two-step on, an app's token
/// is accepted only if Lilia's approval page recorded the app from a session that had passed two-step;
/// otherwise 401, so the app asks the author to connect again (and the page asks for the code).
/// </summary>
public class TwoStepMiddleware
{
    /// <summary>Reachable before the second step: asking for and entering an email code.</summary>
    /// <summary>The 401 code for an app token of a two-step account without an approval made after two-step.</summary>
    public const string AppNeedsTwoStepApproval = "APP_NEEDS_TWO_STEP_APPROVAL";

    public static readonly string[] OpenBeforeSecondStep = ["/api/me/two-step/email/send", "/api/me/two-step/email/verify"];

    /// <summary>A SignalR hub's path (<c>/hubs/…</c>: its negotiation and its connection).</summary>
    public static bool IsHubPath(string path) => path.StartsWith("/hubs/", StringComparison.OrdinalIgnoreCase);

    private readonly RequestDelegate _next;
    public TwoStepMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context, AccountSecurityService security)
    {
        var user = context.User;
        var userId = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var path = context.Request.Path.Value ?? "";
        if (!string.IsNullOrEmpty(userId)
            && path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase)
            && Lilia.Api.Mcp.McpOAuth.IsConnectedAppToken(user))
        {
            var clientId = user.FindFirst("client_id")?.Value ?? "";
            if (await security.IsEnabledAsync(userId, context.RequestAborted)
                && !await security.AppApprovedWithTwoStepAsync(userId, clientId, context.RequestAborted))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new
                {
                    code = AppNeedsTwoStepApproval,
                    message = "This Lilia account uses two-step sign-in. Connect this app to Lilia again and enter your code to approve it.",
                });
                return;
            }
            await _next(context);
            return;
        }
        // The hubs too (13 Dec 2026, the Typst beta audit B4): a session past only the password could join a document
        // and edit it over /hubs/typst or /hubs/document. Refused at the negotiation and at the connection itself.
        var api = path.StartsWith("/api/", StringComparison.OrdinalIgnoreCase);
        var hub = IsHubPath(path);
        if (!string.IsNullOrEmpty(userId)
            && (api || hub)
            && !(api && OpenBeforeSecondStep.Any(p => path.Equals(p, StringComparison.OrdinalIgnoreCase)))
            && AccountSecurityService.Session(user) is not null
            && await security.IsEnabledAsync(userId, context.RequestAborted))
        {
            var device = context.Request.Cookies[TwoStepService.DeviceCookie];
            var now = DateTime.UtcNow;
            var passed = hub
                ? await security.PassedForHubAsync(user, userId, device, now, context.RequestAborted)
                : await security.PassedAsync(user, userId, device, now, context.RequestAborted);
            if (!passed)
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new { code = "TWO_STEP_REQUIRED", message = "Enter a code from your authenticator app or your email to continue." });
                return;
            }
            if (api) await security.RememberDevicePassAsync(user, userId, device, now, context.RequestAborted);
        }
        await _next(context);
    }
}
