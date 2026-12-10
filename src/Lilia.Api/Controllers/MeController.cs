using Lilia.Api.Services;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.Mvc;

namespace Lilia.Api.Controllers;

[ApiController]
[Route("api/me")]
[Authorize]
public class MeController : ControllerBase
{
    private readonly IEntitlementService _entitlement;

    public MeController(IEntitlementService entitlement)
    {
        _entitlement = entitlement;
    }

    private string? GetUserId() => User.FindFirst("sub")?.Value
        ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    /// <summary>
    /// Return the authenticated user's active plan + caps + features.
    /// Frontend calls this once on app boot to drive the useActivePlan
    /// hook (pricing page reads, sidebar filtering, quota pre-flight
    /// UI). Response is safe to cache for ~60s per session.
    /// </summary>
    [HttpGet("plan")]
    public async Task<IActionResult> GetActivePlan(CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var plan = await _entitlement.GetActivePlanAsync(userId, ct);
        if (plan is null) return Ok(new { slug = (string?)null, caps = new { }, features = Array.Empty<string>() });

        return Ok(plan);
    }

    /// <summary>AI credit balance (always current).</summary>
    [HttpGet("credits")]
    public async Task<IActionResult> GetAiCreditBalance(CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        var balance = await _entitlement.GetAiCreditBalanceAsync(userId, ct);
        return Ok(new { balance });
    }

    public record ProfileDto(string Id, string Email, string? Name, string? Image);
    public record UpdateProfileRequest(string? Name);

    /// <summary>
    /// The profile as collaborators see it: the name on comments, shares and presence (Settings →
    /// Profile, launch redesign 3a). The email comes from sign-in and changes there, not here.
    /// </summary>
    [HttpGet("profile")]
    public async Task<ActionResult<ProfileDto>> GetProfile([FromServices] LiliaDbContext db, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        return user is null ? NotFound() : new ProfileDto(user.Id, user.Email, user.Name, user.Image);
    }

