using System.Text;
using System.Text.RegularExpressions;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// A document's own maths macros that KaTeX can't expand by itself, expanded here before KaTeX reads a formula (4 Dec 2026,
/// the third reader pass: Calculus Made Easy's tables and aligned blocks stayed LaTeX, and two <c>\DPchg</c> formulas became
/// pictures). KaTeX takes a macro as a string and counts its arguments from <c>#1</c> up, so it can't read:
/// <list type="bullet">
/// <item>an optional argument (<c>\newcommand{\Td}[2][r]{…}</c>, <c>\PadTo[3][c]</c>);</item>
/// <item>a body that skips an argument (<c>\DPchg[2]{#2}</c> is read as taking none, and "#2" is an error);</item>
/// <item>a body of text-mode layout: <c>\ifthenelse{\equal{#1}{r}}{…}{…}</c>, <c>\settowidth</c>, <c>\makebox</c>,
/// a <c>tabular</c> of maths cells, <c>\hyperref</c> and <c>\pageref</c>.</item>
/// </list>
/// Those macros (and the ones built on them) are expanded with their arguments, nested ones too; the layout they leave is
/// read as maths: a condition on equal strings is decided, lengths set are dropped, a box is its content, a <c>tabular</c>
/// is an <c>array</c> (its <c>$…$</c> cells maths, its words <c>\text</c>), a link is its text, and a page or label
/// reference is a placeholder the writer fills with the label's text (<see cref="References"/>). Every other macro is left
/// to KaTeX, so a formula without these reads exactly as before. A safety limit (expansions and length) gives the formula
/// back unexpanded, as KaTeX then refuses it and the picture is drawn as before.
/// </summary>
public sealed class EpubV2UserMacros
{
    private sealed record Definition(string Name, int Arity, string? Optional, string Body);

    public const int MaxExpansions = 400;
    public const int MaxLength = 20_000;

    private readonly Dictionary<string, Definition> _defs = new(StringComparer.Ordinal);
    private readonly HashSet<string> _expand = new(StringComparer.Ordinal);
    private readonly Regex? _uses;
    private readonly HashSet<string> _pictures = new(StringComparer.Ordinal);

    public static readonly EpubV2UserMacros None = new(null);

    private static readonly Regex Define = new(
        @"\\(?:re|provide)?newcommand\*?\s*(?:\{\s*\\(?<name>[A-Za-z@]+)\s*\}|\\(?<name>[A-Za-z@]+))\s*(?:\[\s*(?<n>\d)\s*\])?\s*(?:\[(?<opt>[^\]]*)\])?\s*(?=\{)"
        + @"|\\def\s*\\(?<name>[A-Za-z@]+)\s*(?=\{)", RegexOptions.Compiled);

    // TeX's comment: the rest of the line, its line end and the next line's leading spaces.
    private static readonly Regex Comment = new(@"(?<!\\)%[^\n]*(?:\n[ \t]*)?", RegexOptions.Compiled);

    private static readonly Regex Layout = new(
        @"\\(?:ifthenelse|IfFileExists|settowidth|settoheight|settodepth|setlength|addtolength|makebox|framebox|parbox|raisebox|hyperref|pageref|ref|eqref)(?![A-Za-z@])|\\begin\s*\{tabular\}",
        RegexOptions.Compiled);

