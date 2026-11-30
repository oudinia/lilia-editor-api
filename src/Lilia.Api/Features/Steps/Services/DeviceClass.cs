namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// A user agent reduced to a class (30 Nov 2026): phone, tablet or desktop and the browser's family, or the assistant
/// a connector call came from. Never the agent string itself, which can single a person out.
/// </summary>
public static class DeviceClass
{
    public static string Of(string? userAgent)
    {
        var ua = (userAgent ?? "").ToLowerInvariant();
        if (ua.Length == 0) return "unknown";
        var device = ua.Contains("ipad") || ua.Contains("tablet") ? "tablet"
            : ua.Contains("mobi") || ua.Contains("iphone") || ua.Contains("android") ? "phone"
            : "desktop";
        var browser = ua.Contains("edg/") ? "Edge"
            : ua.Contains("opr/") || ua.Contains("opera") ? "Opera"
            : ua.Contains("firefox") || ua.Contains("fxios") ? "Firefox"
            : ua.Contains("crios") || ua.Contains("chrome") || ua.Contains("chromium") ? "Chrome"
            : ua.Contains("safari") ? "Safari"
            : "other";
        return $"{device} · {browser}";
    }

    /// <summary>The assistant behind a connector call, from its agent: Claude, ChatGPT, Mistral, Cursor, else "app".</summary>
    public static string AppOf(string? userAgent)
    {
        var ua = (userAgent ?? "").ToLowerInvariant();
        return ua.Contains("openai") || ua.Contains("chatgpt") ? "ChatGPT"
            : ua.Contains("claude") || ua.Contains("anthropic") ? "Claude"
            : ua.Contains("mistral") || ua.Contains("lechat") ? "Mistral"
            : ua.Contains("cursor") ? "Cursor"
            : "app";
    }
}
