using System.Text.RegularExpressions;

namespace Lilia.Engines;

/// <summary>
/// Inline maths in a document's title (<c>$abc$</c> or <c>\(abc\)</c>), read by one rule in every export. The LaTeX
/// export kept it as maths from API #751 (3 Dec 2026: an amsart note's "A note on $abc$ triples" printed its dollar
/// signs); Word, HTML and Typst printed it as text until 4 Dec 2026. A dollar escaped as <c>\$</c> is text, and a lone
/// dollar ("Costs $5") has no closing one, so it stays text too.
/// </summary>
public static class TitleMaths
{
    /// <summary>
    /// The rule (#751): a pair of single dollars on one line, or <c>\( … \)</c>. Run it after an escaped <c>\$</c> is
    /// set aside, so that a price written <c>\$5</c> never opens maths.
    /// </summary>
    public const string Pattern = @"(?<![\\$])\$(?!\$)([^$\n]+?)(?<![\\$])\$(?!\$)|\\\((.+?)\\\)";

    private static readonly Regex Inline = new(Pattern, RegexOptions.CultureInvariant);

    // An escaped dollar, set aside while the rule runs.
    private const char Escaped = '';

    /// <summary>Whether the title holds inline maths by the rule.</summary>
    public static bool HasMaths(string? title) => Split(title).Any(p => p.IsMaths);

    /// <summary>
    /// The title cut into its text and its maths, in order. A maths part is the formula's source without its
    /// delimiters; a text part is as written (<c>\$</c> included).
    /// </summary>
    public static IReadOnlyList<(string Text, bool IsMaths)> Split(string? title)
    {
        if (string.IsNullOrEmpty(title)) return [];
        if (title.IndexOf('$') < 0 && !title.Contains(@"\(", StringComparison.Ordinal)) return [(title, false)];
        var s = title.Replace(@"\$", Escaped.ToString());
        var parts = new List<(string, bool)>();
        var at = 0;
        foreach (Match m in Inline.Matches(s))
        {
            if (m.Index > at) parts.Add((Restore(s[at..m.Index]), false));
            var maths = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
            parts.Add((Restore(maths), true));
            at = m.Index + m.Length;
        }
        if (at < s.Length) parts.Add((Restore(s[at..]), false));
        return parts;

        static string Restore(string part) => part.Replace(Escaped.ToString(), @"\$");
    }
}