    private EpubV2UserMacros(string? preamble)
    {
        if (string.IsNullOrWhiteSpace(preamble) || !preamble.Contains('\\')) return;
        var text = Comment.Replace(preamble, "");
        foreach (Match m in Define.Matches(text))
        {
            if (EpubV2KatexTex.Group(text, m.Index + m.Length) is not { } body) continue;
            var name = m.Groups["name"].Value;
            var arity = m.Groups["n"].Success ? int.Parse(m.Groups["n"].Value) : 0;
            _defs[name] = new Definition(name, arity, m.Groups["opt"].Success ? m.Groups["opt"].Value : null, body.Body);
        }
        foreach (var d in _defs.Values)
            if (d.Optional is not null || Enumerable.Range(1, d.Arity).Any(k => !d.Body.Contains("#" + k, StringComparison.Ordinal))
                || Layout.IsMatch(d.Body))
                _expand.Add(d.Name);
        // A macro built on one of those is expanded too (KaTeX would hand the inner one back unread).
        for (var round = 0; round < 6; round++)
        {
            var added = false;
            foreach (var d in _defs.Values)
                if (!_expand.Contains(d.Name) && _expand.Any(e => Regex.IsMatch(d.Body, @"\\" + Regex.Escape(e) + @"(?![A-Za-z@])")))
                    added |= _expand.Add(d.Name);
            if (!added) break;
        }
        // A picture in a formula (\Graphic{200a1} in an aligned) stays as it was: KaTeX can't place it, and the formula is
        // drawn by LaTeX as before.
        _pictures = EpubV2PreambleMacros.Read(preamble).Graphics.ToHashSet(StringComparer.Ordinal);
        if (_expand.Count > 0)
            _uses = new Regex(@"\\(?<name>" + string.Join("|", _expand.OrderByDescending(n => n.Length).Select(Regex.Escape)) + @")(?![A-Za-z@])",
                RegexOptions.Compiled);
    }

    public static EpubV2UserMacros Read(string? preamble) => string.IsNullOrWhiteSpace(preamble) ? None : new EpubV2UserMacros(preamble);

    /// <summary>The macros expanded here (the others are KaTeX's).</summary>
    public IReadOnlyCollection<string> Expanded => _expand;

    /// <summary>
    /// The formula as KaTeX should read it, and the references it holds (each a placeholder <c>ZZLILIAREF{n}ZZ</c> in a
    /// <c>\text</c>: the label's key and its form, ref or eqref). The formula itself when there is nothing to do.
    /// </summary>
    public (string Tex, IReadOnlyList<(string Key, string Form)> References) Expand(string tex)
    {
        var refs = new List<(string, string)>();
        if (string.IsNullOrEmpty(tex)) return (tex, refs);
        var needsUs = _uses?.IsMatch(tex) == true;
        if (!needsUs && !Layout.IsMatch(tex)) return (tex, refs);
        var expanded = needsUs ? ExpandUses(tex) : tex;
        if (expanded is null) return (tex, refs);
        if (expanded.Contains(@"\includegraphics", StringComparison.Ordinal)
            || (_pictures.Count > 0 && Regex.Matches(tex, @"\\([A-Za-z@]+)").Any(c => _pictures.Contains(c.Groups[1].Value))))
            return (tex, refs);
        var read = ReadLayout(expanded, refs);
        return read is null || read.Length > MaxLength ? (tex, Array.Empty<(string, string)>()) : (read, refs);
    }

    /// <summary>The placeholder for reference <paramref name="index"/> as KaTeX writes it in an <c>mtext</c>.</summary>
    public static string Placeholder(int index) => $"ZZLILIAREF{index}ZZ";

