using System.Buffers.Text;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lilia.Api.Features.Desktop.Contracts;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Features.Desktop;

public enum MintRefusal { None, BadRequest, NotABrowserSession, ReauthRequired }

public enum GrantError { None, InvalidRequest, InvalidGrant, UpdateRequired }

public record DesktopTokenPair(string AccessToken, int ExpiresIn, string RefreshToken);

/// <summary>What a request's access token stands for (cached for <see cref="DesktopSignInService.CheckCache"/>).</summary>
public record DesktopSessionInfo(Guid Id, string UserId, string Email, string? Name, bool TwoStepPassed, string AppVersion, DateTime AccessExpiresAt);

/// <summary>
/// Signing in to the desktop app (Dec 2026). The app opens the website in the person's browser; the website, signed
/// in as usual, asks for a one-time code (<see cref="MintCodeAsync"/>) and hands it to the app's listener on
/// 127.0.0.1; the app exchanges it with its PKCE verifier for a session (<see cref="ExchangeCodeAsync"/>) and renews
/// it (<see cref="RefreshAsync"/>). Tokens are random, prefixed (<c>lda_</c> access, <c>ldr_</c> renewal), and stored
/// only as SHA-256 hashes. A request's access token is looked up (<see cref="AuthenticateAsync"/>), so an ended
/// session stops working within <see cref="CheckCache"/>.
/// </summary>
public class DesktopSignInService : IDesktopSessions
{
    public const string AccessPrefix = "lda_";
    public const string RefreshPrefix = "ldr_";

    public static readonly TimeSpan CodeLife = TimeSpan.FromSeconds(60);
    public static readonly TimeSpan AccessLife = TimeSpan.FromMinutes(10);
    /// <summary>Renewal works within this of the last renewal.</summary>
    public static readonly TimeSpan IdleLife = TimeSpan.FromDays(30);
    /// <summary>A new sign-in after this, whatever happens.</summary>
    public static readonly TimeSpan MaxLife = TimeSpan.FromDays(90);
    /// <summary>The same, for an account with two-step on.</summary>
    public static readonly TimeSpan MaxLifeTwoStep = TimeSpan.FromDays(30);
    /// <summary>How long a token's lookup is reused: the most an ended session keeps working.</summary>
    public static readonly TimeSpan CheckCache = TimeSpan.FromSeconds(30);

    private static readonly Regex Verifier = new("^[A-Za-z0-9._~-]{43,128}$", RegexOptions.Compiled);
    private static readonly Regex Challenge = new("^[A-Za-z0-9_-]{43}$", RegexOptions.Compiled);

    private readonly LiliaDbContext _db;
    private readonly IMemoryCache _cache;
    private readonly AccountSecurityService _security;
    private readonly IConfiguration _config;
    private readonly ILogger<DesktopSignInService> _logger;

    public DesktopSignInService(LiliaDbContext db, IMemoryCache cache, AccountSecurityService security, IConfiguration config,
        ILogger<DesktopSignInService> logger)
    {
        _db = db; _cache = cache; _security = security; _config = config; _logger = logger;
    }

    // ── Token helpers ───────────────────────────────────────────────────────

