using Lilia.Api.Features.Desktop.Contracts;
using Lilia.Api.Middleware;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace Lilia.Api.Features.Desktop;

/// <summary>Signing in to the desktop app (see <see cref="DesktopSignInService"/>).</summary>
[ApiController]
[Route("api/desktop")]
public class DesktopController : ControllerBase
{
    public const string RateLimitPolicy = "desktop-sign-in";

    private readonly DesktopSignInService _desktop;
    public DesktopController(DesktopSignInService desktop) => _desktop = desktop;

    private string? UserId => User.FindFirst("sub")?.Value ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    public record CodeRequest(string? CodeChallenge, int RedirectPort);

    /// <summary>
    /// A one-time code for the app, asked for by the website's connect page. 403 <c>REAUTH_REQUIRED</c> without a
    /// recent sign-in (or, with two-step on, a recent second step): the page then asks for one.
    /// </summary>
    [HttpPost("codes")]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicy)]
    public async Task<IActionResult> Code([FromBody] CodeRequest req, [FromServices] IConfiguration config,
        [FromServices] IWebHostEnvironment env, CancellationToken ct)
    {
        if (UserId is not { Length: > 0 } userId) return Unauthorized();
        var (refusal, code) = await _desktop.MintCodeAsync(userId, User, req.CodeChallenge, req.RedirectPort,
            DevelopmentAuthMiddleware.IsEnabled(config, env.IsDevelopment()), DateTime.UtcNow, ct);
        return refusal switch
        {
            MintRefusal.None => Ok(new { code, expiresIn = (int)DesktopSignInService.CodeLife.TotalSeconds }),
            MintRefusal.BadRequest => BadRequest(new { code = "VALIDATION_FAILED", message = "A code challenge (S256) and a port from 1024 to 65535 are needed." }),
            MintRefusal.NotABrowserSession => StatusCode(StatusCodes.Status403Forbidden, new { code = "BROWSER_SESSION_REQUIRED", message = "Connect the app from Lilia in your browser." }),
            _ => StatusCode(StatusCodes.Status403Forbidden, new { code = "REAUTH_REQUIRED", message = "Sign in again to connect the app." }),
        };
    }

    public record TokenRequest(
        string? GrantType,
        string? Code,
        string? CodeVerifier,
        int RedirectPort,
        string? RefreshToken,
        string? DeviceName,
        string? Platform,
        string? AppVersion);

    /// <summary>
    /// The app's tokens: <c>authorization_code</c> (the code, its PKCE verifier and the port it came to) or
    /// <c>refresh_token</c>. Errors follow OAuth's names: 400 <c>invalid_request</c> or <c>invalid_grant</c>.
    /// </summary>
    [HttpPost("token")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicy)]
    public async Task<IActionResult> Token([FromBody] TokenRequest req, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var (error, tokens) = req.GrantType switch
        {
            "authorization_code" => await _desktop.ExchangeCodeAsync(req.Code, req.CodeVerifier, req.RedirectPort,
                req.DeviceName, req.Platform, req.AppVersion, now, ct),
            "refresh_token" => await _desktop.RefreshAsync(req.RefreshToken, req.AppVersion, now, ct),
            _ => (GrantError.InvalidRequest, null),
        };
        Response.Headers.CacheControl = "no-store";
        return error switch
        {
            GrantError.None => Ok(new
            {
                accessToken = tokens!.AccessToken,
                tokenType = "Bearer",
                expiresIn = tokens.ExpiresIn,
                refreshToken = tokens.RefreshToken,
            }),
            GrantError.UpdateRequired => StatusCode(StatusCodes.Status426UpgradeRequired, new { error = "update_required", code = "DESKTOP_UPDATE_REQUIRED" }),
            GrantError.InvalidRequest => BadRequest(new { error = "invalid_request" }),
            _ => BadRequest(new { error = "invalid_grant" }),
        };
    }

    /// <summary>The app's Sign out: ends its own session. Only with a desktop token.</summary>
    [HttpPost("sign-out")]
    [Authorize]
    public async Task<IActionResult> SignOut(CancellationToken ct)
    {
        if (UserId is not { Length: > 0 } userId || DesktopClaims.SessionId(User) is not { } session)
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "DESKTOP_TOKEN_REQUIRED" });
        await _desktop.EndAsync(userId, session, "signed-out", DateTime.UtcNow, ct);
        return NoContent();
    }
}
