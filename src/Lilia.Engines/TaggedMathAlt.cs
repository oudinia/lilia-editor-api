using System.Text;
using System.Text.RegularExpressions;

namespace Lilia.Engines;

/// <summary>
/// A spoken description as each formula's alternate text in the accessible PDF (13 Dec 2026, the accessible-maths push).
///
/// <para>LaTeX's tagging code (latex-lab-math 0.7e, TeX Live 2026) tags every formula as a <c>Formula</c> with MathML
/// beneath it (mathml-SE). It can give the <c>Formula</c> an <c>/Alt</c> too (<c>math/alt/use</c>), but only one made
/// from a fixed template of the LaTeX source ("LaTeX formula starts \begin{math} … LaTeX formula ends"), and it has no
/// key for a formula's own alt. So, checked on this TeX Live: each formula in the body is preceded by
/// <c>\LiliaMathAlt{words}</c>, which keeps the words; a plug of our own on the tagging code's <c>math/content</c> socket
/// (the socket that fills the alt and the source) takes them for the next formula and clears them. A formula with no
/// words (<c>\LiliaMathAlt{}</c>: KaTeX or the speech engine had no answer) gets no <c>/Alt</c>, as before: its MathML
/// alone. The plug only exists when the tagging code's names do (<c>\l__math_content_template_tl</c>); if a later
/// LaTeX renames them, the PDF is as before this change.</para>
///
/// <para>Every formula found gets a marker, even an empty one, so words can't drift to the next formula. Known limit: a
/// formula in a running header (none in Lilia's own page styles) could take the words meant for the next display.</para>
/// </summary>
public static class TaggedMathAlt
{
    /// <param name="Start">Where the formula's opening delimiter starts in the LaTeX.</param>
    /// <param name="End">Just after its closing delimiter.</param>
    /// <param name="Tex">The maths between the delimiters.</param>
    /// <param name="Environment">The environment (<c>align</c>), or null for <c>$</c>, <c>$$</c>, <c>\(</c>, <c>\[</c>.</param>
    public sealed record Formula(int Start, int End, string Tex, bool Display, string? Environment);

    private static readonly HashSet<string> MathEnvironments = new(StringComparer.Ordinal)
    {
        "equation", "equation*", "align", "align*", "alignat", "alignat*", "flalign", "flalign*", "gather", "gather*",
        "multline", "multline*", "eqnarray", "eqnarray*", "displaymath", "math",
    };

    // Content that isn't LaTeX to read: a $ inside is a dollar, not maths.
    private static readonly HashSet<string> Verbatim = new(StringComparer.Ordinal)
        { "verbatim", "verbatim*", "Verbatim", "lstlisting", "minted", "comment" };

    /// <summary>The preamble lines: <c>\LiliaMathAlt</c> and the plug that gives its words to the next formula.</summary>
    public const string Preamble = """
        % Spoken descriptions of the formulas as their alternate text (TaggedMathAlt)
        \ExplSyntaxOn
        \tl_new:N \g_lilia_math_alt_tl
        \NewDocumentCommand \LiliaMathAlt { m } { \tl_gset:Nn \g_lilia_math_alt_tl {#1} }
        \AddToHook{begindocument}
          {
            \cs_if_exist:NT \l__math_content_template_tl
              {
                \NewTaggingSocketPlug {math/content} {lilia-spoken}
                  {
                    \tl_set:Ne \l__math_content_AF_source_tl { \l__math_texsource_template_tl }
                    \tl_set_eq:NN \l__math_content_alt_tl \g_lilia_math_alt_tl
                    \tl_gclear:N \g_lilia_math_alt_tl
                    \tl_set:Nn \l__math_content_AF_mathml_tl { }
                    \tl_set:Nn \l__math_content_actual_tl { }
                  }
                \AssignTaggingSocketPlug {math/content} {lilia-spoken}
                \tagpdfsetup { math/alt/use = true }
              }
            \cs_if_exist:NT \pdfstringdefDisableCommands
              { \pdfstringdefDisableCommands { \cs_set_eq:NN \LiliaMathAlt \use_none:n } }
          }
        \ExplSyntaxOff
        """;

