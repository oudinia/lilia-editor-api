using System.Text.RegularExpressions;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>The entry point's fields, made safe to keep (30 Nov 2026; StepsController).</summary>
public static partial class StepEntryPoint
{
    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,39}$")] private static partial Regex Word();
    [GeneratedRegex(@"^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?(\.[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?)+$")] private static partial Regex Host();
    [GeneratedRegex("^[a-z0-9][a-z0-9-]{0,59}$")] private static partial Regex Slug();
    [GeneratedRegex("^[A-Za-z0-9._~-]{1,40}$")] private static partial Regex Segment();

    /// <summary>
    /// A page path: segments of plain words, an id-like segment (a GUID, a long token, anything with digits past
    /// 11 characters) as <c>{id}</c>, at most 6 segments; of the query only <c>example=&lt;slug&gt;</c>. Null when it
    /// isn't a path.
    /// </summary>
    public static string? Path(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();
        if (raw.Length > 500 || raw[0] != '/' || raw.StartsWith("//")) return null;
        var q = raw.IndexOfAny(['?', '#']);
        var pathPart = q < 0 ? raw : raw[..q];
        var query = q < 0 || raw[q] == '#' ? "" : raw[(q + 1)..].Split('#')[0];
        var segments = pathPart.Split('/', StringSplitOptions.RemoveEmptyEntries).Take(6)
            .Select(s => Guid.TryParse(s, out _) || s.Length > 24 || (s.Length > 11 && s.Any(char.IsAsciiDigit)) || !Segment().IsMatch(s)
                ? "{id}" : s.ToLowerInvariant());
        var path = "/" + string.Join('/', segments);
        var example = query.Split('&').Select(p => p.Split('=', 2)).FirstOrDefault(p => p.Length == 2 && p[0] == "example")?[1];
        if (example is not null && Slug().IsMatch(example.ToLowerInvariant())) path += "?example=" + example.ToLowerInvariant();
        return path.Length <= 200 ? path : path[..200];
    }

    /// <summary><c>utm=…; ref=…; from=host</c>, each kept only when it is a plain word or a host name.</summary>
    public static string? Detail(string? utmSource, string? reference, string? referrerHost)
    {
        var parts = new List<string>();
        if (Clean(utmSource) is { } utm) parts.Add($"utm={utm}");
        if (Clean(reference) is { } r) parts.Add($"ref={r}");
        var host = referrerHost?.Trim().ToLowerInvariant();
        if (host is { Length: > 0 and <= 100 } && host.StartsWith("www.")) host = host[4..];
        if (host is { Length: > 0 and <= 100 } && Host().IsMatch(host)) parts.Add($"from={host}");
        var detail = string.Join("; ", parts);
        return detail.Length == 0 ? null : detail.Length <= 200 ? detail : detail[..200];
    }

    private static string? Clean(string? word)
    {
        var w = word?.Trim().ToLowerInvariant();
        return w is not null && Word().IsMatch(w) ? w : null;
    }
}
