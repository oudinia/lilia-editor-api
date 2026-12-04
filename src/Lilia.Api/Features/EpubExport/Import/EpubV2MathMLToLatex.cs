using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Lilia.Api.Features.EpubImport.Services;

/// <summary>
/// MathML read back into LaTeX for the EPUB import (piece 3, 3 Dec 2026, launch-bot #291: an imported book's block
/// <c>E = mc²</c> came in as the paragraph "E=mc2", superscript flattened).
///
/// <para>The order is the audit's (2026-11-20, "Import today"): the LaTeX a writer kept with the formula first
/// (<c>annotation encoding="application/x-tex"</c>, which KaTeX, MathJax, Pandoc and Lilia's own export write), then
/// <c>alttext</c> when it reads as LaTeX, and only then a conversion of the presentation MathML. The API had no
/// converter; this one is a port of the web editor's paste converter (<c>lilia-web-editor/src/lib/mathPaste.ts</c>,
/// <c>mathmlToLatex</c>), so a formula pasted into the editor and one imported from a book read the same, plus
/// <c>aligned</c> tables, <c>cases</c>, accents under, <c>menclose</c> and the stretchy fences KaTeX writes.</para>
///
/// <para><b>Out of scope</b>, reported per element in <see cref="Result.Unsupported"/> (the import turns them into a
/// diagnostic, and keeps what text they hold): content MathML (<c>apply</c>, <c>ci</c>, <c>cn</c>…), elementary
/// maths (<c>mstack</c>, <c>mlongdiv</c>, <c>msgroup</c>, <c>msrow</c>, <c>mscarries</c>, <c>msline</c>),
/// <c>mglyph</c> pictures, <c>maction</c> beyond its first child, and table attributes other than row and column
/// alignment (lines, spacing, frames).</para>
/// </summary>
public static class EpubV2MathMLToLatex
{
    public sealed record Result(string Latex, string Source, IReadOnlyList<string> Unsupported);

    private static readonly XNamespace MathNs = "http://www.w3.org/1998/Math/MathML";

    /// <summary>The LaTeX of a <c>math</c> element: its annotation, its alttext, or a conversion (Source says which).</summary>
    public static Result Read(XElement math)
    {
        var tex = math.Descendants().FirstOrDefault(e => Local(e) == "annotation"
            && (string?)e.Attribute("encoding") is { } enc && TexEncodings.Contains(enc.Trim()));
        if (tex is not null && !string.IsNullOrWhiteSpace(tex.Value)) return new Result(StripDisplaystyle(tex.Value), "annotation", Array.Empty<string>());
        var alt = (string?)math.Attribute("alttext");
        if (!string.IsNullOrWhiteSpace(alt) && LooksLikeLatex(alt)) return new Result(StripDisplaystyle(alt), "alttext", Array.Empty<string>());
        var unsupported = new List<string>();
        var converted = Tidy(Mml(math, unsupported));
        if (converted.Length == 0 && !string.IsNullOrWhiteSpace(alt)) return new Result(alt.Trim(), "alttext", unsupported);
        return new Result(converted, "converted", unsupported.Distinct().ToList());
    }

