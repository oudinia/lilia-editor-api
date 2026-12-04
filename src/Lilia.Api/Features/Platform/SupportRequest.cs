using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Caching.Distributed;

namespace Lilia.Api.Features.Platform;

/// <summary>
/// The support form (launch-bot #308, 4 Dec 2026, the owner: "a support form or link from within the editor"). It is
/// the Send feedback form grown up: the same <c>POST /api/feedback</c> and admin Feedback row, plus an email to
/// support@liliaeditor.com with Reply-To set to the person, so a reply from the inbox reaches them.
/// </summary>
public static class SupportTopics
{
    /// <summary>The types a Feedback row may have: the old Send feedback ones, then the support form's (4 Dec 2026).</summary>
    public static readonly string[] Valid =
        ["bug", "feature", "ux", "question", "general", "account", "billing", "privacy", "security", "import-export"];

    /// <summary>The form's "Idea" is the old "feature", so admin keeps one category for it.</summary>
    public static string Normalize(string? type)
    {
        var t = (type ?? "").Trim().ToLowerInvariant();
        if (t == "idea") return "feature";
        return Valid.Contains(t) ? t : "general";
    }

    /// <summary>The topic as the email's subject names it.</summary>
    public static string Label(string type) => type switch
    {
        "bug" => "Bug",
        "feature" => "Idea",
        "ux" => "UX",
        "question" => "Question",
        "account" => "Account",
        "billing" => "Billing",
        "privacy" => "Privacy request",
        "security" => "Security report",
        "import-export" => "Import/export",
        _ => "Other",
    };
}

/// <summary>
/// At most 5 support messages in 10 minutes and 20 a day, per signed-in account, or per address when signed out
/// (launch-bot #308). The address is kept only as a hash inside the cache key, for the length of the window, never on
/// the Feedback row (privacy rule: no raw IPs on accounts).
/// </summary>
public static class SupportLimit
{
    public const int PerTenMinutes = 5;
    public const int PerDay = 20;

    /// <summary>The key: the account when signed in, else a hash of the address.</summary>
    public static string Who(string? userId, string? address) =>
        userId is { Length: > 0 } ? "u:" + userId : "ip:" + Hash(address ?? "unknown");

    private static string Hash(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("lilia-support:" + s)))[..24];

    /// <summary>Takes one message for <paramref name="who"/>; false when a window is full (nothing is counted then).</summary>
    public static async Task<bool> TryTakeAsync(IDistributedCache? cache, string who, CancellationToken ct = default)
    {
        if (cache is null) return true;
        var shortKey = $"support:10m:{who}";
        var dayKey = $"support:day:{who}";
        var inShort = int.TryParse(await cache.GetStringAsync(shortKey, ct), out var a) ? a : 0;
        var inDay = int.TryParse(await cache.GetStringAsync(dayKey, ct), out var b) ? b : 0;
        if (inShort >= PerTenMinutes || inDay >= PerDay) return false;
        // Each window starts at its first message and isn't extended by later ones (as AuthEmailLimit).
        await cache.SetStringAsync(shortKey, (inShort + 1).ToString(), new() { AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(10) }, ct);
        await cache.SetStringAsync(dayKey, (inDay + 1).ToString(), new() { AbsoluteExpirationRelativeToNow = TimeSpan.FromDays(1) }, ct);
        return true;
    }
}

/// <summary>An optional screenshot: one PNG, JPEG or WebP image, at most 5 MB, sent as a data URL.</summary>
public static class SupportScreenshot
{
    public const int MaxBytes = 5 * 1024 * 1024;

