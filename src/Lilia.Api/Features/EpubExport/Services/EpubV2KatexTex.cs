using System.Text;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// LaTeX that KaTeX refuses but whose meaning it can show, rewritten for KaTeX only (4 Dec 2026, the reader check: the
/// Calculus book's arrays stayed raw LaTeX in EPUB 3). The picture fallback and the <c>alttext</c> keep the source as
/// written; only the MathML is made from this.
/// <list type="bullet">
/// <item><c>\displaybreak</c> and <c>\allowdisplaybreaks</c> (page breaks) dropped; <c>\textsc</c> as <c>\textrm</c>.</item>
/// <item>An <c>array</c>'s column specification with the array package's parts KaTeX doesn't know: <c>@{…}</c> and
/// <c>!{…}</c> (inter-column material) and <c>&gt;{…}</c>, <c>&lt;{…}</c> (cell decorations) are taken out;
/// <c>p{…}</c>, <c>m{…}</c>, <c>b{…}</c> become <c>l</c>; <c>*{n}{…}</c> is written out n times; any other column
/// letter (dcolumn's <c>D{.}{.}{2}</c>, a <c>\newcolumntype</c>'s <c>.{2,2}</c>, siunitx's <c>S</c>) becomes <c>c</c>.</item>
/// </list>
/// </summary>
public static class EpubV2KatexTex
{
    private static readonly string[] ArrayEnvironments = { "array", "darray", "subarray" };

    // Page-break hints (amsmath's \displaybreak[n], \allowdisplaybreaks) print nothing; \textsc, which KaTeX lacks, is
    // upright text.
    private static readonly System.Text.RegularExpressions.Regex Breaks = new(
        @"\\(?:displaybreak|allowdisplaybreaks)(?![A-Za-z])(?:\s*\[\d\])?", System.Text.RegularExpressions.RegexOptions.Compiled);

    public static string Normalize(string tex)
    {
        if (string.IsNullOrEmpty(tex)) return tex;
        if (tex.Contains("break", StringComparison.Ordinal)) tex = Breaks.Replace(tex, "");
        if (tex.Contains(@"\textsc", StringComparison.Ordinal)) tex = System.Text.RegularExpressions.Regex.Replace(tex, @"\\textsc(?![A-Za-z])", @"\textrm");
        // A line break's space given in a unit KaTeX doesn't know (\\[-0.6\baselineskip]): a plain break.
        if (tex.Contains(@"\\[", StringComparison.Ordinal))
            tex = System.Text.RegularExpressions.Regex.Replace(tex, @"\\\\\[[^\]]*\\[A-Za-z]+[^\]]*\]", @"\\");
        if (!tex.Contains(@"\begin{", StringComparison.Ordinal)) return tex;
        var sb = new StringBuilder(tex.Length);
        var i = 0;
        while (i < tex.Length)
        {
            var at = tex.IndexOf(@"\begin{", i, StringComparison.Ordinal);
            if (at < 0) break;
            var env = ArrayEnvironments.FirstOrDefault(e => string.CompareOrdinal(tex, at + 7, e + "}", 0, e.Length + 1) == 0);
            if (env is null)
            {
                sb.Append(tex, i, at + 7 - i);
                i = at + 7;
                continue;
            }
            var j = at + 7 + env.Length + 1;
            var k = SkipSpaces(tex, j);
            // An optional [t] / [b] position.
            if (k < tex.Length && tex[k] == '[')
            {
                var close = tex.IndexOf(']', k);
                if (close > 0) k = SkipSpaces(tex, close + 1);
            }
            if (k >= tex.Length || tex[k] != '{' || Group(tex, k) is not { } spec)
            {
                sb.Append(tex, i, j - i);
                i = j;
                continue;
            }
            sb.Append(tex, i, k - i).Append('{').Append(Spec(spec.Body, 0)).Append('}');
            i = spec.End;
        }
        sb.Append(tex, i, tex.Length - i);
        return sb.ToString();
    }

    /// <summary>A column specification in the letters and rules KaTeX reads (l, c, r, |, :).</summary>
    public static string Spec(string spec, int depth)
    {
        var sb = new StringBuilder();
        var i = 0;
        while (i < spec.Length)
        {
            var c = spec[i];
            if (char.IsWhiteSpace(c) || c is '{' or '}') { i++; continue; }
            if (c is 'l' or 'c' or 'r' or '|' or ':') { sb.Append(c); i++; continue; }
            if (c is '@' or '!' or '>' or '<')
            {
                i = SkipGroups(spec, i + 1, 1);
                continue;
            }
            if (c == '*')
            {
                var count = Group(spec, SkipSpaces(spec, i + 1));
                var body = count is null ? null : Group(spec, SkipSpaces(spec, count.Value.End));
                if (count is null || body is null) { i++; continue; }
                var inner = depth < 4 ? Spec(body.Value.Body, depth + 1) : "c";
                if (int.TryParse(count.Value.Body.Trim(), out var n))
                    for (var r = 0; r < Math.Clamp(n, 0, 64); r++) sb.Append(inner);
                i = body.Value.End;
                continue;
            }
            if (c is 'p' or 'm' or 'b')
            {
                sb.Append('l');
                i = SkipGroups(spec, i + 1, 1);
                continue;
            }
            if (c == 'w' || c == 'W')
            {
                sb.Append('l');
                i = SkipGroups(spec, i + 1, 2);
                continue;
            }
            if (c == 'D')
            {
                sb.Append('c');
                i = SkipGroups(spec, i + 1, 3);
                continue;
            }
            // Any other column type (a \newcolumntype letter or symbol, siunitx's S[…]): one centred column, its
            // arguments skipped.
            sb.Append('c');
            i++;
            var o = SkipSpaces(spec, i);
            if (o < spec.Length && spec[o] == '[' && spec.IndexOf(']', o) is var cb and > 0) i = cb + 1;
            i = SkipGroups(spec, i, 3);
        }
        return sb.Length == 0 ? "c" : sb.ToString();
    }

    private static int SkipSpaces(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    /// <summary>Up to <paramref name="max"/> braced groups from <paramref name="i"/> skipped.</summary>
    private static int SkipGroups(string s, int i, int max)
    {
        for (var g = 0; g < max; g++)
        {
            var k = SkipSpaces(s, i);
            if (k >= s.Length || s[k] != '{' || Group(s, k) is not { } group) break;
            i = group.End;
        }
        return i;
    }

    /// <summary>The braced group opening at <paramref name="open"/>: its body and the index after its closing brace.</summary>
    public static (string Body, int End)? Group(string s, int open)
    {
        if (open >= s.Length || s[open] != '{') return null;
        var depth = 0;
        for (var k = open; k < s.Length; k++)
        {
            if (s[k] == '\\') { k++; continue; }
            if (s[k] == '{') depth++;
            else if (s[k] == '}' && --depth == 0) return (s[(open + 1)..k], k + 1);
        }
        return null;
    }
}
