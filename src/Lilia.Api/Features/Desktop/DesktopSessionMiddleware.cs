using System.Security.Claims;
using Lilia.Api.Services;

namespace Lilia.Api.Features.Desktop;

/// <summary>
/// Signs in requests that carry a desktop access token (<c>Authorization: Bearer lda_…</c>, or <c>access_token</c>
/// on /hubs, whose event stream can't send headers), right after the usual authentication. Then, for those
/// requests only:
/// <list type="bullet">
/// <item>an unknown, ended or expired token: 401 <c>DESKTOP_TOKEN_INVALID</c> (the app renews once, then signs out);</item>
/// <item>an app older than <c>Desktop:MinimumVersion</c>: 426 <c>DESKTOP_UPDATE_REQUIRED</c>;</item>
/// <item>a session issued before the account turned two-step on: 401 <c>DESKTOP_NEEDS_SIGN_IN</c>;</item>
/// <item>a route closed to the app (<see cref="DesktopBoundary"/>): 403 <c>desktop_token</c>.</item>
/// </list>
/// Other requests pass untouched.
/// </summary>
public class DesktopSessionMiddleware
{
    public const string ClientClaim = "lilia_client";
    public const string ClientValue = "desktop";
    public const string SessionClaim = "lilia_desktop_session";
    public const string AuthenticationType = "LiliaDesktop";

    private readonly RequestDelegate _next;
    public DesktopSessionMiddleware(RequestDelegate next) => _next = next;

    /// <summary>Whether this request was signed in with a desktop token.</summary>
    public static bool IsDesktop(ClaimsPrincipal? user) => user?.FindFirst(ClientClaim)?.Value == ClientValue;

    public static Guid? SessionId(ClaimsPrincipal? user) =>
        IsDesktop(user) && Guid.TryParse(user!.FindFirst(SessionClaim)?.Value, out var id) ? id : null;

    /// <summary>The desktop access token of a request, if it has one.</summary>
    public static string? AccessToken(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        if (header.StartsWith("Bearer " + DesktopSignInService.AccessPrefix, StringComparison.Ordinal)) return header["Bearer ".Length..].Trim();
        if (request.Path.StartsWithSegments("/hubs")
            && request.Query["access_token"].FirstOrDefault() is { } query
            && query.StartsWith(DesktopSignInService.AccessPrefix, StringComparison.Ordinal))
            return query;
        return null;
    }

    public async Task InvokeAsync(HttpContext context, DesktopSignInService desktop, AccountSecurityService security)
    {
        var token = AccessToken(context.Request);
        if (token is null)
        {
            await _next(context);
            return;
        }

        var ct = context.RequestAborted;
        var session = await desktop.AuthenticateAsync(token, DateTime.UtcNow, ct);
        if (session is null)
        {
            await Refuse(context, StatusCodes.Status401Unauthorized, "DESKTOP_TOKEN_INVALID", "This sign-in has expired or ended.");
            return;
        }
        if (!desktop.VersionAllowed(session.AppVersion))
        {
            await Refuse(context, StatusCodes.Status426UpgradeRequired, "DESKTOP_UPDATE_REQUIRED", "Update Lilia to keep using it.");
            return;
        }
        if (!session.TwoStepPassed && await security.IsEnabledAsync(session.UserId, ct))
        {
            await Refuse(context, StatusCodes.Status401Unauthorized, "DESKTOP_NEEDS_SIGN_IN",
                "This Lilia account now uses two-step sign-in. Sign in to the app again.");
            return;
        }

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, session.UserId),
            new("sub", session.UserId),
            new(ClaimTypes.Email, session.Email),
            new("email", session.Email),
            new(ClientClaim, ClientValue),
            new(SessionClaim, session.Id.ToString()),
        };
        if (!string.IsNullOrEmpty(session.Name))
        {
            claims.Add(new Claim(ClaimTypes.Name, session.Name));
            claims.Add(new Claim("name", session.Name));
        }
        // Setting the user also clears the usual scheme's result, so authorization reads this one.
        context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, AuthenticationType, "name", "roles"));

        if (!DesktopBoundary.Allowed(context.Request.Path))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "desktop_token",
                message = "The desktop app can't do this. Open Lilia in your browser to do it.",
            }, ct);
            return;
        }

        await _next(context);
    }

    private static Task Refuse(HttpContext context, int status, string code, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { code, message }, context.RequestAborted);
    }
}

/// <summary>
/// The routes a desktop token can't reach: the account, its security, billing and administration. The website does
/// these. A test lists every route under <see cref="Watched"/>, so a new one there needs a decision.
/// </summary>
public static class DesktopBoundary
{
    /// <summary>Closed: the path itself and everything under it.</summary>
    public static readonly string[] Closed =
    [
        "/api/me/delete",
        "/api/me/restore",
        "/api/me/two-step",
        "/api/me/trusted-devices",
        "/api/me/sessions/revoke",
        "/api/me/connected-apps",
        "/api/me/password-changed",
        "/api/desktop/codes",
        "/api/billing/checkout",
        "/api/billing/packs/checkout",
        "/api/billing/ask-packs/checkout",
        "/api/billing/ask-packs/purchase",
        "/api/billing/portal",
        "/api/billing/webhook",
        // Sign-in emails belong to the website's sign-in pages.
        "/api/auth/send-magic-link",
        "/api/auth/send-password-reset",
        "/api/auth/resend-verification",
        "/api/admin",
        "/api/mcp",
    ];

    /// <summary>Where a new route needs a decision: closed, or open to the app on purpose.</summary>
    public static readonly string[] Watched = ["/api/me", "/api/billing", "/api/admin", "/api/desktop", "/api/auth"];

    public static bool Allowed(PathString path) => !Closed.Any(c => path.StartsWithSegments(c, StringComparison.OrdinalIgnoreCase));
}
