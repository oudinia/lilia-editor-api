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

    private static readonly EpubV2PreambleMacros None = new();

    private static readonly Regex Definition = new(
        @"\\(?:re|provide)?newcommand\*?\s*\{?\\(?<name>[A-Za-z@]+)\}?\s*(?:\[\d\])?\s*(?:\[[^\]]*\])?\s*(?=\{)", RegexOptions.Compiled);

    // What prints nothing in a definition: comments, labels, bookmarks, \phantomsection, parameters, spaces and braces.
    private static readonly Regex NothingPrinted = new(
        @"%[^\n]*|\\phantomsection\b|\\label\s*\{[^{}]*\}|\\pdfbookmark\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}\s*\{[^{}]*\}|\\addcontentsline\s*\{[^{}]*\}\s*\{[^{}]*\}\s*\{[^{}]*\}|\\relax\b|\\ignorespaces\b|[{}\s]",
        RegexOptions.Compiled);

    public static EpubV2PreambleMacros Read(string? preamble)
    {
        if (string.IsNullOrWhiteSpace(preamble) || !preamble.Contains("newcommand", StringComparison.Ordinal)) return None;
        var bodies = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Definition.Matches(preamble))
            if (EpubV2KatexTex.Group(preamble, m.Index + m.Length) is { } body)
                bodies[m.Groups["name"].Value] = body.Body;
        var result = new EpubV2PreambleMacros();
        foreach (var (name, body) in bodies)
            if (Regex.Match(body, @"^\s*#(?<k>[1-9])\s*(?:%[^\n]*)?$") is { Success: true } pick) result.Picks[name] = int.Parse(pick.Groups["k"].Value);
        // To a fixed point: a macro built on a graphics or silent macro is one too (\Figure on \Graphic, \DPPageSep on \Pagelabel).
        for (var round = 0; round < 4; round++)
        {
            var changed = false;
            foreach (var (name, body) in bodies)
            {
                if (!result.Graphics.Contains(name) && (body.Contains(@"\includegraphics", StringComparison.Ordinal)
                    || result.Graphics.Any(g => Regex.IsMatch(body, @"\\" + Regex.Escape(g) + @"(?![A-Za-z@])"))))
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
        return result;
    }
}