    public static string NewToken(string prefix) => prefix + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    public static string Hash(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>The PKCE S256 challenge of a verifier.</summary>
    public static string ChallengeOf(string verifier) => Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));

    public static bool IsChallenge(string? s) => s is not null && Challenge.IsMatch(s);

    public static bool IsVerifier(string? s) => s is not null && Verifier.IsMatch(s);

    public static string CacheKey(string accessHash) => $"desktop-access:{accessHash}";

    /// <summary>
    /// Whether this app version may sign in and call the API: at least <c>Desktop:MinimumVersion</c> when set.
    /// A version that doesn't read as one counts as 0.0.0.
    /// </summary>
    public bool VersionAllowed(string? appVersion)
    {
        if (_config["Desktop:MinimumVersion"] is not { Length: > 0 } min || !Version.TryParse(min, out var minimum)) return true;
        return ParseVersion(appVersion) >= minimum;
    }

    private static Version ParseVersion(string? v)
    {
        var core = (v ?? "").Split('-', '+')[0];
        return Version.TryParse(core, out var parsed) ? parsed : new Version(0, 0, 0);
    }

    private static string Clean(string? s, int max, string fallback)
    {
        var t = new string((s ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
        return t.Length == 0 ? fallback : t.Length > max ? t[..max] : t;
    }

    private static string CleanPlatform(string? p) => p?.Trim().ToLowerInvariant() is "mac" or "darwin" ? "mac" : "windows";

    // ── The website asks for a code ─────────────────────────────────────────

    /// <summary>
    /// A one-time code for the app, asked for by the website. Only from a browser session (not an app's or a
    /// desktop token), and only after a recent check: a second step in the last 10 minutes for an account with
    /// two-step on, otherwise a sign-in in the last 10 minutes. A development identity (a test stack) counts as
    /// a recent sign-in, as it does for deleting an account.
    /// </summary>
    public async Task<(MintRefusal Refusal, string? Code)> MintCodeAsync(string userId, ClaimsPrincipal user, string? codeChallenge,
        int redirectPort, bool developmentIdentity, DateTime now, CancellationToken ct = default)
    {
        if (!IsChallenge(codeChallenge) || redirectPort is < 1024 or > 65535) return (MintRefusal.BadRequest, null);
        var browserSession = AccountSecurityService.Session(user) is not null;
        if (Lilia.Api.Mcp.McpOAuth.IsConnectedAppToken(user) || DesktopClaims.IsDesktop(user)
            || (!browserSession && !developmentIdentity))
            return (MintRefusal.NotABrowserSession, null);

        var twoStep = await _security.IsEnabledAsync(userId, ct);
        var recent = twoStep
            ? await _security.FreshSecondStepAsync(user, userId, now, ct)
            : AccountDeletionService.RecentlySignedIn(user, now, developmentIdentity);
        if (!recent) return (MintRefusal.ReauthRequired, null);

        // Codes more than an hour past their minute go as new ones come, whoever they were for.
        await _db.DesktopCodes.Where(c => c.ExpiresAt < now.AddHours(-1)).ExecuteDeleteAsync(ct);

        var code = NewToken("");
        _db.DesktopCodes.Add(new DesktopCode
        {
            CodeHash = Hash(code),
            UserId = userId,
            BrowserSessionId = AccountSecurityService.SessionId(user),
            CodeChallenge = codeChallenge!,
            RedirectPort = redirectPort,
            TwoStepPassed = twoStep,
            CreatedAt = now,
            ExpiresAt = now + CodeLife,
        });
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("[Desktop] code issued for {UserId}", userId);
        return (MintRefusal.None, code);
    }

    // ── The app exchanges it, then renews ───────────────────────────────────

    /// <summary>
    /// The app's first tokens. The code is spent by the first attempt, whatever its outcome, so a code seen twice
    /// never works twice.
    /// </summary>
    public async Task<(GrantError Error, DesktopTokenPair? Tokens)> ExchangeCodeAsync(string? code, string? codeVerifier, int redirectPort,
        string? deviceName, string? platform, string? appVersion, DateTime now, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(code) || !IsVerifier(codeVerifier)) return (GrantError.InvalidRequest, null);
        if (!VersionAllowed(appVersion)) return (GrantError.UpdateRequired, null);

        var hash = Hash(code);
        var spent = await _db.DesktopCodes.Where(c => c.CodeHash == hash && c.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now), ct);
        if (spent == 0) return (GrantError.InvalidGrant, null);

        var row = await _db.DesktopCodes.AsNoTracking().FirstAsync(c => c.CodeHash == hash, ct);
        var challengeMatches = CryptographicOperations.FixedTimeEquals(
            Encoding.ASCII.GetBytes(ChallengeOf(codeVerifier!)), Encoding.ASCII.GetBytes(row.CodeChallenge));
        if (now >= row.ExpiresAt || row.RedirectPort != redirectPort || !challengeMatches) return (GrantError.InvalidGrant, null);
        // Two-step turned on since the code was issued without it.
        if (!row.TwoStepPassed && await _security.IsEnabledAsync(row.UserId, ct)) return (GrantError.InvalidGrant, null);

        var session = new DesktopSession
        {
            Id = Guid.NewGuid(),
            UserId = row.UserId,
            DeviceName = Clean(deviceName, 100, "Computer"),
            Platform = CleanPlatform(platform),
            AppVersion = Clean(appVersion, 40, "0.0.0"),
            TwoStepPassed = row.TwoStepPassed,
            CreatedAt = now,
            ExpiresAt = now + (row.TwoStepPassed ? MaxLifeTwoStep : MaxLife),
        };
        var tokens = Issue(session, now);
        _db.DesktopSessions.Add(session);
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("[Desktop] session {SessionId} started for {UserId} ({Platform} {Version})",
            session.Id, session.UserId, session.Platform, session.AppVersion);
        return (GrantError.None, tokens);
    }

    /// <summary>
    /// New tokens for a renewal token. Both change; the replaced renewal token is remembered, and if it comes back
    /// the session ends (someone else has a copy). Two renewals racing with the same token: one wins, the other
    /// gets invalid_grant.
    /// </summary>
    public async Task<(GrantError Error, DesktopTokenPair? Tokens)> RefreshAsync(string? refreshToken, string? appVersion, DateTime now,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(refreshToken) || !refreshToken.StartsWith(RefreshPrefix, StringComparison.Ordinal))
            return (GrantError.InvalidGrant, null);
        var hash = Hash(refreshToken);
        var s = await _db.DesktopSessions.AsNoTracking().FirstOrDefaultAsync(x => x.RefreshHash == hash, ct);
        if (s is null)
        {
            var copied = await _db.DesktopSessions.AsNoTracking()
                .FirstOrDefaultAsync(x => x.PreviousRefreshHash == hash && x.EndedAt == null, ct);
            if (copied is not null)
            {
                await EndAsync(copied.UserId, copied.Id, "reused", now, ct);
                _logger.LogWarning("[Desktop] a replaced renewal token came back: session {SessionId} of {UserId} ended", copied.Id, copied.UserId);
            }
            return (GrantError.InvalidGrant, null);
        }
        if (s.EndedAt is not null || now >= s.IdleExpiresAt || now >= s.ExpiresAt) return (GrantError.InvalidGrant, null);
        var version = string.IsNullOrWhiteSpace(appVersion) ? s.AppVersion : Clean(appVersion, 40, s.AppVersion);
        if (!VersionAllowed(version)) return (GrantError.UpdateRequired, null);
        if (!s.TwoStepPassed && await _security.IsEnabledAsync(s.UserId, ct))
        {
            await EndAsync(s.UserId, s.Id, "two-step-on", now, ct);
            return (GrantError.InvalidGrant, null);
        }

        var oldAccess = s.AccessHash;
        var tokens = Issue(s, now);
        var updated = await _db.DesktopSessions
            .Where(x => x.Id == s.Id && x.RefreshHash == hash && x.EndedAt == null)
            .ExecuteUpdateAsync(set => set
                .SetProperty(x => x.AccessHash, s.AccessHash)
                .SetProperty(x => x.AccessExpiresAt, s.AccessExpiresAt)
                .SetProperty(x => x.RefreshHash, s.RefreshHash)
                .SetProperty(x => x.PreviousRefreshHash, hash)
                .SetProperty(x => x.IdleExpiresAt, s.IdleExpiresAt)
                .SetProperty(x => x.LastUsedAt, now)
                .SetProperty(x => x.AppVersion, version), ct);
        if (updated == 0) return (GrantError.InvalidGrant, null);
        _cache.Remove(CacheKey(oldAccess));
        return (GrantError.None, tokens);
    }

    /// <summary>New tokens on <paramref name="s"/>: hashes, and the access and idle deadlines, never past its end.</summary>
    private static DesktopTokenPair Issue(DesktopSession s, DateTime now)
    {
        var access = NewToken(AccessPrefix);
        var refresh = NewToken(RefreshPrefix);
        s.AccessHash = Hash(access);
        s.RefreshHash = Hash(refresh);
        s.AccessExpiresAt = Min(now + AccessLife, s.ExpiresAt);
        s.IdleExpiresAt = Min(now + IdleLife, s.ExpiresAt);
        s.LastUsedAt = now;
        return new DesktopTokenPair(access, (int)Math.Ceiling((s.AccessExpiresAt - now).TotalSeconds), refresh);
    }

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    // ── Each request ────────────────────────────────────────────────────────

    /// <summary>
    /// The live session an access token belongs to, or null (unknown, ended or expired). Only tokens found are
    /// cached: this runs before the rate limiter, so made-up tokens must not fill memory. A miss costs one read on
    /// a unique index.
    /// </summary>
    public async Task<DesktopSessionInfo?> AuthenticateAsync(string accessToken, DateTime now, CancellationToken ct = default)
    {
        var hash = Hash(accessToken);
        if (!_cache.TryGetValue(CacheKey(hash), out DesktopSessionInfo? info))
        {
            info = await (from s in _db.DesktopSessions.AsNoTracking()
                          join u in _db.Users.AsNoTracking() on s.UserId equals u.Id
                          where s.AccessHash == hash && s.EndedAt == null
                          select new DesktopSessionInfo(s.Id, s.UserId, u.Email, u.Name, s.TwoStepPassed, s.AppVersion, s.AccessExpiresAt))
                .FirstOrDefaultAsync(ct);
            if (info is not null) _cache.Set(CacheKey(hash), info, CheckCache);
        }
        return info is not null && now < info.AccessExpiresAt ? info : null;
    }

    // ── Listing and ending ──────────────────────────────────────────────────

    public async Task<IReadOnlyList<DesktopSessionDto>> ListAsync(string userId, DateTime now, CancellationToken ct = default) =>
        await _db.DesktopSessions.AsNoTracking()
            .Where(s => s.UserId == userId && s.EndedAt == null && s.ExpiresAt > now && s.IdleExpiresAt > now)
            .OrderByDescending(s => s.LastUsedAt)
            .Select(s => new DesktopSessionDto(s.Id, s.DeviceName, s.Platform, s.AppVersion, s.CreatedAt, s.LastUsedAt))
            .ToListAsync(ct);

    /// <summary>Ends one session of the account (<paramref name="only"/>), or all of them. Returns how many ended.</summary>
    public async Task<int> EndAsync(string userId, Guid? only, string reason, DateTime now, CancellationToken ct = default)
    {
        var live = _db.DesktopSessions.Where(s => s.UserId == userId && s.EndedAt == null && (only == null || s.Id == only));
        var accessHashes = await live.Select(s => s.AccessHash).ToListAsync(ct);
        if (accessHashes.Count == 0) return 0;
        var n = await live.ExecuteUpdateAsync(set => set
            .SetProperty(s => s.EndedAt, now)
            .SetProperty(s => s.EndReason, reason), ct);
        foreach (var h in accessHashes) _cache.Remove(CacheKey(h));
        _logger.LogInformation("[Desktop] {Count} session(s) of {UserId} ended: {Reason}", n, userId, reason);
        return n;
    }
}
