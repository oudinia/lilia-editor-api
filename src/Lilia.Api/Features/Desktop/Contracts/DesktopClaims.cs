using System.Security.Claims;

namespace Lilia.Api.Features.Desktop.Contracts;

/// <summary>
/// What a request signed in by the desktop app carries (Dec 2026), for code outside the slice: whether a request
/// came from the app, and which of its sessions.
/// </summary>
public static class DesktopClaims
{
    public const string ClientClaim = "lilia_client";
    public const string ClientValue = "desktop";
    public const string SessionClaim = "lilia_desktop_session";
    public const string AuthenticationType = "LiliaDesktop";

    /// <summary>Whether this request was signed in with a desktop token.</summary>
    public static bool IsDesktop(ClaimsPrincipal? user) => user?.FindFirst(ClientClaim)?.Value == ClientValue;

    /// <summary>The desktop session behind this request, if it came from the app.</summary>
    public static Guid? SessionId(ClaimsPrincipal? user) =>
        IsDesktop(user) && Guid.TryParse(user!.FindFirst(SessionClaim)?.Value, out var id) ? id : null;
}
