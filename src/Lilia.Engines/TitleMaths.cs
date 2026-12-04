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

    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        ["times"] = "×", ["cdot"] = "·", ["pm"] = "±", ["mp"] = "∓", ["div"] = "÷", ["le"] = "≤", ["leq"] = "≤", ["ge"] = "≥",
        ["geq"] = "≥", ["neq"] = "≠", ["ne"] = "≠", ["approx"] = "≈", ["sim"] = "∼", ["equiv"] = "≡", ["to"] = "→",
        ["rightarrow"] = "→", ["leftarrow"] = "←", ["infty"] = "∞", ["ldots"] = "…", ["dots"] = "…", ["cdots"] = "⋯",
        ["in"] = "∈", ["subset"] = "⊂", ["cup"] = "∪", ["cap"] = "∩", ["partial"] = "∂", ["nabla"] = "∇", ["sum"] = "∑",
        ["prod"] = "∏", ["int"] = "∫", ["sqrt"] = "√", ["circ"] = "∘", ["degree"] = "°",
        ["alpha"] = "α", ["beta"] = "β", ["gamma"] = "γ", ["delta"] = "δ", ["epsilon"] = "ε", ["varepsilon"] = "ε", ["zeta"] = "ζ",
        ["eta"] = "η", ["theta"] = "θ", ["iota"] = "ι", ["kappa"] = "κ", ["lambda"] = "λ", ["mu"] = "μ", ["nu"] = "ν",
        ["xi"] = "ξ", ["pi"] = "π", ["rho"] = "ρ", ["sigma"] = "σ", ["tau"] = "τ", ["phi"] = "φ", ["varphi"] = "φ",
        ["chi"] = "χ", ["psi"] = "ψ", ["omega"] = "ω", ["Gamma"] = "Γ", ["Delta"] = "Δ", ["Theta"] = "Θ", ["Lambda"] = "Λ",
        ["Pi"] = "Π", ["Sigma"] = "Σ", ["Phi"] = "Φ", ["Psi"] = "Ψ", ["Omega"] = "Ω",
    };

    private static readonly Dictionary<char, char> Superscripts = new()
    {
        ['0'] = '⁰', ['1'] = '¹', ['2'] = '²', ['3'] = '³', ['4'] = '⁴', ['5'] = '⁵', ['6'] = '⁶', ['7'] = '⁷', ['8'] = '⁸', ['9'] = '⁹',
        ['+'] = '⁺', ['-'] = '⁻', ['n'] = 'ⁿ',
    };

    /// <summary>
    /// The title as plain text, its maths written with characters (4 Dec 2026, the tester's retest): "A $200 \times 12$
    /// table" is "A 200 × 12 table" where only text can go (a browser tab, a file's title). Common operators, relations and
    /// Greek letters become their characters, a single-character power its superscript; other commands and braces go.
    /// </summary>
    public static string Plain(string? title)
    {
        if (string.IsNullOrWhiteSpace(title)) return string.Empty;
        var sb = new System.Text.StringBuilder();
        foreach (var (text, isMaths) in Split(title))
        {
            if (!isMaths)
            {
                // A dollar that opens no maths ("Costs $5") is a dollar: kept through the plain-text pass, which drops "$".
                var plain = LatexText.Plain(text.Replace("$", "\uE001")).Replace("\uE001", "$");
                sb.Append(plain.Length > 0 ? (char.IsWhiteSpace(text[0]) ? " " : "") + plain + (char.IsWhiteSpace(text[^1]) ? " " : "") : text.Trim().Length == 0 ? text : "");
                continue;
            }
            var m = Regex.Replace(text, @"\\([A-Za-z]+)\s*", x => Symbols.TryGetValue(x.Groups[1].Value, out var c) ? " " + c + " " : "");
            m = Regex.Replace(m, @"\\[,;:! ]", " ");
            m = Regex.Replace(m, @"\^\{?([0-9+\-n])\}?", x => Superscripts[x.Groups[1].Value[0]].ToString());
            m = m.Replace("{", "").Replace("}", "").Replace("^", "").Replace("_", "");
            m = Regex.Replace(m, @"\s+", " ").Trim();
            m = Regex.Replace(m, @"\(\s+|\s+\)", x => x.Value.Trim());
            sb.Append(m);
        }
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }
}