    /// <summary>The formulas of the body (after <c>\begin{document}</c>), outermost only, in order.</summary>
    public static IReadOnlyList<Formula> Find(string latex)
    {
        var found = new List<Formula>();
        var at = latex.IndexOf(@"\begin{document}", StringComparison.Ordinal);
        if (at < 0) return found;
        var n = latex.Length;
        var i = at + @"\begin{document}".Length;
        while (i < n)
        {
            var c = latex[i];
            if (c == '%')
            {
                i = EndOfLine(latex, i);
                continue;
            }
            if (c == '$')
            {
                var dbl = i + 1 < n && latex[i + 1] == '$';
                var from = i + (dbl ? 2 : 1);
                var close = FindClose(latex, from, dbl ? "$$" : "$");
                if (close < 0) { i = from; continue; }
                var end = close + (dbl ? 2 : 1);
                found.Add(new Formula(i, end, latex[from..close], dbl, null));
                i = end;
                continue;
            }
            if (c != '\\' || i + 1 >= n)
            {
                i++;
                continue;
            }
            var d = latex[i + 1];
            if (d is '(' or '[')
            {
                var closer = d == '(' ? @"\)" : @"\]";
                var close = FindClose(latex, i + 2, closer);
                if (close < 0) { i += 2; continue; }
                found.Add(new Formula(i, close + 2, latex[(i + 2)..close], d == '[', null));
                i = close + 2;
                continue;
            }
            if (!char.IsAsciiLetter(d))
            {
                i += 2; // \$ \% \\ \{ …
                continue;
            }
            var j = i + 1;
            while (j < n && char.IsAsciiLetter(latex[j])) j++;
            var name = latex[(i + 1)..j];
            if (name == "begin" && Group(latex, j) is { } env)
            {
                var bodyStart = env.End;
                if (MathEnvironments.Contains(env.Text) && FindEnd(latex, bodyStart, env.Text) is >= 0 and var endAt)
                {
                    var end = endAt + $@"\end{{{env.Text}}}".Length;
                    found.Add(new Formula(i, end, latex[bodyStart..endAt], env.Text != "math", env.Text));
                    i = end;
                    continue;
                }
                if (Verbatim.Contains(env.Text) && FindEnd(latex, bodyStart, env.Text) is >= 0 and var vEnd)
                {
                    i = vEnd + $@"\end{{{env.Text}}}".Length;
                    continue;
                }
                i = bodyStart;
                continue;
            }
            if (name is "verb" or "lstinline")
            {
                var k = j < n && latex[j] == '*' ? j + 1 : j;
                if (k < n)
                {
                    var stop = latex.IndexOf(latex[k], k + 1);
                    i = stop < 0 ? n : stop + 1;
                    continue;
                }
            }
            if (name is "url" or "href" && Group(latex, j) is { } address)
            {
                i = address.End; // an address may hold $ or %
                continue;
            }
            i = j;
        }
        return found;
    }

    /// <summary>
    /// The LaTeX with <c>\LiliaMathAlt{words}</c> before each formula (<paramref name="spoken"/>[k] for
    /// <paramref name="formulas"/>[k]; null or blank: no words) and <see cref="Preamble"/> before <c>\begin{document}</c>.
    /// </summary>
    public static string Apply(string latex, IReadOnlyList<Formula> formulas, IReadOnlyList<string?> spoken)
    {
        var at = latex.IndexOf(@"\begin{document}", StringComparison.Ordinal);
        if (at < 0 || formulas.Count == 0) return latex;
        var sb = new StringBuilder(latex.Length + formulas.Count * 48 + Preamble.Length + 2);
        sb.Append(latex, 0, at).Append(Preamble).Append('\n');
        var from = at;
        for (var k = 0; k < formulas.Count; k++)
        {
            var f = formulas[k];
            if (f.Start < from) continue; // not in order: never expected from Find
            sb.Append(latex, from, f.Start - from);
            sb.Append(@"\LiliaMathAlt{").Append(ForTex(k < spoken.Count ? spoken[k] : null)).Append('}');
            from = f.Start;
        }
        sb.Append(latex, from, latex.Length - from);
        return sb.ToString();
    }