    private static readonly HashSet<string> TexEncodings = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/x-tex", "application/x-latex", "text/x-latex", "text/x-tex", "TeX", "LaTeX", "application/tex",
    };

    /// <summary>Whether a string reads as LaTeX maths rather than prose or a spoken description: a command, a braced
    /// script, or only maths characters. Used for <c>alttext</c> and for an image's alt text.</summary>
    public static bool LooksLikeLatex(string text)
    {
        var t = text.Trim();
        if (t.Length == 0 || t.Length > 4000) return false;
        if (!Balanced(t)) return false;
        if (Regex.IsMatch(t, @"\\[A-Za-z]+")) return true;
        if (Regex.IsMatch(t, @"[\^_]\{?[A-Za-z0-9]")) return true;
        // "x = 2y + 1" is maths; "A blue rectangle" is a description.
        return Regex.IsMatch(t, @"^[A-Za-z0-9\s+\-*/=<>()\[\]|.,'!]+$") && Regex.IsMatch(t, @"[=<>+\-*/]") && !Regex.IsMatch(t, @"[A-Za-z]{4,}");
    }

    private static bool Balanced(string s)
    {
        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth < 0) return false;
        }
        return depth == 0;
    }

    /// <summary><c>{\displaystyle …}</c> (Wikipedia's and MathJax's annotations) as its body.</summary>
    public static string StripDisplaystyle(string tex)
    {
        var m = Regex.Match(tex.Trim(), @"^\{\\displaystyle\s*([\s\S]*)\}$");
        return (m.Success ? m.Groups[1].Value : tex).Trim();
    }

    // ── Characters ─────────────────────────────────────────────────

    private static readonly Dictionary<string, string> Symbols = new(StringComparer.Ordinal)
    {
        ["≤"] = @"\le", ["≥"] = @"\ge", ["≠"] = @"\neq", ["±"] = @"\pm", ["∓"] = @"\mp", ["×"] = @"\times", ["·"] = @"\cdot", ["⋅"] = @"\cdot",
        ["÷"] = @"\div", ["→"] = @"\to", ["←"] = @"\leftarrow", ["↔"] = @"\leftrightarrow", ["⇒"] = @"\Rightarrow", ["⇐"] = @"\Leftarrow",
        ["⇔"] = @"\Leftrightarrow", ["↦"] = @"\mapsto", ["⟶"] = @"\longrightarrow", ["⟹"] = @"\Longrightarrow", ["∞"] = @"\infty",
        ["∑"] = @"\sum", ["∏"] = @"\prod", ["∐"] = @"\coprod", ["∫"] = @"\int", ["∬"] = @"\iint", ["∭"] = @"\iiint", ["∮"] = @"\oint",
        ["⋃"] = @"\bigcup", ["⋂"] = @"\bigcap", ["⨁"] = @"\bigoplus", ["⨂"] = @"\bigotimes",
        ["∂"] = @"\partial", ["∇"] = @"\nabla", ["∈"] = @"\in", ["∉"] = @"\notin", ["∋"] = @"\ni", ["⊂"] = @"\subset",
        ["⊆"] = @"\subseteq", ["⊃"] = @"\supset", ["⊇"] = @"\supseteq", ["⊊"] = @"\subsetneq", ["∪"] = @"\cup", ["∩"] = @"\cap",
        ["∅"] = @"\emptyset", ["∀"] = @"\forall", ["∃"] = @"\exists", ["∄"] = @"\nexists", ["¬"] = @"\neg", ["∧"] = @"\wedge", ["∨"] = @"\vee",
        ["≈"] = @"\approx", ["≡"] = @"\equiv", ["∼"] = @"\sim", ["≃"] = @"\simeq", ["≅"] = @"\cong", ["∝"] = @"\propto",
        ["…"] = @"\ldots", ["⋯"] = @"\cdots", ["⋮"] = @"\vdots", ["⋱"] = @"\ddots", ["′"] = "'", ["″"] = "''", ["‴"] = "'''",
        ["∘"] = @"\circ", ["⊗"] = @"\otimes", ["⊕"] = @"\oplus", ["†"] = @"\dagger", ["ℏ"] = @"\hbar", ["ℓ"] = @"\ell",
        ["ℝ"] = @"\mathbb{R}", ["ℕ"] = @"\mathbb{N}", ["ℤ"] = @"\mathbb{Z}", ["ℚ"] = @"\mathbb{Q}", ["ℂ"] = @"\mathbb{C}", ["√"] = @"\surd",
        ["⟨"] = @"\langle", ["⟩"] = @"\rangle", ["〈"] = @"\langle", ["〉"] = @"\rangle", ["\u2329"] = @"\langle", ["\u232A"] = @"\rangle", ["‖"] = @"\|", ["∣"] = @"\mid", ["−"] = "-",
        ["∗"] = @"\ast", ["°"] = @"^{\circ}", ["≪"] = @"\ll", ["≫"] = @"\gg", ["⊥"] = @"\perp", ["∥"] = @"\parallel", ["∠"] = @"\angle",
        ["△"] = @"\triangle", ["□"] = @"\square", ["∖"] = @"\setminus", ["⌊"] = @"\lfloor", ["⌋"] = @"\rfloor", ["⌈"] = @"\lceil",
        ["⌉"] = @"\rceil", ["≺"] = @"\prec", ["≻"] = @"\succ", ["⪯"] = @"\preceq", ["⪰"] = @"\succeq", ["≜"] = @"\triangleq",
        ["⊤"] = @"\top", ["⊢"] = @"\vdash", ["⊨"] = @"\models", ["⋆"] = @"\star", ["≔"] = ":=", ["ℜ"] = @"\Re", ["ℑ"] = @"\Im", ["ℵ"] = @"\aleph",
        ["{"] = @"\{", ["}"] = @"\}", ["%"] = @"\%", ["#"] = @"\#", ["&"] = @"\&", ["_"] = @"\_", ["$"] = @"\$",
        ["\u2061"] = "", ["\u2062"] = "", ["\u2063"] = ",", ["\u2064"] = "+", ["\u00a0"] = " ", ["\u200b"] = "",
        ["\u2009"] = @"\,", ["\u205f"] = @"\:", ["\u2003"] = @"\quad",
    };

    private static readonly Dictionary<string, string> Greek = new(StringComparer.Ordinal)
    {
        ["α"] = "alpha", ["β"] = "beta", ["γ"] = "gamma", ["δ"] = "delta", ["ε"] = "varepsilon", ["ϵ"] = "epsilon", ["ζ"] = "zeta",
        ["η"] = "eta", ["θ"] = "theta", ["ϑ"] = "vartheta", ["ι"] = "iota", ["κ"] = "kappa", ["λ"] = "lambda", ["μ"] = "mu", ["ν"] = "nu",
        ["ξ"] = "xi", ["π"] = "pi", ["ϖ"] = "varpi", ["ρ"] = "rho", ["ϱ"] = "varrho", ["σ"] = "sigma", ["ς"] = "varsigma", ["τ"] = "tau",
        ["υ"] = "upsilon", ["φ"] = "varphi", ["ϕ"] = "phi", ["χ"] = "chi", ["ψ"] = "psi", ["ω"] = "omega",
        ["Γ"] = "Gamma", ["Δ"] = "Delta", ["Θ"] = "Theta", ["Λ"] = "Lambda", ["Ξ"] = "Xi", ["Π"] = "Pi", ["Σ"] = "Sigma",
        ["Υ"] = "Upsilon", ["Φ"] = "Phi", ["Ψ"] = "Psi", ["Ω"] = "Omega",
    };

    private static readonly HashSet<string> Functions = new(StringComparer.Ordinal)
    {
        "sin", "cos", "tan", "cot", "sec", "csc", "arcsin", "arccos", "arctan", "sinh", "cosh", "tanh", "coth",
        "log", "ln", "lg", "exp", "lim", "max", "min", "sup", "inf", "det", "dim", "ker", "deg", "gcd", "arg", "Pr", "liminf", "limsup", "hom",
    };

    private static readonly HashSet<string> Big = new(StringComparer.Ordinal)
    {
        "∑", "∏", "∐", "∫", "∬", "∭", "∮", "⋃", "⋂", "⨁", "⨂", "lim", "max", "min", "sup", "inf", "liminf", "limsup",
    };

    /// <summary>Unicode maths text as LaTeX, a character at a time.</summary>
    public static string CharsToLatex(string text)
    {
        var sb = new StringBuilder();
        var e = System.Globalization.StringInfo.GetTextElementEnumerator(text);
        while (e.MoveNext())
        {
            var ch = (string)e.Current;
            if (Greek.TryGetValue(ch, out var g)) sb.Append('\\').Append(g).Append(' ');
            else if (Symbols.TryGetValue(ch, out var s)) sb.Append(s).Append(Regex.IsMatch(s, @"^\\[a-zA-Z]+$") ? " " : "");
            else if (ch == "\\") sb.Append(@"\backslash ");
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    private static string Identifier(string text, string? variant)
    {
        var t = text.Trim();
        if (Functions.Contains(t)) return $"\\{t} ";
        var body = CharsToLatex(t).Trim();
        var wrap = variant switch
        {
            "double-struck" => "mathbb", "bold" => "mathbf", "script" => "mathcal", "fraktur" => "mathfrak",
            "sans-serif" => "mathsf", "normal" => "mathrm", "bold-italic" => "boldsymbol", "monospace" => "mathtt", _ => null,
        };
        // An upright single symbol (a digit, a Greek capital) needs no \mathrm.
        if (wrap is not null && !(variant == "normal" && new System.Globalization.StringInfo(t).LengthInTextElements == 1 && !char.IsAsciiLetter(t[0])))
            return $"\\{wrap}{{{body}}}";
        if (new System.Globalization.StringInfo(t).LengthInTextElements > 1 && Regex.IsMatch(t, "^[a-zA-Z]+$")) return $"\\mathrm{{{t}}}";
        // \alpha before a letter needs its space (\alphax isn't \alpha x); Tidy drops the ones that end up before _ ^ }.
        return Regex.IsMatch(body, @"\\[a-zA-Z]+$") ? body + " " : body;
    }

    /// <summary>A superscript that is only primes (', '', \prime), as the primes to write after the base; else null.</summary>
    private static string? Primes(string sup)
    {
        var t = Regex.Replace(sup.Trim(), @"^\{(.*)\}$", "$1").Trim();
        t = Regex.Replace(t, @"\\prime\b\s*", "'");
        return t.Length > 0 && t.All(c => c == '\'') ? t : null;
    }

    private static string Group(string s)
    {
        var t = s.Trim();
        return new System.Globalization.StringInfo(t).LengthInTextElements == 1 || Regex.IsMatch(t, @"^\\[a-zA-Z]+$") ? t : $"{{{t}}}";
    }

    private static readonly Dictionary<string, string> Accents = new(StringComparer.Ordinal)
    {
        ["^"] = "hat", ["ˆ"] = "hat", ["\u0302"] = "hat", ["¯"] = "bar", ["‾"] = "overline", ["\u0305"] = "overline", ["→"] = "vec", ["\u20d7"] = "vec",
        ["~"] = "tilde", ["˜"] = "tilde", ["\u0303"] = "tilde", ["˙"] = "dot", ["\u0307"] = "dot", ["¨"] = "ddot", ["\u0308"] = "ddot", ["ˇ"] = "check",
        ["\u030c"] = "check", ["´"] = "acute", ["`"] = "grave", ["˘"] = "breve", ["⃡"] = "overleftrightarrow", ["←"] = "overleftarrow",
    };

    private static readonly HashSet<string> Open = new(StringComparer.Ordinal) { "(", "[", "{", "|", "‖", "⟨", "〈", "\u2329", "⌊", "⌈" };
    private static readonly HashSet<string> Close = new(StringComparer.Ordinal) { ")", "]", "}", "|", "‖", "⟩", "〉", "\u232A", "⌋", "⌉" };

    private static string Fence(string c) => c switch
    {
        "{" => @"\{", "}" => @"\}", "⟨" or "〈" or "\u2329" => @"\langle", "⟩" or "〉" or "\u232A" => @"\rangle", "‖" => @"\|", "⌊" => @"\lfloor", "⌋" => @"\rfloor",
        "⌈" => @"\lceil", "⌉" => @"\rceil", "" => ".", _ => c,
    };

    /// <summary>
    /// A formula written as text (EPUB 2's <c>span class="math"</c>: italic letters, sup, sub, Unicode symbols) as LaTeX.
    /// </summary>
    public static string FromText(XElement span)
    {
        string Walk(XElement e) => string.Concat(e.Nodes().Select(n => n switch
        {
            XText t => CharsToLatex(t.Value),
            XElement { Name.LocalName: "sup" } x => "^" + Group(Walk(x)),
            XElement { Name.LocalName: "sub" } x => "_" + Group(Walk(x)),
            XElement x => Walk(x),
            _ => "",
        }));
        return Tidy(Walk(span));
    }

    // ── MathML ─────────────────────────────────────────────────────

    private static string Local(XElement e) => e.Name.LocalName.ToLowerInvariant();

    private static readonly HashSet<string> OutOfScope = new(StringComparer.Ordinal)
    {
        "mstack", "mlongdiv", "msgroup", "msrow", "mscarries", "mscarry", "msline", "mglyph",
        "apply", "ci", "cn", "csymbol", "bind", "bvar", "lambda", "piecewise", "share", "cerror", "cbytes", "cs",
    };

    private static string Mml(XElement el, List<string> unsupported)
    {
        var kids = el.Elements().ToList();
        string K(int i) => i < kids.Count ? Mml(kids[i], unsupported) : "";
        var name = Local(el);
        switch (name)
        {
            case "math" or "mrow" or "mstyle" or "mpadded" or "merror" or "mtd":
                return Row(kids, unsupported);
            case "semantics":
                return kids.Count > 0 ? Mml(kids[0], unsupported) : "";
            case "annotation" or "annotation-xml" or "mphantom" or "none" or "mprescripts":
                return "";
            case "mi": return Identifier(el.Value, (string?)el.Attribute("mathvariant"));
            case "mn": return el.Value.Trim();
            case "mo":
            {
                var t = el.Value.Trim();
                return Functions.Contains(t) ? $"\\{t} " : CharsToLatex(t);
            }
            case "mtext":
            {
                var t = el.Value;
                return t.Trim().Length > 0 ? $"\\text{{{EscapeText(t)}}}" : " ";
            }
            case "ms": return $"\\text{{\"{EscapeText(el.Value)}\"}}";
            case "mspace": return @"\,";
            // A prime is written after its base (r', d_3'): MathML puts ′ in a superscript, and "r^'" or "d_3^'" stopped the
            // PDF ("Missing {", "Double superscript"; the tester's linear-algebra book, 4 Dec 2026).
            case "msup": return Primes(K(1)) is { } p1 ? $"{Group(K(0))}{p1}" : $"{Group(K(0))}^{Group(K(1))}";
            case "msub": return $"{Group(K(0))}_{Group(K(1))}";
            case "msubsup": return Primes(K(2)) is { } p2 ? $"{Group(K(0))}_{Group(K(1))}{p2}" : $"{Group(K(0))}_{Group(K(1))}^{Group(K(2))}";
            case "mfrac":
                return (string?)el.Attribute("linethickness") is "0" or "0px" or "0em"
                    ? $"\\binom{{{K(0)}}}{{{K(1)}}}" : $"\\frac{{{K(0)}}}{{{K(1)}}}";
            case "msqrt": return $"\\sqrt{{{Row(kids, unsupported)}}}";
            case "mroot": return $"\\sqrt[{K(1)}]{{{K(0)}}}";
            case "mover": return Over(kids.ElementAtOrDefault(0), kids.ElementAtOrDefault(1), (string?)el.Attribute("accent") == "true", unsupported);
            case "munder":
            {
                var b = kids.Count > 0 ? kids[0].Value.Trim() : "";
                if (Big.Contains(b) || Functions.Contains(b)) return $"{K(0)}_{Group(K(1))}";
                var u = kids.Count > 1 ? kids[1].Value.Trim() : "";
                if (u is "_" or "\u0332" or "‾" or "¯") return $"\\underline{{{K(0)}}}";
                if (u == "⏟") return $"\\underbrace{{{K(0)}}}";
                return $"\\underset{{{K(1)}}}{{{K(0)}}}";
            }
            case "munderover": return $"{Group(K(0))}_{Group(K(1))}^{Group(K(2))}";
            case "mfenced":
            {
                var open = (string?)el.Attribute("open") ?? "(";
                var close = (string?)el.Attribute("close") ?? ")";
                var sep = ((string?)el.Attribute("separators") ?? ",").Trim();
                return $"\\left{Fence(open)} {string.Join(sep.Length > 0 ? sep[0] + " " : " ", kids.Select(k => Mml(k, unsupported)))} \\right{Fence(close)}";
            }
            case "menclose":
            {
                var notation = (string?)el.Attribute("notation") ?? "longdiv";
                var body = Row(kids, unsupported);
                if (notation.Contains("box") || notation.Contains("roundedbox")) return $"\\boxed{{{body}}}";
                if (notation.Contains("updiagonalstrike") || notation.Contains("downdiagonalstrike")) return $"\\cancel{{{body}}}";
                if (notation.Contains("horizontalstrike")) return $"\\sout{{{body}}}";
                if (notation.Contains("top")) return $"\\overline{{{body}}}";
                if (notation.Contains("bottom")) return $"\\underline{{{body}}}";
                unsupported.Add($"menclose notation=\"{notation}\"");
                return body;
            }
            case "mtable": return Table(el, kids, unsupported);
            case "mtr" or "mlabeledtr": return string.Join(" & ", kids.Where(k => Local(k) == "mtd").Select(k => Mml(k, unsupported)));
            case "mmultiscripts":
            {
                // base, then (sub sup) pairs after it, then mprescripts and the pairs before it.
                var pre = kids.FindIndex(k => Local(k) == "mprescripts");
                var post = (pre < 0 ? kids.Skip(1) : kids.Skip(1).Take(pre - 1)).ToList();
                var prescripts = pre < 0 ? new List<XElement>() : kids.Skip(pre + 1).ToList();
                string Scripts(List<XElement> list)
                {
                    var subs = list.Where((_, i) => i % 2 == 0).Select(k => Mml(k, unsupported)).Where(s => s.Length > 0);
                    var sups = list.Where((_, i) => i % 2 == 1).Select(k => Mml(k, unsupported)).Where(s => s.Length > 0);
                    var s = "";
                    if (subs.Any()) s += "_{" + string.Join(" ", subs) + "}";
                    if (sups.Any()) s += "^{" + string.Join(" ", sups) + "}";
                    return s;
                }
                var before = Scripts(prescripts);
                return (before.Length > 0 ? "{}" + before : "") + Group(K(0)) + Scripts(post);
            }
            case "maction":
                if (kids.Count > 1) unsupported.Add("maction (only its first child is kept)");
                return K(0);
            default:
                if (OutOfScope.Contains(name)) unsupported.Add(name);
                else if (el.Name.Namespace != MathNs && el.Name.Namespace != XNamespace.None) unsupported.Add(el.Name.LocalName);
                return kids.Count > 0 ? Row(kids, unsupported) : CharsToLatex(el.Value);
        }
    }

    private static string EscapeText(string t) =>
        Regex.Replace(t, @"[\\{}$&#%_^~]", m => m.Value switch
        {
            "\\" => @"\textbackslash{}", "^" => @"\textasciicircum{}", "~" => @"\textasciitilde{}", var v => "\\" + v,
        });

    private static string Over(XElement? @base, XElement? top, bool accent, List<string> unsupported)
    {
        var b = @base is null ? "" : Mml(@base, unsupported);
        var t = (top?.Value ?? "").Trim();
        if (Accents.TryGetValue(t, out var name))
            return name == "overline" && !accent && (@base?.Value.Length ?? 0) > 1 ? $"\\overline{{{b}}}"
                 : name == "bar" && (@base?.Value.Length ?? 0) > 1 ? $"\\overline{{{b}}}"
                 : name == "hat" && (@base?.Value.Length ?? 0) > 1 ? $"\\widehat{{{b}}}"
                 : name == "tilde" && (@base?.Value.Length ?? 0) > 1 ? $"\\widetilde{{{b}}}"
                 : $"\\{name}{{{b}}}";
        if (t == "⏞") return $"\\overbrace{{{b}}}";
        if (Big.Contains((@base?.Value ?? "").Trim())) return $"{b}^{Group(top is null ? "" : Mml(top, unsupported))}";
        return $"\\overset{{{(top is null ? "" : Mml(top, unsupported))}}}{{{b}}}";
    }

    private static string Table(XElement el, List<XElement> kids, List<string> unsupported)
    {
        var rows = kids.Where(r => Local(r) is "mtr" or "mlabeledtr")
            .Select(r => r.Elements().Where(c => Local(c) == "mtd").Skip(Local(r) == "mlabeledtr" ? 1 : 0)
                .Select(c => Mml(c, unsupported).Trim()).ToList())
            .ToList();
        var align = ((string?)el.Attribute("columnalign") ?? "").Trim();
        // KaTeX's aligned / align: columns alternate right, left (and its cells start with the = sign).
        var env = Regex.IsMatch(align, @"^right left( right left)*$") ? "aligned"
                : align.StartsWith("left left", StringComparison.Ordinal) && rows.All(r => r.Count == 2) ? "cases-body"
                : "matrix";
        if (env == "aligned")
            return @"\begin{aligned}" + string.Join(@" \\ ", rows.Select(r => string.Join(" & ", r))) + @"\end{aligned}";
        if (env == "cases-body")
            return @"\begin{matrix}" + string.Join(@" \\ ", rows.Select(r => string.Join(" & ", r))) + @"\end{matrix}";
        // amsmath's matrix takes ten columns (MaxMatrixCols): a wider table stopped the PDF with "Extra alignment tab" (the
        // tester's linear-algebra book, 4 Dec 2026). An array as wide as the widest row instead.
        var columns = rows.Count == 0 ? 0 : rows.Max(r => r.Count);
        if (columns > 10)
            return @"\begin{array}{" + new string('c', columns) + "} " + string.Join(@" \\ ", rows.Select(r => string.Join(" & ", r))) + @" \end{array}";
        return @"\begin{matrix} " + string.Join(@" \\ ", rows.Select(r => string.Join(" & ", r))) + @" \end{matrix}";
    }

    private static readonly HashSet<string> Tall = new(StringComparer.Ordinal) { "mfrac", "mtable", "munderover", "msqrt", "mroot" };

    /// <summary>A row; fences around something tall become \left … \right, and a brace opening a two-column table is
    /// <c>cases</c>.</summary>
    private static string Row(List<XElement> kids, List<string> unsupported)
    {
        var parts = kids.Select(k => Mml(k, unsupported)).ToList();
        if (kids.Count >= 2 && Local(kids[0]) == "mo" && kids[0].Value.Trim() == "{" && Local(kids[1]) == "mtable"
            && (kids.Count == 2 || kids.Count == 3 && Local(kids[2]) == "mo" && kids[2].Value.Trim().Length == 0))
        {
            var inner = parts[1].Replace(@"\begin{matrix} ", @"\begin{matrix}").Replace(@" \end{matrix}", @"\end{matrix}");
            return Regex.Replace(inner, @"^\\begin\{matrix\}([\s\S]*)\\end\{matrix\}$", @"\begin{cases}$1\end{cases}");
        }
        if (kids.Count >= 3 && Local(kids[0]) == "mo" && Local(kids[^1]) == "mo")
        {
            var o = kids[0].Value.Trim();
            var c = kids[^1].Value.Trim();
            var tall = kids.Skip(1).Take(kids.Count - 2).Any(x => Tall.Contains(Local(x)) || x.Descendants().Any(d => Tall.Contains(Local(d))));
            var stretchy = (string?)kids[0].Attribute("stretchy") == "true" || (string?)kids[0].Attribute("fence") == "true" && tall;
            if (Open.Contains(o) && Close.Contains(c) && (tall || stretchy))
                return $"\\left{Fence(o)} {string.Concat(parts.Skip(1).Take(parts.Count - 2))} \\right{Fence(c)}";
        }
        return Join(parts);
    }

    /// <summary>
    /// The pieces of a row, a space between a command and a letter that would extend its name (4 Dec 2026, the tester's
    /// linear-algebra book: "B^\ast" then "A" read "B^\astA", "Undefined control sequence").
    /// </summary>
    private static string Join(List<string> parts)
    {
        var sb = new StringBuilder();
        foreach (var p in parts)
        {
            if (sb.Length > 0 && p.Length > 0 && char.IsLetter(p[0]) && Regex.IsMatch(sb.ToString(), @"\\[A-Za-z]+$")) sb.Append(' ');
            sb.Append(p);
        }
        return sb.ToString();
    }

    /// <summary>Tables inside ( ) or [ ] become pmatrix / bmatrix; spaces settle.</summary>
    private static string Tidy(string s)
    {
        s = Regex.Replace(s, @"\\left\( (\\begin\{matrix\}[\s\S]*?\\end\{matrix\}) \\right\)", m => m.Groups[1].Value.Replace("{matrix}", "{pmatrix}"));
        s = Regex.Replace(s, @"\\left\[ (\\begin\{matrix\}[\s\S]*?\\end\{matrix\}) \\right\]", m => m.Groups[1].Value.Replace("{matrix}", "{bmatrix}"));
        s = Regex.Replace(s, @"\\left\| (\\begin\{matrix\}[\s\S]*?\\end\{matrix\}) \\right\|", m => m.Groups[1].Value.Replace("{matrix}", "{vmatrix}"));
        s = Regex.Replace(s, @"[ \t]{2,}", " ");
        // A command's own space before _ ^ } \ is not needed (\alpha _i); spaces typed in \text{if } are kept.
        s = Regex.Replace(s, @"(\\[A-Za-z]+) +(?=[_^}\\])", "$1");
        s = Regex.Replace(s, @"\\(?:begin|end)\{(?:p|b|v)?matrix\} ", m => m.Value.TrimEnd());
        s = Regex.Replace(s, @" \\end\{((?:p|b|v)?matrix)\}", @"\end{$1}");
        return s.Trim();
    }
}
