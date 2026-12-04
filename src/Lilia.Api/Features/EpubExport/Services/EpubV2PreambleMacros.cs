using System.Text.RegularExpressions;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// What a document's own macros do, read from its preamble for the EPUB's text (4 Dec 2026, the reader check: a Gutenberg
/// book's <c>\Graphic[2in]{pubmark}</c> printed "pubmark", its page labels printed as text). Two kinds matter:
/// <list type="bullet">
/// <item><see cref="Graphics"/>: a macro whose definition places a picture (<c>\includegraphics</c>, or another such
/// macro): in text, its first argument is the picture.</item>
/// <item><see cref="Silent"/>: a macro whose definition prints nothing (only labels, bookmarks, <c>\phantomsection</c>,
/// other silent macros, or nothing at all: <c>\DPPageSep{001.png}{i}</c> is <c>\Pagelabel{i}</c>, a label).</item>
/// </list>
/// </summary>
public sealed class EpubV2PreambleMacros
{
    public HashSet<string> Graphics { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Silent { get; } = new(StringComparer.Ordinal);
    /// <summary>A macro that prints one of its arguments as it is (<c>\DPchg{as printed}{corrected}</c> is <c>#2</c>): which.</summary>
    public Dictionary<string, int> Picks { get; } = new(StringComparer.Ordinal);
    /// <summary>A silent macro that sets a label from one of its arguments (<c>\Pagelabel{x}</c>, <c>\DPPageSep{img}{x}</c>):
    /// which argument (1-based, among the braced ones). The label is a link target in the EPUB (4 Dec 2026).</summary>
    public Dictionary<string, int> Labels { get; } = new(StringComparer.Ordinal);
    /// <summary>A macro that refers to page labels (<c>\Pageref[p.]{x}</c>, <c>\Pagerange{a}{b}</c>): which braced arguments.</summary>
    public Dictionary<string, List<int>> PageRefs { get; } = new(StringComparer.Ordinal);

    private static readonly EpubV2PreambleMacros None = new();

    private static readonly Regex Definition = new(
        @"\\(?:re|provide)?newcommand\*?\s*\{?\\(?<name>[A-Za-z@]+)\}?\s*(?:\[\d\])?\s*(?<opt>\[[^\]]*\])?\s*(?=\{)", RegexOptions.Compiled);

    // What prints nothing in a definition: comments, labels, bookmarks, \phantomsection, parameters, spaces and braces.
    private static readonly Regex NothingPrinted = new(
        @"%[^\n]*|\\phantomsection\b|\\label\s*\{[^{}]*\}|\\pdfbookmark\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}\s*\{[^{}]*\}|\\addcontentsline\s*\{[^{}]*\}\s*\{[^{}]*\}\s*\{[^{}]*\}|\\relax\b|\\ignorespaces\b|[{}\s]",
        RegexOptions.Compiled);

    public static EpubV2PreambleMacros Read(string? preamble)
    {
        if (string.IsNullOrWhiteSpace(preamble) || !preamble.Contains("newcommand", StringComparison.Ordinal)) return None;
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal);
        // Every definition of a name, not only the last (4 Dec 2026, the third reader pass: the cleaned Gutenberg book
        // renews \Graphic as a placeholder box after defining it with \includegraphics; read from the last one only, it
        // was no picture macro and "pubmark" printed as a word). A macro that places a picture in any of them is one.
        var all = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        // Parameter #1 is the optional argument when the macro has one: the braced ones start at #2.
        var optional = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in Definition.Matches(preamble))
            if (EpubV2KatexTex.Group(preamble, m.Index + m.Length) is { } body)
            {
                bodies[m.Groups["name"].Value] = body.Body;
                (all.TryGetValue(m.Groups["name"].Value, out var list) ? list : all[m.Groups["name"].Value] = new List<string>()).Add(body.Body);
                if (m.Groups["opt"].Success) optional.Add(m.Groups["name"].Value);
            }
        var result = new EpubV2PreambleMacros();
        foreach (var (name, body) in bodies)
            if (!optional.Contains(name) && Regex.Match(body, @"^\s*#(?<k>[1-9])\s*(?:%[^\n]*)?$") is { Success: true } pick)
                result.Picks[name] = int.Parse(pick.Groups["k"].Value);
        // To a fixed point: a macro built on a graphics or silent macro is one too (\Figure on \Graphic, \DPPageSep on \Pagelabel).
        for (var round = 0; round < 4; round++)
        {
            var changed = false;
            foreach (var (name, body) in bodies)
            {
                if (!result.Graphics.Contains(name) && all[name].Any(b => b.Contains(@"\includegraphics", StringComparison.Ordinal)
                    || result.Graphics.Any(g => Regex.IsMatch(b, @"\\" + Regex.Escape(g) + @"(?![A-Za-z@])"))))
                    changed |= result.Graphics.Add(name);
                if (!result.Silent.Contains(name) && !result.Graphics.Contains(name))
                {
                    // A parameter printed (\DPchg's #2) is text: only a parameter given to a label or a silent macro isn't.
                    var rest = body;
                    foreach (var silent in result.Silent)
                        rest = Regex.Replace(rest, @"\\" + Regex.Escape(silent) + @"(?![A-Za-z@])\s*(?:\[[^\]]*\])?(?:\s*\{[^{}]*\})*", "");
                    rest = NothingPrinted.Replace(rest, "");
                    if (rest.Length == 0) changed |= result.Silent.Add(name);
                }
            }
            if (!changed) break;
        }
        // Labels and page references, each parameter as the index of a braced argument.
        int? Braced(string name, int parameter) => parameter - (optional.Contains(name) ? 1 : 0) is var k and >= 1 ? k : null;
        for (var round = 0; round < 3; round++)
            foreach (var (name, body) in bodies)
            {
                if (result.Silent.Contains(name) && !result.Labels.ContainsKey(name))
                {
                    var m = Regex.Match(body, @"\\label\s*\{\s*#(?<p>[1-9])\s*\}");
                    if (!m.Success)
                        foreach (var (inner, at) in result.Labels.ToList())
                            if (Regex.Match(body, @"\\" + Regex.Escape(inner) + @"(?![A-Za-z@])\s*(?:\[[^\]]*\])?" + string.Concat(Enumerable.Repeat(@"\s*\{([^{}]*)\}", at))) is { Success: true } use
                                && Regex.Match(use.Groups[at].Value, @"^\s*#(?<p>[1-9])\s*$") is { Success: true } p)
                            { m = p; break; }
                    if (m.Success && Braced(name, int.Parse(m.Groups["p"].Value)) is { } k) result.Labels[name] = k;
                }
                if (!result.PageRefs.ContainsKey(name) && body.Contains(@"\pageref", StringComparison.Ordinal))
                {
                    var refs = Regex.Matches(body, @"\\pageref\s*\{\s*#(?<p>[1-9])\s*\}").Select(x => Braced(name, int.Parse(x.Groups["p"].Value)))
                        .OfType<int>().Distinct().ToList();
                    if (refs.Count > 0) result.PageRefs[name] = refs;
                }
            }
        return result;
    }
}