    /// <summary>Spoken text safe inside a TeX argument and a PDF string: letters, digits, spaces and plain punctuation.</summary>
    public static string ForTex(string? speech)
    {
        if (string.IsNullOrWhiteSpace(speech)) return "";
        var sb = new StringBuilder(speech.Length);
        foreach (var c in speech)
            sb.Append(char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) is System.Globalization.UnicodeCategory.NonSpacingMark
                      || c is ',' or '.' or ';' or ':' or '\'' or '-' or '(' or ')' or '?' or '!' or '/' or '’' ? c : ' ');
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static readonly Regex Labels = new(@"\\(?:label|tag\*?)\s*\{[^{}]*\}|\\(?:nonumber|notag)\b", RegexOptions.Compiled);

    /// <summary>The formula as KaTeX reads it: labels and tags out, an alignment as KaTeX's own (aligned, gathered…).</summary>
    public static string ForKatex(Formula f)
    {
        var tex = Labels.Replace(f.Tex, "").Trim();
        return f.Environment switch
        {
            "align" or "align*" or "flalign" or "flalign*" => $@"\begin{{aligned}}{tex}\end{{aligned}}",
            "alignat" or "alignat*" => $@"\begin{{alignedat}}{tex}\end{{alignedat}}",
            "gather" or "gather*" or "multline" or "multline*" => $@"\begin{{gathered}}{tex}\end{{gathered}}",
            "eqnarray" or "eqnarray*" => $@"\begin{{array}}{{rcl}}{tex}\end{{array}}",
            _ => tex,
        };
    }

    private static int EndOfLine(string s, int i)
    {
        var nl = s.IndexOf('\n', i);
        return nl < 0 ? s.Length : nl + 1;
    }

    /// <summary>Where <paramref name="closer"/> closes maths opened before <paramref name="from"/>: outside braces (a
    /// <c>\text{$y$}</c> inside is skipped), never an escaped one, comments aside. -1 when it never does.</summary>
    private static int FindClose(string s, int from, string closer)
    {
        var depth = 0;
        for (var i = from; i < s.Length; i++)
        {
            var c = s[i];
            if (c == '%') { i = EndOfLine(s, i) - 1; continue; }
            if (c == '\\')
            {
                if (depth == 0 && closer[0] == '\\' && string.CompareOrdinal(s, i, closer, 0, closer.Length) == 0) return i;
                i++; // the escaped character
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}') { if (--depth < 0) return -1; }
            else if (c == '$' && depth == 0 && closer[0] == '$')
            {
                if (closer.Length == 1) return i;
                if (i + 1 < s.Length && s[i + 1] == '$') return i;
                return -1; // a single $ inside $$ … $$: not what we think it is
            }
            if (c == '\n' && i + 1 < s.Length && s[i + 1] == '\n' && closer == "$") return -1; // maths never crosses a paragraph
        }
        return -1;
    }

    /// <summary>Where the <c>\end{env}</c> matching a <c>\begin{env}</c> before <paramref name="from"/> starts.</summary>
    private static int FindEnd(string s, int from, string env)
    {
        var open = $@"\begin{{{env}}}";
        var close = $@"\end{{{env}}}";
        var depth = 1;
        var i = from;
        while (true)
        {
            var e = s.IndexOf(close, i, StringComparison.Ordinal);
            if (e < 0) return -1;
            var b = s.IndexOf(open, i, StringComparison.Ordinal);
            if (b >= 0 && b < e)
            {
                depth++;
                i = b + open.Length;
                continue;
            }
            if (--depth == 0) return e;
            i = e + close.Length;
        }
    }

    private readonly record struct Braced(string Text, int End);

    // A {group} right after position i (spaces allowed), flat: environment names and addresses have no braces inside.
    private static Braced? Group(string s, int i)
    {
        while (i < s.Length && s[i] is ' ' or '\t') i++;
        if (i >= s.Length || s[i] != '{') return null;
        var close = s.IndexOf('}', i + 1);
        return close < 0 ? null : new Braced(s[(i + 1)..close], close + 1);
    }
}