    /// <summary>Change the name others see. 1–120 characters, trimmed.</summary>
    [HttpPut("profile")]
    public async Task<ActionResult<ProfileDto>> UpdateProfile([FromBody] UpdateProfileRequest req, [FromServices] LiliaDbContext db, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var name = req.Name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 120)
            return BadRequest(new { code = "VALIDATION_FAILED", message = "A name is 1 to 120 characters." });
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return NotFound();
        user.Name = name;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync(ct);
        return new ProfileDto(user.Id, user.Email, user.Name, user.Image);
    }

    public record LegalAcceptanceDto(int? Version, DateTime? AcceptedAt);
    public record AcceptLegalRequest(int Version);

    /// <summary>Which version of the Terms the author last accepted (null: none recorded yet).</summary>
    [HttpGet("legal")]
    public async Task<ActionResult<LegalAcceptanceDto>> GetLegal([FromServices] LiliaDbContext db, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct);
        return user is null ? NotFound() : new LegalAcceptanceDto(user.LegalAcceptedVersion, user.LegalAcceptedAt);
    }

    /// <summary>
    /// Record that the author accepted this version of the Terms: at sign-up (the terms line) or with
    /// OK on the notice that they changed (launch redesign 2c). A version is never lowered, so an old
    /// tab can't undo a newer acceptance; the date is the first acceptance of that version.
    /// </summary>
    [HttpPost("legal")]
    public async Task<ActionResult<LegalAcceptanceDto>> AcceptLegal([FromBody] AcceptLegalRequest req, [FromServices] LiliaDbContext db, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (req.Version is < 1 or > 999)
            return BadRequest(new { code = "VALIDATION_FAILED", message = "A Terms version is 1 to 999." });
        var user = await db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is null) return NotFound();
        if (user.LegalAcceptedVersion is not { } accepted || req.Version > accepted)
        {
            user.LegalAcceptedVersion = req.Version;
            user.LegalAcceptedAt = DateTime.UtcNow;
            user.UpdatedAt = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
        }
        return new LegalAcceptanceDto(user.LegalAcceptedVersion, user.LegalAcceptedAt);
    }

    /// <summary>Start "export everything" (Settings → Your data); returns the running one if there is one.</summary>
    [HttpPost("export")]
    public async Task<ActionResult<AccountExportDto>> StartExport([FromServices] AccountExportService exports, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        return Accepted(await exports.StartAsync(userId, ct));
    }

    /// <summary>The latest export: pending, processing, completed (until it expires) or failed. 204 when none.</summary>
    [HttpGet("export")]
    public async Task<ActionResult<AccountExportDto>> LatestExport([FromServices] AccountExportService exports, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var latest = await exports.LatestAsync(userId, ct);
        return latest is null ? NoContent() : Ok(latest);
    }

    /// <summary>The archive, to its owner, within 7 days of being made.</summary>
    [HttpGet("export/{id:guid}/download")]
    public async Task<IActionResult> DownloadExport(Guid id, [FromServices] AccountExportService exports, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var file = await exports.OpenAsync(userId, id, ct);
        return file is null ? NotFound() : File(file.Value.Stream, "application/zip", file.Value.FileName);
    }

    public record DeleteAccountRequest(string? ConfirmEmail);

    /// <summary>What deleting would take with it (documents, shared ones, people), and whether it's asked.</summary>
    [HttpGet("account")]
    public async Task<ActionResult<AccountStatusDto>> AccountStatus([FromServices] AccountDeletionService accounts, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var status = await accounts.StatusAsync(userId, ct);
        return status is null ? NotFound() : Ok(status);
    }

    /// <summary>
    /// Delete the account: type its email, from a recent sign-in. Closed at once, erased in 30 days
    /// unless restored (launch redesign 3g).
    /// </summary>
    [HttpPost("delete")]
    public async Task<IActionResult> DeleteAccount([FromBody] DeleteAccountRequest req, [FromServices] AccountDeletionService accounts,
        [FromServices] IConfiguration config, [FromServices] IWebHostEnvironment env, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var recent = AccountDeletionService.RecentlySignedIn(User, DateTime.UtcNow,
            Lilia.Api.Middleware.DevelopmentAuthMiddleware.IsEnabled(config, env.IsDevelopment()));
        var (refusal, erasedOn) = await accounts.RequestAsync(userId, req.ConfirmEmail, recent, ct);
        return refusal switch
        {
            DeletionRefusal.None or DeletionRefusal.AlreadyRequested => Ok(new { erasedOn }),
            DeletionRefusal.EmailMismatch => BadRequest(new { code = "EMAIL_MISMATCH", message = "Type the email of this account to delete it." }),
            _ => StatusCode(StatusCodes.Status403Forbidden, new { code = "REAUTH_REQUIRED", message = "Sign in again to delete your account." }),
        };
    }

    /// <summary>Undo a deletion within its 30 days.</summary>
    [HttpPost("restore")]
    public async Task<IActionResult> RestoreAccount([FromServices] AccountDeletionService accounts, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        return await accounts.RestoreAsync(userId, ct) ? NoContent() : NotFound();
    }

    /// <summary>Two-step sign-in on or off, and whether sessions can be listed (Settings → Security).</summary>
    [HttpGet("security")]
    public async Task<ActionResult<SecurityStatusDto>> Security([FromServices] AccountSecurityService security, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        return Ok(await security.StatusAsync(userId, ct));
    }

    public record TwoStepRequest(bool Enabled);

    /// <summary>
    /// Turn two-step sign-in on (from a session that has just used the authenticator: enrolment) or
    /// off (from a session that used it). The authenticator itself is enrolled and removed with Stytch.
    /// </summary>
    [HttpPut("two-step")]
    public async Task<IActionResult> SetTwoStep([FromBody] TwoStepRequest req, [FromServices] AccountSecurityService security, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        return await security.SetAsync(userId, User, req.Enabled, DateTime.UtcNow, ct)
            ? NoContent()
            : StatusCode(StatusCodes.Status403Forbidden, new { code = "TWO_STEP_CODE_REQUIRED", message = "Enter a code from your authenticator app or your email first." });
    }

    public record AppApprovalRequest(string? ClientId);

    /// <summary>
    /// Lilia's approval page records the app here just before it hands the consent to the sign-in service
    /// (10 Dec 2026). Like every route, it sits behind the two-step check: an account with two-step on gets
    /// 403 TWO_STEP_REQUIRED until this session passes it, and the page shows the code screen. An app's own
    /// token can't call it (only /api/mcp accepts those).
    /// </summary>
    [HttpPost("connected-apps/approve")]
    public async Task<IActionResult> ApproveConnectedApp([FromBody] AppApprovalRequest req, [FromServices] AccountSecurityService security, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var clientId = req.ClientId?.Trim();
        if (string.IsNullOrEmpty(clientId) || clientId.Length > 255)
            return BadRequest(new { code = "VALIDATION_FAILED", message = "An app's client id is 1 to 255 characters." });
        await security.ApproveAppAsync(userId, User, clientId, Request.Cookies[TwoStepService.DeviceCookie], DateTime.UtcNow, ct);
        return NoContent();
    }

    // ── Two-step by email, trusted devices (25 Oct 2026) ────────────────────

    public record EmailCodeRequest(string? Code, bool TrustDevice = false);

    /// <summary>
    /// Sends a two-step code to the account's own address (open before the second step, so the code
    /// screen can ask for one). Answers { sentTo: "o•••@gmail.com" }; 404 when the account has no
    /// real address.
    /// </summary>
    [HttpPost("two-step/email/send")]
    public async Task<IActionResult> SendTwoStepEmail([FromServices] TwoStepService twoStep, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var sentTo = await twoStep.SendCodeAsync(userId, Request.Headers["X-Lilia-Locale"].FirstOrDefault(), DateTime.UtcNow, ct);
        return sentTo is null ? NotFound(new { code = "NO_EMAIL" }) : Ok(new { sentTo });
    }

    /// <summary>
    /// Checks an email code (open before the second step). On success this session has passed the
    /// second step; with trustDevice, this browser is trusted for 30 days (an HttpOnly cookie).
    /// </summary>
    [HttpPost("two-step/email/verify")]
    public async Task<IActionResult> VerifyTwoStepEmail([FromBody] EmailCodeRequest req, [FromServices] TwoStepService twoStep, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var now = DateTime.UtcNow;
        var result = await twoStep.VerifyCodeAsync(userId, AccountSecurityService.SessionId(User), req.Code ?? "", now, ct);
        if (result != CodeCheck.Ok)
            return BadRequest(new { code = result switch { CodeCheck.Wrong => "WRONG", CodeCheck.TooMany => "TOO_MANY", CodeCheck.NoSession => "NO_SESSION", _ => "EXPIRED" } });
        if (req.TrustDevice) SetDeviceCookie(await twoStep.TrustAsync(userId, Request.Headers.UserAgent.ToString(), now, ct));
        return NoContent();
    }

    /// <summary>Trusts this browser for 30 days, from a session that has just passed the second step (the authenticator path).</summary>
    [HttpPost("two-step/trust")]
    public async Task<IActionResult> TrustThisDevice([FromServices] AccountSecurityService security, [FromServices] TwoStepService twoStep, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var now = DateTime.UtcNow;
        if (!await security.FreshSecondStepAsync(User, userId, now, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { code = "TWO_STEP_CODE_REQUIRED" });
        SetDeviceCookie(await twoStep.TrustAsync(userId, Request.Headers.UserAgent.ToString(), now, ct));
        return NoContent();
    }

    /// <summary>The account's trusted devices, this one marked (Settings → Security).</summary>
    [HttpGet("trusted-devices")]
    public async Task<IActionResult> TrustedDevices([FromServices] TwoStepService twoStep, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        return Ok(await twoStep.DevicesAsync(userId, Request.Cookies[TwoStepService.DeviceCookie], DateTime.UtcNow, ct));
    }

    /// <summary>Forget one trusted device (by id), or all of them (no id). Forgetting this one also drops its cookie.</summary>
    [HttpDelete("trusted-devices")]
    public async Task<IActionResult> ForgetTrustedDevices([FromQuery] Guid? id, [FromServices] TwoStepService twoStep, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var mine = Request.Cookies[TwoStepService.DeviceCookie];
        var current = (await twoStep.DevicesAsync(userId, mine, DateTime.UtcNow, ct)).FirstOrDefault(d => d.Current)?.Id;
        var n = await twoStep.ForgetAsync(userId, id, null, DateTime.UtcNow, ct);
        if (id is null || id == current) Response.Cookies.Delete(TwoStepService.DeviceCookie, new CookieOptions { Path = "/api" });
        return Ok(new { forgotten = n });
    }

    private void SetDeviceCookie(string token) =>
        Response.Cookies.Append(TwoStepService.DeviceCookie, token, new CookieOptions
        {
            HttpOnly = true, Secure = true, SameSite = SameSiteMode.Lax, Path = "/api",
            MaxAge = TwoStepService.TrustLife, IsEssential = true,
        });

    /// <summary>The author's signed-in sessions, this one first. 204 when sessions aren't available here.</summary>
    [HttpGet("sessions")]
    public async Task<IActionResult> Sessions([FromServices] AccountSecurityService security, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var list = await security.SessionsAsync(userId, AccountSecurityService.SessionId(User), ct);
        return list is null ? NoContent() : Ok(list);
    }

    /// <summary>
    /// Sign out one session (by id), or every other one (no id). Signing out everywhere else also forgets
    /// every other trusted device (25 Oct), so a lost laptop is cut off from here.
    /// </summary>
    [HttpPost("sessions/revoke")]
    public async Task<IActionResult> RevokeSessions([FromQuery] string? id, [FromServices] AccountSecurityService security, [FromServices] TwoStepService twoStep, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (id is null) await twoStep.ForgetAsync(userId, null, Request.Cookies[TwoStepService.DeviceCookie], DateTime.UtcNow, ct);
        if (!security.SessionsAvailable) return NotFound();
        return Ok(new { signedOut = await security.RevokeAsync(userId, AccountSecurityService.SessionId(User), id, ct) });
    }
}
