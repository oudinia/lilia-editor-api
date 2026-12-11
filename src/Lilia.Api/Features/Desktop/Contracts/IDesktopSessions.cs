namespace Lilia.Api.Features.Desktop.Contracts;

/// <summary>A live desktop session, as Settings → Security lists it.</summary>
public record DesktopSessionDto(Guid Id, string DeviceName, string Platform, string AppVersion, DateTime CreatedAt, DateTime LastUsedAt);

/// <summary>The desktop app's sessions, for the account's own routes (listing and ending them, Dec 2026).</summary>
public interface IDesktopSessions
{
    /// <summary>The account's live sessions, most recently used first.</summary>
    Task<IReadOnlyList<DesktopSessionDto>> ListAsync(string userId, DateTime now, CancellationToken ct = default);

    /// <summary>
    /// Ends one session of the account (<paramref name="only"/>), or all of them. Returns how many ended.
    /// <paramref name="reason"/>: signed-out, revoked, password-changed, account-deleted.
    /// </summary>
    Task<int> EndAsync(string userId, Guid? only, string reason, DateTime now, CancellationToken ct = default);
}