    private string? ExpandUses(string tex)
    {
        var count = 0;
        var at = 0;
        while (true)
        {
            var m = _uses!.Match(tex, at);
            if (!m.Success) return tex;
            if (++count > MaxExpansions || tex.Length > MaxLength) return null;
            var d = _defs[m.Groups["name"].Value];
            var i = m.Index + m.Length;
            var args = new List<string>();
            var braced = d.Arity;
            if (d.Optional is not null)
            {
                braced--;
                var k = SkipSpaces(tex, i);
                if (k < tex.Length && tex[k] == '[' && Bracket(tex, k) is { } opt) { args.Add(opt.Body); i = opt.End; }
                else args.Add(d.Optional);
            }
            for (var a = 0; a < braced; a++)
            {
                var k = SkipSpaces(tex, i);
                if (k >= tex.Length) return null;
                if (tex[k] == '{' && EpubV2KatexTex.Group(tex, k) is { } g) { args.Add(g.Body); i = g.End; }
                else if (tex[k] == '\\')
                {
                    var e = k + 1;
                    if (e < tex.Length && char.IsAsciiLetter(tex[e])) while (e < tex.Length && char.IsAsciiLetter(tex[e])) e++;
                    else e++;
                    args.Add(tex[k..Math.Min(e, tex.Length)]);
                    i = Math.Min(e, tex.Length);
                }
                else if (tex[k] == '}') return null;
                else { args.Add(tex[k].ToString()); i = k + 1; }
            }
            var body = Regex.Replace(d.Body, "#([1-9])", p => int.Parse(p.Groups[1].Value) is var n && n <= args.Count ? args[n - 1] : p.Value);
            // A control word in the body glued to a letter after the use ("\Z5") stays a control word: TeX ends it there.
            var glue = body.Length > 0 && Regex.IsMatch(body, @"\\[A-Za-z@]+$") && i < tex.Length && char.IsAsciiLetter(tex[i]) ? " " : "";
            tex = tex[..m.Index] + body + glue + tex[i..];
            at = m.Index;
        }
    }

    private static readonly Regex IfEqual = new(@"\\ifthenelse\s*\{\s*(?<not>\\not\s*)?\\equal\s*(?=\{)", RegexOptions.Compiled);
    private static readonly Regex SetLength = new(@"\\(?:settowidth|settoheight|settodepth|setlength|addtolength)\s*(?=\{)", RegexOptions.Compiled);
    private static readonly Regex Box = new(@"\\(?:makebox|framebox)(?![A-Za-z@])\s*(?:\[[^\]]*\]\s*){0,2}(?=\{)", RegexOptions.Compiled);
    private static readonly Regex ParBox = new(@"\\(?<kind>parbox|raisebox)(?![A-Za-z@])\s*(?:\[[^\]]*\]\s*)*(?=\{)", RegexOptions.Compiled);
    private static readonly Regex Tabular = new(@"\\begin\s*\{tabular\}\s*(?:\[[a-z]\]\s*)?(?=\{)", RegexOptions.Compiled);
    private static readonly Regex Hyperref = new(@"\\hyperref\s*\[[^\]]*\]\s*(?=\{)", RegexOptions.Compiled);
    private static readonly Regex Reference = new(@"(?:\b[pP]p?\.\s*~?\s*)?\\(?<form>pageref|ref|eqref)\s*\{(?<key>[^{}]*)\}", RegexOptions.Compiled);
    private static readonly Regex IfFile = new(@"\\IfFileExists\s*(?=\{)", RegexOptions.Compiled);