    /// <summary>The image's bytes and extension, or an error to show; (null, null, null) when there is none.</summary>
    public static (byte[]? Bytes, string? Ext, string? Error) Parse(string? dataUrl)
    {
        if (string.IsNullOrWhiteSpace(dataUrl)) return (null, null, null);
        var comma = dataUrl.IndexOf(',');
        if (!dataUrl.StartsWith("data:", StringComparison.Ordinal) || comma < 0 || !dataUrl[..comma].EndsWith(";base64", StringComparison.Ordinal))
            return (null, null, "The screenshot must be a PNG, JPEG or WebP image.");
        // Base64 is 4 characters per 3 bytes: refuse before decoding anything far too large.
        if ((long)(dataUrl.Length - comma - 1) * 3 / 4 > MaxBytes + 3)
            return (null, null, "The screenshot is larger than 5 MB.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(dataUrl[(comma + 1)..]); }
        catch (FormatException) { return (null, null, "The screenshot must be a PNG, JPEG or WebP image."); }
        if (bytes.Length > MaxBytes) return (null, null, "The screenshot is larger than 5 MB.");
        // By its first bytes, not by what the browser said.
        var ext = bytes switch
        {
            [0x89, 0x50, 0x4E, 0x47, ..] => "png",
            [0xFF, 0xD8, 0xFF, ..] => "jpg",
            [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "webp",
            _ => null,
        };
        return ext is null ? (null, null, "The screenshot must be a PNG, JPEG or WebP image.") : (bytes, ext, null);
    }

    public static string ContentType(string ext) => ext switch { "png" => "image/png", "jpg" => "image/jpeg", _ => "image/webp" };
}

/// <summary>What the support email says. Everything the person typed is HTML-encoded.</summary>
public sealed record SupportMailContent(
    string Topic, string Message, string ReplyEmail, string? Plan, string? Page, string? AppVersion, string? ApiVersion,
    string? DocumentId, string? DocumentTitle, string? ErrorId, string? ErrorMessage, string? Browser, string AdminUrl,
    string? ScreenshotUrl, bool SignedIn)
{
    /// <summary>"[Lilia support] Bug: the first words of the message…"</summary>
    public string Subject
    {
        get
        {
            var words = string.Join(' ', Message.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Take(8));
            if (words.Length > 60) words = words[..60].TrimEnd();
            if (words.Length < Message.Trim().Length) words += "…";
            return $"[Lilia support] {SupportTopics.Label(Topic)}: {words}";
        }
    }

    /// <summary>The subject the email log keeps: the topic only, never the person's words.</summary>
    public string LogSubject => $"[Lilia support] {SupportTopics.Label(Topic)}";

    private IEnumerable<(string Label, string? Value)> Rows() =>
    [
        ("Topic", SupportTopics.Label(Topic)),
        ("Reply to", ReplyEmail),
        ("Signed in", SignedIn ? "yes" : "no"),
        ("Plan", Plan),
        ("Page", Page),
        ("App version", AppVersion),
        ("API version", ApiVersion),
        ("Document id", DocumentId),
        ("Document title", DocumentTitle),
        ("Error id", ErrorId),
        ("Error", ErrorMessage),
        ("Browser", Browser),
    ];

    public string Text
    {
        get
        {
            var sb = new StringBuilder();
            sb.AppendLine(Message.Trim()).AppendLine().AppendLine("---");
            foreach (var (label, value) in Rows())
                if (!string.IsNullOrWhiteSpace(value)) sb.AppendLine($"{label}: {value}");
            if (ScreenshotUrl is not null) sb.AppendLine($"Screenshot: {ScreenshotUrl}");
            sb.AppendLine($"In admin Feedback: {AdminUrl}");
            sb.AppendLine().AppendLine("Reply to this email to answer them (Reply-To is their address). Document contents are never attached.");
            return sb.ToString();
        }
    }

    public string Html
    {
        get
        {
            static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
            var sb = new StringBuilder();
            sb.Append("<!doctype html><html><body style=\"font:14px/1.5 -apple-system,Segoe UI,sans-serif;color:#1d2733\">");
            sb.Append($"<h2 style=\"margin:0 0 12px;font-size:17px;color:#0868A0\">{E(LogSubject)}</h2>");
            sb.Append($"<div style=\"white-space:pre-wrap;border-left:3px solid #0868A0;padding:8px 12px;background:#f4f7fa\">{E(Message.Trim())}</div>");
            sb.Append("<table style=\"margin-top:16px;border-collapse:collapse;font-size:13px\">");
            foreach (var (label, value) in Rows())
                if (!string.IsNullOrWhiteSpace(value))
                    sb.Append($"<tr><td style=\"padding:2px 12px 2px 0;color:#56616e\">{E(label)}</td><td>{E(value)}</td></tr>");
            if (ScreenshotUrl is not null)
                sb.Append($"<tr><td style=\"padding:2px 12px 2px 0;color:#56616e\">Screenshot</td><td><a href=\"{E(ScreenshotUrl)}\">{E(ScreenshotUrl)}</a></td></tr>");
            sb.Append($"<tr><td style=\"padding:2px 12px 2px 0;color:#56616e\">Admin</td><td><a href=\"{E(AdminUrl)}\">Open in admin Feedback</a></td></tr>");
            sb.Append("</table>");
            sb.Append("<p style=\"margin-top:16px;font-size:12px;color:#56616e\">Reply to this email to answer them: Reply-To is their address. Document contents are never attached.</p>");
            sb.Append("</body></html>");
            return sb.ToString();
        }
    }
}
