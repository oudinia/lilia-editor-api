using System.Text.RegularExpressions;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// The listing an app found Lilia's connector in (1 Dec 2026, the owner: "better we master this process now"): each
/// listing publishes its own connector URL, <c>https://editor.liliaeditor.com/api/mcp?ref=glama</c>, and the ref is kept
/// on the person's <c>connector.connected</c> step. Lowercase letters, digits and dashes, 1 to 32; anything else, or none,
/// is <see cref="Direct"/>.
/// </summary>
public static partial class ConnectorRef
{
    public const string Direct = "direct";

    [GeneratedRegex("^[a-z0-9-]{1,32}$")] private static partial Regex Valid();

    /// <summary>The ref when it is a valid one, else null (the caller decides between "remembered" and "direct").</summary>
    public static string? Parse(string? raw)
    {
        var r = raw?.Trim().ToLowerInvariant();
        return r is not null && Valid().IsMatch(r) ? r : null;
    }

    /// <summary>The ref inside a connector URL (the authorize page's <c>resource</c>), else null.</summary>
    public static string? FromUrl(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return null;
        var query = uri.Query.TrimStart('?').Split('&').Select(p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == "ref");
        return query is null ? null : Parse(Uri.UnescapeDataString(query[1]));
    }

    /// <summary>The ref written in a step's detail ("Claude (abc); ref=glama"), or null when the detail has none.</summary>
    public static string? InDetail(string? detail)
    {
        if (detail is null) return null;
        var i = detail.IndexOf("ref=", StringComparison.Ordinal);
        if (i < 0) return null;
        var rest = detail[(i + 4)..];
        var end = rest.IndexOf(';');
        return Parse(end < 0 ? rest : rest[..end]);
    }
}