    /// <summary>The text-mode layout a macro left, as maths; null when a part can't be read (the formula stays as it was).</summary>
    private static string? ReadLayout(string tex, List<(string, string)> refs)
    {
        // One construct a round (a table of 30 \Td cells is about 120); a formula that never settles is given back.
        for (var round = 0; round < 4 * MaxExpansions; round++)
        {
            var before = tex;
            if (tex.Length > MaxLength) return null;
            // \ifthenelse{\equal{a}{b}}{then}{else}, \ifthenelse{\not\equal{a}{b}}{…}{…}: decided on the strings.
            if (IfEqual.Match(tex) is { Success: true } c)
            {
                var a = EpubV2KatexTex.Group(tex, c.Index + c.Length);
                var b = a is null ? null : EpubV2KatexTex.Group(tex, SkipSpaces(tex, a.Value.End));
                var close = b is null ? -1 : SkipSpaces(tex, b.Value.End);
                if (b is null || close >= tex.Length || tex[close] != '}') return null;
                var then = EpubV2KatexTex.Group(tex, SkipSpaces(tex, close + 1));
                var otherwise = then is null ? null : EpubV2KatexTex.Group(tex, SkipSpaces(tex, then.Value.End));
                if (otherwise is null) return null;
                var equal = a!.Value.Body.Trim() == b.Value.Body.Trim();
                if (c.Groups["not"].Success) equal = !equal;
                tex = tex[..c.Index] + (equal ? then!.Value.Body : otherwise.Value.Body) + tex[otherwise.Value.End..];
                continue;
            }
            if (IfFile.Match(tex) is { Success: true } f)
            {
                var file = EpubV2KatexTex.Group(tex, f.Index + f.Length);
                var then = file is null ? null : EpubV2KatexTex.Group(tex, SkipSpaces(tex, file.Value.End));
                var otherwise = then is null ? null : EpubV2KatexTex.Group(tex, SkipSpaces(tex, then.Value.End));
                if (otherwise is null) return null;
                tex = tex[..f.Index] + then!.Value.Body + tex[otherwise.Value.End..];
                continue;
            }
            if (SetLength.Match(tex) is { Success: true } s)
            {
                var first = EpubV2KatexTex.Group(tex, s.Index + s.Length);
                var second = first is null ? null : EpubV2KatexTex.Group(tex, SkipSpaces(tex, first.Value.End));
                if (second is null) return null;
                tex = tex[..s.Index] + tex[second.Value.End..];
                continue;
            }
            // \parbox[c]{width}{text} and \raisebox{lift}{text}: the text, its line breaks spaces (a box's lines are one
            // cell's, not the display's rows).
            // Boxes innermost first (the last to open), so an outer box reads its inner one as maths already.
            if (Last(ParBox, tex) is { } pb)
            {
                // Both take a length first (the width, the lift), then optional sizes, then the text.
                var arg = EpubV2KatexTex.Group(tex, pb.Index + pb.Length);
                if (arg is not null)
                {
                    var next = SkipSpaces(tex, arg.Value.End);
                    while (next < tex.Length && tex[next] == '[' && Bracket(tex, next) is { } o) next = SkipSpaces(tex, o.End);
                    arg = EpubV2KatexTex.Group(tex, next);
                }
                if (arg is not { } inner) return null;
                var body = Regex.Replace(inner.Body, @"\\(?:begin|end)\s*\{(?:center|flushleft|flushright)\}|\\centering(?![A-Za-z])", "");
                body = Regex.Replace(body, @"\\\\(?:\s*\[[^\]]*\])?", " ");
                tex = tex[..pb.Index] + "{" + Mathify(body) + "}" + tex[inner.End..];
                continue;
            }
            if (Last(Box, tex) is { } x)
            {
                if (EpubV2KatexTex.Group(tex, x.Index + x.Length) is not { } content) return null;
                tex = tex[..x.Index] + "{" + Mathify(content.Body) + "}" + tex[content.End..];
                continue;
            }
            if (Tabular.Match(tex) is { Success: true } t)
            {
                if (EpubV2KatexTex.Group(tex, t.Index + t.Length) is not { } spec) return null;
                var end = tex.IndexOf(@"\end{tabular}", spec.End, StringComparison.Ordinal);
                if (end < 0) return null;
                tex = tex[..t.Index] + @"\begin{array}{" + spec.Body + "}" + Mathify(tex[spec.End..end]) + @"\end{array}" + tex[(end + @"\end{tabular}".Length)..];
                continue;
            }
            if (Hyperref.Match(tex) is { Success: true } h)
            {
                if (EpubV2KatexTex.Group(tex, h.Index + h.Length) is not { } text) return null;
                tex = tex[..h.Index] + text.Body + tex[text.End..];
                continue;
            }
            if (Reference.Match(tex) is { Success: true } r)
            {
                refs.Add((r.Groups["key"].Value.Trim(), r.Groups["form"].Value == "eqref" ? "eqref" : "ref"));
                tex = tex[..r.Index] + @"\text{" + Placeholder(refs.Count - 1) + "}" + tex[(r.Index + r.Length)..];
                continue;
            }
            if (before == tex) return tex;
        }
        return null;
    }

