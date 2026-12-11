namespace Lilia.Core.Entities;

/// <summary>
/// A signed-in copy of the desktop app (desktop_sessions, Dec 2026). The app signs in through the website in the
/// person's browser, then holds two tokens of its own: an access token for its requests and a renewal token that
/// gets a new pair. Only their SHA-256 hashes are stored. Each renewal replaces both; the replaced renewal token's
/// hash is kept, so a copy of it that comes back ends the session.
/// </summary>
public class DesktopSession
{
    public Guid Id { get; set; }
    public string UserId { get; set; } = "";
    /// <summary>The computer's name, as the app reports it (shown in Settings → Security).</summary>
    public string DeviceName { get; set; } = "";
    /// <summary>windows or mac.</summary>
    public string Platform { get; set; } = "";
    public string AppVersion { get; set; } = "";
    public string AccessHash { get; set; } = "";
    public DateTime AccessExpiresAt { get; set; }
    public string RefreshHash { get; set; } = "";
    /// <summary>The renewal token this one replaced: if it is used again, the session ends.</summary>
    public string? PreviousRefreshHash { get; set; }
    /// <summary>Renewal stops working after this (30 days from the last renewal).</summary>
    public DateTime IdleExpiresAt { get; set; }
    /// <summary>A new sign-in is needed after this, whatever happens (90 days; 30 with two-step on).</summary>
    public DateTime ExpiresAt { get; set; }
    /// <summary>Whether the account had two-step on when this session was issued (and so passed it).</summary>
    public bool TwoStepPassed { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime LastUsedAt { get; set; }
    public DateTime? EndedAt { get; set; }
    /// <summary>signed-out, revoked, password-changed, reused, account-deleted.</summary>
    public string? EndReason { get; set; }
}

/// <summary>
/// A one-time code for the desktop app's sign-in (desktop_codes). The website gets it for the app after a recent
/// check, and the app exchanges it, with its PKCE verifier, for a <see cref="DesktopSession"/>. Used once, and
/// only within a minute.
/// </summary>
public class DesktopCode
{
    public string CodeHash { get; set; } = "";
    public string UserId { get; set; } = "";
    /// <summary>The browser session that asked for it (Stytch's session id), when it had one.</summary>
    public string? BrowserSessionId { get; set; }
    /// <summary>The PKCE challenge: base64url SHA-256 of the app's verifier.</summary>
    public string CodeChallenge { get; set; } = "";
    /// <summary>The port of the app's listener on 127.0.0.1, where the website sent the code.</summary>
    public int RedirectPort { get; set; }
    public bool TwoStepPassed { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? UsedAt { get; set; }
}