    // What a text part may hold and still be maths as written: spaces, cell and row separators, rules, struts, spacing.
    private static readonly Regex OnlyLayout = new(
        @"^(?:\s|\\[;,:!]|\\q?quad(?![A-Za-z])|\\hline(?![A-Za-z])|\\rule\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}\s*\{[^{}]*\}|\\(?:hfill|hfil|null|strut|relax)(?![A-Za-z])|[{}~])*$",
        RegexOptions.Compiled);

    private static readonly Regex Separators = new(@"(&|\\\\(?:\s*\[[^\]]*\])?|\\hline(?![A-Za-z]))", RegexOptions.Compiled);

    /// <summary>Text-mode material as maths: its <c>$…$</c> parts as they are, its words in <c>\text</c>, its cell and row
    /// separators and spacing kept.</summary>
    internal static string Mathify(string text)
    {
        if (!text.Contains('$')) return OnlyLayout.IsMatch(text) ? text : Words(text);
        var sb = new StringBuilder(text.Length + 16);
        var inMath = false;
        var start = 0;
        for (var i = 0; i <= text.Length; i++)
        {
            if (i < text.Length && (text[i] != '$' || (i > 0 && text[i - 1] == '\\'))) continue;
            var part = text[start..i];
            sb.Append(inMath ? "{" + part + "}" : Words(part));
            inMath = !inMath;
            start = i + 1;
        }
        return sb.ToString();
    }

    private static Match? Last(Regex regex, string tex)
    {
        Match? last = null;
        for (var m = regex.Match(tex); m.Success; m = m.NextMatch()) last = m;
        return last;
    }

    private static readonly Regex TextOrCommand = new(@"\\text\s*\{(?:[^{}]|\{[^{}]*\})*\}|\\[A-Za-z@]+", RegexOptions.Compiled);

    private static string Words(string text)
    {
        // Already maths (an inner box read before): only its \text, commands and symbols, no bare words.
        if (!TextOrCommand.Replace(text, "").Any(char.IsLetter)) return text;
        var sb = new StringBuilder();
        foreach (var piece in Separators.Split(text))
        {
            if (piece.Length == 0) continue;
            if (Separators.IsMatch(piece) && Separators.Match(piece).Length == piece.Length || OnlyLayout.IsMatch(piece)) sb.Append(piece);
            else sb.Append(@"\text{").Append(piece).Append('}');
        }
        return sb.ToString();
    }

    private static int SkipSpaces(string s, int i)
    {
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i;
    }

    private static (string Body, int End)? Bracket(string s, int open)
    {
        var depth = 0;
        for (var k = open + 1; k < s.Length; k++)
        {
            if (s[k] == '\\') { k++; continue; }
            if (s[k] == '{') depth++;
            else if (s[k] == '}') depth--;
            else if (s[k] == ']' && depth == 0) return (s[(open + 1)..k], k + 1);
        }
        return null;
    }
}

/// <summary>
/// The maths macros KaTeX is given, with the document's own macros that are expanded before it (<see cref="EpubV2UserMacros"/>):
/// one per export, so the converter reads both from the one dictionary it is handed (4 Dec 2026).
/// </summary>
public sealed class EpubV2MathMacros : IReadOnlyDictionary<string, string>
{
    private readonly IReadOnlyDictionary<string, string> _inner;

    public EpubV2MathMacros(IReadOnlyDictionary<string, string> inner, EpubV2UserMacros user)
    {
        _inner = inner;
        User = user;
    }

    public EpubV2UserMacros User { get; }

    public string this[string key] => _inner[key];
    public IEnumerable<string> Keys => _inner.Keys;
    public IEnumerable<string> Values => _inner.Values;
    public int Count => _inner.Count;
    public bool ContainsKey(string key) => _inner.ContainsKey(key);
    public bool TryGetValue(string key, out string value) => _inner.TryGetValue(key, out value!);
    public IEnumerator<KeyValuePair<string, string>> GetEnumerator() => _inner.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _inner.GetEnumerator();
}
