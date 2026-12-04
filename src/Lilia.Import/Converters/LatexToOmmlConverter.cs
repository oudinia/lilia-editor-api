using System.Text;
using System.Xml.Linq;
using Lilia.Import.Interfaces;

namespace Lilia.Import.Converters;

/// <summary>
/// Converts LaTeX math expressions to OMML (Office Math Markup Language) for DOCX embedding.
/// Structural mirror of OmmlToLatexConverter — handles the same construct set in reverse.
/// Returns the inner &lt;m:oMath&gt; element as an XML string (caller adds oMathPara wrapper for display mode).
/// </summary>
public class LatexToOmmlConverter : ILatexToOmmlConverter
{
    private static readonly XNamespace M = "http://schemas.openxmlformats.org/officeDocument/2006/math";

    // LaTeX command → Unicode char (inverse of OmmlToLatexConverter's tables)
    private static readonly Dictionary<string, string> CommandToChar = new(StringComparer.Ordinal)
    {
        // Greek lowercase
        [@"\alpha"] = "α", [@"\beta"] = "β", [@"\gamma"] = "γ", [@"\delta"] = "δ",
        [@"\epsilon"] = "ε", [@"\zeta"] = "ζ", [@"\eta"] = "η", [@"\theta"] = "θ",
        [@"\iota"] = "ι", [@"\kappa"] = "κ", [@"\lambda"] = "λ", [@"\mu"] = "μ",
        [@"\nu"] = "ν", [@"\xi"] = "ξ", [@"\pi"] = "π", [@"\rho"] = "ρ",
        [@"\sigma"] = "σ", [@"\tau"] = "τ", [@"\upsilon"] = "υ", [@"\phi"] = "φ",
        [@"\chi"] = "χ", [@"\psi"] = "ψ", [@"\omega"] = "ω",
        // Greek uppercase
        [@"\Gamma"] = "Γ", [@"\Delta"] = "Δ", [@"\Theta"] = "Θ", [@"\Lambda"] = "Λ",
        [@"\Xi"] = "Ξ", [@"\Pi"] = "Π", [@"\Sigma"] = "Σ", [@"\Upsilon"] = "Υ",
        [@"\Phi"] = "Φ", [@"\Psi"] = "Ψ", [@"\Omega"] = "Ω",
        [@"\Alpha"] = "Α", [@"\Beta"] = "Β", [@"\Eta"] = "Η", [@"\Iota"] = "Ι",
        [@"\Kappa"] = "Κ", [@"\Mu"] = "Μ", [@"\Nu"] = "Ν", [@"\Rho"] = "Ρ",
        [@"\Tau"] = "Τ", [@"\Chi"] = "Χ",
        // Greek variants
        [@"\varphi"] = "ϕ", [@"\varepsilon"] = "ϵ", [@"\vartheta"] = "ϑ",
        [@"\varrho"] = "ϱ", [@"\varsigma"] = "ς", [@"\varpi"] = "ϖ",
        // Common symbols
        [@"\infty"] = "∞", [@"\partial"] = "∂", [@"\nabla"] = "∇",
        [@"\pm"] = "±", [@"\mp"] = "∓", [@"\times"] = "×", [@"\div"] = "÷",
        [@"\leq"] = "≤", [@"\geq"] = "≥", [@"\neq"] = "≠", [@"\approx"] = "≈",
        [@"\equiv"] = "≡", [@"\in"] = "∈", [@"\notin"] = "∉",
        [@"\subset"] = "⊂", [@"\supset"] = "⊃", [@"\subseteq"] = "⊆", [@"\supseteq"] = "⊇",
        [@"\cup"] = "∪", [@"\cap"] = "∩", [@"\emptyset"] = "∅",
        [@"\forall"] = "∀", [@"\exists"] = "∃", [@"\neg"] = "¬",
        [@"\land"] = "∧", [@"\lor"] = "∨", [@"\oplus"] = "⊕", [@"\otimes"] = "⊗",
        [@"\rightarrow"] = "→", [@"\leftarrow"] = "←", [@"\leftrightarrow"] = "↔",
        [@"\Rightarrow"] = "⇒", [@"\Leftarrow"] = "⇐", [@"\Leftrightarrow"] = "⇔",
        [@"\uparrow"] = "↑", [@"\downarrow"] = "↓",
        [@"\cdot"] = "·", [@"\ldots"] = "…", [@"\cdots"] = "⋯", [@"\vdots"] = "⋮", [@"\ddots"] = "⋱",
        // A task item's box (Markdown "[x]") printed as the word "boxtimes" in Word (launch-bot #201, 18 Nov 2026).
        [@"\boxtimes"] = "⊠", [@"\boxplus"] = "⊞", [@"\boxminus"] = "⊟", [@"\boxdot"] = "⊡", [@"\blacksquare"] = "■",
        [@"\propto"] = "∝", [@"\perp"] = "⊥", [@"\parallel"] = "∥",
        [@"\angle"] = "∠", [@"\circ"] = "∘", [@"\bullet"] = "•",
        [@"\sim"] = "∼", [@"\simeq"] = "≃", [@"\cong"] = "≅",
        [@"\ll"] = "≪", [@"\gg"] = "≫",
        [@"\to"] = "→", [@"\gets"] = "←",
        [@"\le"] = "≤", [@"\ge"] = "≥", [@"\ne"] = "≠",
        [@"\ell"] = "ℓ", [@"\hbar"] = "ℏ",
        [@"\dagger"] = "†", [@"\ddagger"] = "‡",
        [@"\prime"] = "′",
        // MCP-101 (run 3): these came out as their names ("lesssim", "dots").
        [@"\dots"] = "…", [@"\dotsc"] = "…", [@"\dotsb"] = "⋯", [@"\dotsm"] = "⋯", [@"\dotsi"] = "⋯",
        [@"\lesssim"] = "≲", [@"\gtrsim"] = "≳", [@"\leqslant"] = "⩽", [@"\geqslant"] = "⩾",
        [@"\lll"] = "⋘", [@"\ggg"] = "⋙", [@"\prec"] = "≺", [@"\succ"] = "≻", [@"\preceq"] = "⪯", [@"\succeq"] = "⪰",
        [@"\asymp"] = "≍", [@"\doteq"] = "≐", [@"\coloneqq"] = "≔", [@"\triangleq"] = "≜",
        [@"\mid"] = "∣", [@"\nmid"] = "∤", [@"\setminus"] = "∖", [@"\smallsetminus"] = "∖",
        [@"\wedge"] = "∧", [@"\vee"] = "∨", [@"\lnot"] = "¬", [@"\ast"] = "∗", [@"\star"] = "⋆",
        [@"\mapsto"] = "↦", [@"\longmapsto"] = "⟼", [@"\implies"] = "⟹", [@"\impliedby"] = "⟸", [@"\iff"] = "⟺",
        [@"\longrightarrow"] = "⟶", [@"\longleftarrow"] = "⟵", [@"\Longrightarrow"] = "⟹", [@"\Longleftarrow"] = "⟸",
        [@"\hookrightarrow"] = "↪", [@"\rightharpoonup"] = "⇀", [@"\rightleftharpoons"] = "⇌", [@"\leftrightharpoons"] = "⇋",
        [@"\nearrow"] = "↗", [@"\searrow"] = "↘", [@"\Uparrow"] = "⇑", [@"\Downarrow"] = "⇓", [@"\updownarrow"] = "↕",
        [@"\top"] = "⊤", [@"\bot"] = "⊥", [@"\models"] = "⊨", [@"\vdash"] = "⊢", [@"\dashv"] = "⊣",
        [@"\aleph"] = "ℵ", [@"\Re"] = "ℜ", [@"\Im"] = "ℑ", [@"\wp"] = "℘", [@"\imath"] = "ı", [@"\jmath"] = "ȷ",
        [@"\triangle"] = "△", [@"\square"] = "□", [@"\Box"] = "□", [@"\diamond"] = "⋄", [@"\lozenge"] = "◊",
        [@"\sqcup"] = "⊔", [@"\sqcap"] = "⊓", [@"\uplus"] = "⊎", [@"\odot"] = "⊙", [@"\ominus"] = "⊖",
        [@"\subsetneq"] = "⊊", [@"\supsetneq"] = "⊋", [@"\ni"] = "∋", [@"\varnothing"] = "∅",
        [@"\nexists"] = "∄", [@"\therefore"] = "∴", [@"\because"] = "∵", [@"\surd"] = "√", [@"\degree"] = "°",
        [@"\langle"] = "⟨", [@"\rangle"] = "⟩", [@"\lfloor"] = "⌊", [@"\rfloor"] = "⌋", [@"\lceil"] = "⌈", [@"\rceil"] = "⌉",
        [@"\lvert"] = "|", [@"\rvert"] = "|", [@"\vert"] = "|", [@"\lVert"] = "‖", [@"\rVert"] = "‖", [@"\Vert"] = "‖",
        [@"\|"] = "‖", [@"\{"] = "{", [@"\}"] = "}", [@"\#"] = "#", [@"\%"] = "%", [@"\&"] = "&", [@"\_"] = "_", [@"\$"] = "$",
        [@"\colon"] = ":", [@"\backslash"] = "\\", [@"\Upsilon"] = "Υ", [@"\hslash"] = "ℏ", [@"\complement"] = "∁",
        [@"\sharp"] = "♯", [@"\flat"] = "♭", [@"\natural"] = "♮", [@"\checkmark"] = "✓",
    };

    /// <summary>The character a symbol command prints (<c>\varnothing</c> → ∅), for text that can't hold maths.</summary>
    internal static bool TryCommandChar(string command, out string character) =>
        CommandToChar.TryGetValue(command, out character!);

    private static readonly Dictionary<string, string> NaryOps = new(StringComparer.Ordinal)
    {
        [@"\sum"] = "∑", [@"\prod"] = "∏", [@"\int"] = "∫",
        [@"\iint"] = "∬", [@"\iiint"] = "∭", [@"\oint"] = "∮",
        [@"\bigcup"] = "⋃", [@"\bigcap"] = "⋂",
        [@"\bigvee"] = "⋁", [@"\bigwedge"] = "⋀",
    };

    private static readonly HashSet<string> MathFunctions = new(StringComparer.Ordinal)
    {
        "sin", "cos", "tan", "cot", "sec", "csc",
        "sinh", "cosh", "tanh", "coth",
        "arcsin", "arccos", "arctan",
        "log", "ln", "lg", "exp",
        "lim", "limsup", "liminf", "min", "max", "inf", "sup",
        "det", "dim", "ker", "gcd", "deg", "hom",
    };

    /// <inheritdoc />
    public (string Omml, bool Success, string? Error) Convert(string latex)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(latex))
            {
                var empty = new XElement(M + "oMath");
                empty.SetAttributeValue(XNamespace.Xmlns + "m", M.NamespaceName);
                return (empty.ToString(SaveOptions.DisableFormatting), true, null);
            }

            latex = StripOuterDelimiters(latex.Trim());
            var tokens = Tokenize(latex);
            var parser = new OmmlParser(tokens, M, MathFunctions, NaryOps, CommandToChar);
            var elements = parser.ParseMathList();

            var oMath = new XElement(M + "oMath", elements);
            oMath.SetAttributeValue(XNamespace.Xmlns + "m", M.NamespaceName);
            return (oMath.ToString(SaveOptions.DisableFormatting), true, null);
        }
        catch (LatexParseException ex)
        {
            return ("", false, ex.Message);
        }
        catch (Exception ex)
        {
            return ("", false, $"Conversion error: {ex.Message}");
        }
    }

    private static string StripOuterDelimiters(string s)
    {
        if (s.StartsWith(@"\[") && s.EndsWith(@"\]")) return s[2..^2].Trim();
        if (s.StartsWith("$$") && s.EndsWith("$$") && s.Length > 3) return s[2..^2].Trim();
        if (s.StartsWith('$') && s.EndsWith('$') && s.Length > 1) return s[1..^1].Trim();
        return s;
    }

    // ─── Tokenizer ────────────────────────────────────────────────────────────

    internal enum TokKind
    {
        Command, LeftBrace, RightBrace, LeftBracket, RightBracket,
        Caret, Underscore, Ampersand, DoubleBackslash, Char, End
    }

    internal record Token(TokKind Kind, string Value);

    internal static List<Token> Tokenize(string latex)
    {
        var tokens = new List<Token>();
        int i = 0;

        while (i < latex.Length)
        {
            char c = latex[i];
            if (c == '\\')
            {
                if (i + 1 < latex.Length && latex[i + 1] == '\\')
                {
                    tokens.Add(new Token(TokKind.DoubleBackslash, @"\\")); i += 2; continue;
                }
                if (i + 1 < latex.Length && !char.IsLetter(latex[i + 1]))
                {
                    tokens.Add(new Token(TokKind.Command, "\\" + latex[i + 1])); i += 2; continue;
                }
                int start = i++;
                while (i < latex.Length && char.IsLetter(latex[i])) i++;
                var cmd = latex[start..i];
                while (i < latex.Length && latex[i] == ' ') i++;
                tokens.Add(new Token(TokKind.Command, cmd));
                continue;
            }
            switch (c)
            {
                case '{': tokens.Add(new Token(TokKind.LeftBrace, "{")); i++; break;
                case '}': tokens.Add(new Token(TokKind.RightBrace, "}")); i++; break;
                case '[': tokens.Add(new Token(TokKind.LeftBracket, "[")); i++; break;
                case ']': tokens.Add(new Token(TokKind.RightBracket, "]")); i++; break;
                case '^': tokens.Add(new Token(TokKind.Caret, "^")); i++; break;
                case '_': tokens.Add(new Token(TokKind.Underscore, "_")); i++; break;
                case '&': tokens.Add(new Token(TokKind.Ampersand, "&")); i++; break;
                // A comment runs to the end of its line (an escaped \% is a command, above). It was kept (MCP-101).
                case '%':
                    while (i < latex.Length && latex[i] != '\n') i++;
                    break;
                case ' ': case '\t': case '\r': case '\n': i++; break;
                default: tokens.Add(new Token(TokKind.Char, c.ToString())); i++; break;
            }
        }
        tokens.Add(new Token(TokKind.End, ""));
        return tokens;
    }
}

// ─── Parse exception ──────────────────────────────────────────────────────────

file sealed class LatexParseException(string message) : Exception(message);

// ─── Parser ───────────────────────────────────────────────────────────────────

file sealed class OmmlParser
{
    private readonly List<LatexToOmmlConverter.Token> _tokens;
    private int _pos;
    private readonly XNamespace _m;
    private readonly HashSet<string> _mathFunctions;
    private readonly Dictionary<string, string> _naryOps;
    private readonly Dictionary<string, string> _commandToChar;

    private LatexToOmmlConverter.Token Cur => _tokens[_pos];
    private LatexToOmmlConverter.TokKind CurKind => _tokens[_pos].Kind;

    public OmmlParser(
        List<LatexToOmmlConverter.Token> tokens,
        XNamespace m,
        HashSet<string> mathFunctions,
        Dictionary<string, string> naryOps,
        Dictionary<string, string> commandToChar)
    {
        _tokens = tokens; _pos = 0; _m = m;
        _mathFunctions = mathFunctions; _naryOps = naryOps; _commandToChar = commandToChar;
    }

    private LatexToOmmlConverter.Token Consume()
    {
        var t = _tokens[_pos];
        if (t.Kind != LatexToOmmlConverter.TokKind.End) _pos++;
        return t;
    }

    private void Expect(LatexToOmmlConverter.TokKind kind)
    {
        if (CurKind == kind) Consume();
    }

    // ── Top-level list parser ─────────────────────────────────────────────────

    public List<XElement> ParseMathList(LatexToOmmlConverter.TokKind stopAt = LatexToOmmlConverter.TokKind.End)
    {
        var result = new List<XElement>();
        while (CurKind != LatexToOmmlConverter.TokKind.End && CurKind != stopAt)
        {
            if (CurKind == LatexToOmmlConverter.TokKind.Command &&
                Cur.Value is @"\right" or @"\end") break;
            if (CurKind == LatexToOmmlConverter.TokKind.DoubleBackslash) break;

            result.AddRange(ParseAtomWithSubSup());
        }
        return result;
    }

    // Returns 1+ elements: one for simple atoms, multiple for bare groups {a+b} without sub/sup
    private List<XElement> ParseAtomWithSubSup()
    {
        List<XElement> primary;

        if (CurKind == LatexToOmmlConverter.TokKind.LeftBrace)
        {
            Consume(); // {
            primary = ParseMathList(LatexToOmmlConverter.TokKind.RightBrace);
            Expect(LatexToOmmlConverter.TokKind.RightBrace);
        }
        else if (CurKind == LatexToOmmlConverter.TokKind.Char)
        {
            primary = [MakeRun(Consume().Value)];
        }
        else if (CurKind == LatexToOmmlConverter.TokKind.Command)
        {
            var elem = ParseCommand();
            primary = elem != null ? [elem] : [];
        }
        else if (CurKind is LatexToOmmlConverter.TokKind.LeftBracket or LatexToOmmlConverter.TokKind.RightBracket)
        {
            // Brackets in the formula itself ([0, 1], a commutator): they were skipped (MCP-101).
            primary = [MakeRun(Consume().Value)];
        }
        else
        {
            Consume(); // skip unexpected token
            return [];
        }

        if (primary.Count == 0) return [];

        // Gather ^ and _ in any order
        XElement? sub = null, sup = null;
        while (CurKind is LatexToOmmlConverter.TokKind.Caret or LatexToOmmlConverter.TokKind.Underscore)
        {
            if (CurKind == LatexToOmmlConverter.TokKind.Caret && sup == null)
            {
                Consume();
                sup = new XElement(_m + "sup", ParseBraceGroup());
            }
            else if (CurKind == LatexToOmmlConverter.TokKind.Underscore && sub == null)
            {
                Consume();
                sub = new XElement(_m + "sub", ParseBraceGroup());
            }
            else break;
        }

        if (sub == null && sup == null) return primary;

        var e = new XElement(_m + "e", primary);
        if (sub != null && sup != null) return [new XElement(_m + "sSubSup", e, sub, sup)];
        if (sub != null) return [new XElement(_m + "sSub", e, sub)];
        return [new XElement(_m + "sSup", e, sup)];
    }

    // Parse a braced group {..} or single atom
    private List<XElement> ParseBraceGroup()
    {
        if (CurKind == LatexToOmmlConverter.TokKind.LeftBrace)
        {
            Consume();
            var content = ParseMathList(LatexToOmmlConverter.TokKind.RightBrace);
            Expect(LatexToOmmlConverter.TokKind.RightBrace);
            return content;
        }
        if (CurKind == LatexToOmmlConverter.TokKind.Char)
            return [MakeRun(Consume().Value)];
        if (CurKind == LatexToOmmlConverter.TokKind.Command)
        {
            var elem = ParseCommand();
            return elem != null ? [elem] : [];
        }
        return [];
    }

    // ── Command dispatcher ────────────────────────────────────────────────────

    private XElement? ParseCommand()
    {
        var cmd = Consume().Value;
        var name = cmd.Length > 1 ? cmd[1..] : cmd;

        if (_naryOps.TryGetValue(cmd, out var naryChar))
            return ParseNary(naryChar);

        if (_mathFunctions.Contains(name))
            return ParseFunc(name);

        return cmd switch
        {
            @"\frac" or @"\dfrac" or @"\tfrac" or @"\cfrac" => ParseFrac(),
            @"\sfrac"   => ParseFrac(skewed: true),
            @"\sqrt"    => ParseSqrt(),
            @"\left"    => ParseLeftRight(),
            @"\hat"     => ParseAccent("̂"),
            @"\tilde"   => ParseAccent("̃"),
            @"\bar"     => ParseAccent("̄"),
            @"\dot"     => ParseAccent("̇"),
            @"\ddot"    => ParseAccent("̈"),
            @"\vec"     => ParseAccent("⃗"),
            @"\breve"   => ParseAccent("̆"),
            @"\check"   => ParseAccent("̌"),
            @"\acute"   => ParseAccent("́"),
            @"\grave"   => ParseAccent("̀"),
            @"\overline"  => ParseBar("top"),
            @"\underline" => ParseBar("bot"),
            @"\overbrace"  => ParseGroupChr("⏞", "top"),
            @"\underbrace" => ParseGroupChr("⏟", "bot"),
            @"\overset"  => ParseLimUpp(),
            @"\underset" => ParseLimLow(),
            @"\boxed"    => ParseBorderBox(),
            @"\begin"    => ParseBegin(),
            // \operatorname{rad} (a paper's \DeclareMathOperator\rad{rad}, expanded): an upright function name, as \sin is.
            // It printed "operatorname" then "rad" in italics (the tester's retest, 4 Dec 2026).
            @"\operatorname" or @"\operatornamewithlimits" => ParseOperatorName(),
            @"\text" or @"\mathrm" or @"\mathit" or @"\mathbf"
                        or @"\mathsf" or @"\mathtt" or @"\boldsymbol"
                        => ParseTextRun(cmd),
            @"\mathbb"  => ParseStyledLetters(DoubleStruck),
            // Script and Fraktur letters: \mathcal{L} came out as "mathcalL" (MCP-101).
            @"\mathcal" or @"\mathscr" => ParseStyledLetters(Script),
            @"\mathfrak" => ParseStyledLetters(Fraktur),
            // Size commands only size the delimiter after them, which prints on its own ("big" did).
            @"\big" or @"\Big" or @"\bigg" or @"\Bigg" or @"\bigl" or @"\bigr" or @"\Bigl" or @"\Bigr"
                or @"\biggl" or @"\biggr" or @"\Biggl" or @"\Biggr" or @"\bigm" or @"\Bigm" or @"\middle"
                        => null,
            @"\displaystyle" or @"\textstyle" or @"\scriptstyle" or @"\limits" or @"\nolimits" or @"\nonumber"
                or @"\notag" or @"\label" or @"\tag"
                        => cmd is @"\label" or @"\tag" ? ConsumeArg() : null,
            @"\phantom" or @"\hphantom" or @"\vphantom"
                        => ConsumeArg(),
            // Spaces are part of what the formula says: "m\,s^{-2}" without its thin space read "ms⁻²",
            // milliseconds (MCP-118). Each becomes the Unicode space of its width; \! (negative) stays nothing.
            @"\,"      => MakeRun("\u2009"),
            @"\:" or @"\>" => MakeRun("\u2005"),
            @"\;"      => MakeRun("\u2004"),
            @"\quad"   => MakeRun("\u2003"),
            @"\qquad"  => MakeRun("\u2003\u2003"),
            @"\space"  => MakeRun("\u00A0"),
            @"\!"      => null,
            @"\not"     => ParseNot(),
            _ => _commandToChar.TryGetValue(cmd, out var ch) ? MakeRun(ch) : MakeRun(name)
        };
    }

    // ── Fraction ──────────────────────────────────────────────────────────────

    private XElement ParseFrac(bool skewed = false)
    {
        var num = new XElement(_m + "num", ParseBraceGroup());
        var den = new XElement(_m + "den", ParseBraceGroup());
        if (skewed)
        {
            var fPr = new XElement(_m + "fPr",
                new XElement(_m + "type", new XAttribute(_m + "val", "skw")));
            return new XElement(_m + "f", fPr, num, den);
        }
        return new XElement(_m + "f", num, den);
    }

    // ── Radical ───────────────────────────────────────────────────────────────

    private XElement ParseSqrt()
    {
        List<XElement>? degContent = null;
        if (CurKind == LatexToOmmlConverter.TokKind.LeftBracket)
        {
            Consume();
            degContent = ParseMathList(LatexToOmmlConverter.TokKind.RightBracket);
            Expect(LatexToOmmlConverter.TokKind.RightBracket);
        }

        var eContent = ParseBraceGroup();
        var radPr = new XElement(_m + "radPr");
        if (degContent == null)
            radPr.Add(new XElement(_m + "degHide", new XAttribute(_m + "val", "1")));

        var deg = degContent != null
            ? new XElement(_m + "deg", degContent)
            : new XElement(_m + "deg");

        return new XElement(_m + "rad", radPr, deg, new XElement(_m + "e", eContent));
    }

    // ── N-ary operators ───────────────────────────────────────────────────────

    private XElement ParseNary(string naryChar)
    {
        var naryPr = new XElement(_m + "naryPr",
            new XElement(_m + "chr", new XAttribute(_m + "val", naryChar)));

        XElement? sub = null, sup = null;
        while (CurKind is LatexToOmmlConverter.TokKind.Underscore or LatexToOmmlConverter.TokKind.Caret)
        {
            if (CurKind == LatexToOmmlConverter.TokKind.Underscore && sub == null)
            { Consume(); sub = new XElement(_m + "sub", ParseBraceGroup()); }
            else if (CurKind == LatexToOmmlConverter.TokKind.Caret && sup == null)
            { Consume(); sup = new XElement(_m + "sup", ParseBraceGroup()); }
            else break;
        }

        // A limit the formula doesn't give is declared hidden: an empty one is a placeholder box in Word (MCP-118).
        if (sub == null) naryPr.Add(new XElement(_m + "subHide", new XAttribute(_m + "val", "1")));
        if (sup == null) naryPr.Add(new XElement(_m + "supHide", new XAttribute(_m + "val", "1")));
        var eElems = ParseAtomWithSubSup(); // integrand/summand: next atom only
        return new XElement(_m + "nary",
            naryPr,
            sub ?? new XElement(_m + "sub"),
            sup ?? new XElement(_m + "sup"),
            new XElement(_m + "e", eElems));
    }

    // ── \left ... \right ──────────────────────────────────────────────────────

    private XElement ParseLeftRight()
    {
        var leftStr = ConsumeDelimToken();
        var content = ParseMathList();

        if (CurKind == LatexToOmmlConverter.TokKind.Command && Cur.Value == @"\right")
            Consume();
        var rightStr = ConsumeDelimToken();

        var dPr = new XElement(_m + "dPr",
            new XElement(_m + "begChr", new XAttribute(_m + "val", DelimChar(leftStr, true))),
            new XElement(_m + "endChr", new XAttribute(_m + "val", DelimChar(rightStr, false))));

        return new XElement(_m + "d", dPr, new XElement(_m + "e", content));
    }

    private string ConsumeDelimToken()
    {
        if (CurKind == LatexToOmmlConverter.TokKind.Char) return Consume().Value;
        if (CurKind == LatexToOmmlConverter.TokKind.Command) return Consume().Value;
        if (CurKind == LatexToOmmlConverter.TokKind.LeftBracket) { Consume(); return "["; }
        if (CurKind == LatexToOmmlConverter.TokKind.RightBracket) { Consume(); return "]"; }
        if (CurKind == LatexToOmmlConverter.TokKind.LeftBrace) { Consume(); return @"\{"; }
        if (CurKind == LatexToOmmlConverter.TokKind.RightBrace) { Consume(); return @"\}"; }
        return ".";
    }

    private static string DelimChar(string s, bool isLeft) => s switch
    {
        "(" or ")" or "|" => s,
        "[" => "[", "]" => "]",
        @"\{" or "{" => "{", @"\}" or "}" => "}",
        @"\|" or "‖" => "‖",
        @"\lfloor" => "⌊", @"\rfloor" => "⌋",
        @"\lceil"  => "⌈", @"\rceil"  => "⌉",
        @"\langle" => "⟨", @"\rangle" => "⟩",
        "." or @"\." => "",
        _ => isLeft ? "(" : ")"
    };

    // ── Accents ───────────────────────────────────────────────────────────────

    private XElement ParseAccent(string chr)
    {
        var accPr = new XElement(_m + "accPr",
            new XElement(_m + "chr", new XAttribute(_m + "val", chr)));
        return new XElement(_m + "acc", accPr, new XElement(_m + "e", ParseBraceGroup()));
    }

    // ── Bar (overline / underline) ────────────────────────────────────────────

    private XElement ParseBar(string pos)
    {
        var barPr = new XElement(_m + "barPr",
            new XElement(_m + "pos", new XAttribute(_m + "val", pos)));
        return new XElement(_m + "bar", barPr, new XElement(_m + "e", ParseBraceGroup()));
    }

    // ── Group characters (overbrace / underbrace) ─────────────────────────────

    private XElement ParseGroupChr(string chr, string pos)
    {
        var pr = new XElement(_m + "groupChrPr",
            new XElement(_m + "chr", new XAttribute(_m + "val", chr)),
            new XElement(_m + "pos", new XAttribute(_m + "val", pos)));
        return new XElement(_m + "groupChr", pr, new XElement(_m + "e", ParseBraceGroup()));
    }

    // ── \overset / \underset ─────────────────────────────────────────────────

    private XElement ParseLimUpp()
    {
        var lim = new XElement(_m + "lim", ParseBraceGroup());
        var e   = new XElement(_m + "e",   ParseBraceGroup());
        return new XElement(_m + "limUpp", e, lim);
    }

    private XElement ParseLimLow()
    {
        var lim = new XElement(_m + "lim", ParseBraceGroup());
        var e   = new XElement(_m + "e",   ParseBraceGroup());
        return new XElement(_m + "limLow", e, lim);
    }

    // ── \boxed ───────────────────────────────────────────────────────────────

    private XElement ParseBorderBox() =>
        new(_m + "borderBox", new XElement(_m + "e", ParseBraceGroup()));

    // ── Math functions (sin, cos, lim, …) ────────────────────────────────────

    // Functions whose subscript sits under the name: \lim_{x \to 0}.
    private static readonly HashSet<string> LimitFunctions = new(StringComparer.Ordinal)
        { "lim", "limsup", "liminf", "min", "max", "inf", "sup", "det", "gcd" };

    // What can't start a function's argument: \sin = 1, \sin, x.
    private const string NotAnArgument = "+-=<>,;:.!|)]";

    /// <summary>
    /// A function and its argument (MCP-118): \sin x wrote the name with an empty argument, a placeholder
    /// box in Word, and x after it. The argument is the next atom (a parenthesised group whole); a limit or
    /// power goes on the name (\lim_{x\to0}, \sin^2 x). With no argument, the name is an upright run.
    /// </summary>
    private XElement ParseFunc(string name)
    {
        XElement nameRun = new XElement(_m + "r",
            new XElement(_m + "rPr", new XElement(_m + "sty", new XAttribute(_m + "val", "p"))),
            new XElement(_m + "t", name));
        XElement fNameContent = nameRun;
        XElement? sub = null, sup = null;
        while (CurKind is LatexToOmmlConverter.TokKind.Underscore or LatexToOmmlConverter.TokKind.Caret)
        {
            if (CurKind == LatexToOmmlConverter.TokKind.Underscore && sub == null) { Consume(); sub = new XElement(_m + "sub", ParseBraceGroup()); }
            else if (CurKind == LatexToOmmlConverter.TokKind.Caret && sup == null) { Consume(); sup = new XElement(_m + "sup", ParseBraceGroup()); }
            else break;
        }
        if (sub != null && sup == null && LimitFunctions.Contains(name))
            fNameContent = new XElement(_m + "limLow", new XElement(_m + "e", nameRun), new XElement(_m + "lim", sub.Nodes()));
        else if (sub != null && sup != null)
            fNameContent = new XElement(_m + "sSubSup", new XElement(_m + "e", nameRun), sub, sup);
        else if (sub != null)
            fNameContent = new XElement(_m + "sSub", new XElement(_m + "e", nameRun), sub);
        else if (sup != null)
            fNameContent = new XElement(_m + "sSup", new XElement(_m + "e", nameRun), sup);

        var arg = new List<XElement>();
        if (CurKind == LatexToOmmlConverter.TokKind.Char && Cur.Value == "(")
        {
            // A parenthesised argument, whole: \sin(x + y).
            var depth = 0;
            while (CurKind != LatexToOmmlConverter.TokKind.End)
            {
                if (CurKind == LatexToOmmlConverter.TokKind.Char && Cur.Value == "(") depth++;
                var closes = CurKind == LatexToOmmlConverter.TokKind.Char && Cur.Value == ")";
                arg.AddRange(ParseAtomWithSubSup());
                if (closes && --depth == 0) break;
            }
        }
        else if (CurKind is LatexToOmmlConverter.TokKind.LeftBrace or LatexToOmmlConverter.TokKind.Command
                 || (CurKind == LatexToOmmlConverter.TokKind.Char && !NotAnArgument.Contains(Cur.Value)))
        {
            if (!(CurKind == LatexToOmmlConverter.TokKind.Command && Cur.Value is @"\right" or @"\end"))
                arg.AddRange(ParseAtomWithSubSup());
        }

        if (arg.Count == 0) return fNameContent;
        return new XElement(_m + "func", new XElement(_m + "funcPr"), new XElement(_m + "fName", fNameContent),
            new XElement(_m + "e", arg));
    }

    /// <summary>\operatorname{name} (and \operatorname*{name}): the name as a function, upright, with its limits and argument.</summary>
    private XElement? ParseOperatorName()
    {
        if (CurKind == LatexToOmmlConverter.TokKind.Char && Cur.Value == "*") Consume();
        if (CurKind != LatexToOmmlConverter.TokKind.LeftBrace) return null;
        Consume(); // {
        var sb = new StringBuilder();
        var depth = 1;
        while (CurKind != LatexToOmmlConverter.TokKind.End && depth > 0)
        {
            if (CurKind == LatexToOmmlConverter.TokKind.LeftBrace) { depth++; Consume(); }
            else if (CurKind == LatexToOmmlConverter.TokKind.RightBrace) { depth--; Consume(); }
            else
            {
                var v = Consume().Value;
                // \, in "arc\,cos" is a thin space; another command keeps its name's character or nothing.
                sb.Append(v.StartsWith('\\') ? (v is @"\," or @"\;" or @"\:" or @"\ " ? "\u2009" : _commandToChar.TryGetValue(v, out var c) ? c : "") : v);
            }
        }
        return ParseFunc(sb.ToString());
    }

    // ── Text runs (\text, \mathrm, …) ────────────────────────────────────────

    private XElement ParseTextRun(string cmd)
    {
        // Collect raw text from braced argument
        if (CurKind != LatexToOmmlConverter.TokKind.LeftBrace)
        {
            var ch = CurKind == LatexToOmmlConverter.TokKind.Char ? Consume().Value : "?";
            return MakeRun(ch);
        }
        // \mathrm{m\,s^{-2}} is maths set upright, not text: it printed "m\,s^{-2}" (MCP-100).
        if (cmd != @"\text" && HoldsMaths())
        {
            Consume(); // {
            var inner = ParseMathList(LatexToOmmlConverter.TokKind.RightBrace);
            Expect(LatexToOmmlConverter.TokKind.RightBrace);
            var style = cmd switch { @"\mathbf" or @"\boldsymbol" => "b", @"\mathit" => "i", _ => "p" };
            var box = new XElement(_m + "box", new XElement(_m + "e", inner));
            foreach (var r in box.Descendants(_m + "r"))
            {
                var props = r.Element(_m + "rPr");
                if (props is null) { props = new XElement(_m + "rPr"); r.AddFirst(props); }
                props.Elements(_m + "sty").Remove();
                props.Add(new XElement(_m + "sty", new XAttribute(_m + "val", style)));
            }
            return box;
        }
        Consume(); // {
        var sb = new StringBuilder();
        int depth = 1;
        while (CurKind != LatexToOmmlConverter.TokKind.End && depth > 0)
        {
            if (CurKind == LatexToOmmlConverter.TokKind.LeftBrace)  { depth++; sb.Append('{'); Consume(); }
            else if (CurKind == LatexToOmmlConverter.TokKind.RightBrace) { depth--; if (depth > 0) sb.Append('}'); Consume(); }
            else sb.Append(Consume().Value);
        }

        var sty = cmd switch
        {
            @"\mathbf" or @"\boldsymbol" => "b",
            @"\mathit" => "i",
            _ => "r"  // roman (upright)
        };
        var rPr = new XElement(_m + "rPr",
            new XElement(_m + "sty", new XAttribute(_m + "val", sty)));
        return new XElement(_m + "r", rPr, new XElement(_m + "t", sb.ToString()));
    }

    /// <summary>Whether the braced argument at the cursor holds maths (^, _, a command) rather than text.</summary>
    private bool HoldsMaths()
    {
        var depth = 0;
        for (var k = _pos; k < _tokens.Count; k++)
        {
            var t = _tokens[k];
            if (t.Kind == LatexToOmmlConverter.TokKind.LeftBrace) depth++;
            else if (t.Kind == LatexToOmmlConverter.TokKind.RightBrace && --depth == 0) return false;
            else if (depth >= 1 && t.Kind is LatexToOmmlConverter.TokKind.Caret or LatexToOmmlConverter.TokKind.Underscore
                or LatexToOmmlConverter.TokKind.Command) return true;
            else if (t.Kind == LatexToOmmlConverter.TokKind.End) return false;
        }
        return false;
    }

    // Letters as Unicode's mathematical alphabets: the gaps in each block are older characters.
    private static string DoubleStruck(char c) => c switch
    {
        'C' => "ℂ", 'H' => "ℍ", 'N' => "ℕ", 'P' => "ℙ", 'Q' => "ℚ", 'R' => "ℝ", 'Z' => "ℤ",
        >= 'A' and <= 'Z' => char.ConvertFromUtf32(0x1D538 + c - 'A'),
        >= 'a' and <= 'z' => char.ConvertFromUtf32(0x1D552 + c - 'a'),
        >= '0' and <= '9' => char.ConvertFromUtf32(0x1D7D8 + c - '0'),
        _ => c.ToString(),
    };
    private static string Script(char c) => c switch
    {
        'B' => "ℬ", 'E' => "ℰ", 'F' => "ℱ", 'H' => "ℋ", 'I' => "ℐ", 'L' => "ℒ", 'M' => "ℳ", 'R' => "ℛ",
        'e' => "ℯ", 'g' => "ℊ", 'o' => "ℴ",
        >= 'A' and <= 'Z' => char.ConvertFromUtf32(0x1D49C + c - 'A'),
        >= 'a' and <= 'z' => char.ConvertFromUtf32(0x1D4B6 + c - 'a'),
        _ => c.ToString(),
    };
    private static string Fraktur(char c) => c switch
    {
        'C' => "ℭ", 'H' => "ℌ", 'I' => "ℑ", 'R' => "ℜ", 'Z' => "ℨ",
        >= 'A' and <= 'Z' => char.ConvertFromUtf32(0x1D504 + c - 'A'),
        >= 'a' and <= 'z' => char.ConvertFromUtf32(0x1D51E + c - 'a'),
        _ => c.ToString(),
    };

    /// <summary>\mathbb{T}, \mathcal{L}, \mathfrak{g}: each letter in its alphabet (\mathbb knew eight letters).</summary>
    private XElement ParseStyledLetters(Func<char, string> map)
    {
        if (CurKind == LatexToOmmlConverter.TokKind.Char)
            return MakeRun(string.Concat(Consume().Value.Select(map)));
        if (CurKind != LatexToOmmlConverter.TokKind.LeftBrace) return MakeRun("?");
        Consume();
        var sb = new StringBuilder();
        while (CurKind is not (LatexToOmmlConverter.TokKind.RightBrace or LatexToOmmlConverter.TokKind.End))
        {
            var t = Consume();
            sb.Append(t.Kind == LatexToOmmlConverter.TokKind.Char ? string.Concat(t.Value.Select(map)) : t.Value);
        }
        Expect(LatexToOmmlConverter.TokKind.RightBrace);
        return MakeRun(sb.ToString());
    }

    // ── \mathbb ───────────────────────────────────────────────────────────────

    private XElement ParseMathBb()
    {
        if (CurKind != LatexToOmmlConverter.TokKind.LeftBrace) return MakeRun("?");
        Consume();
        if (CurKind != LatexToOmmlConverter.TokKind.Char) { ConsumeToClose(); return MakeRun("?"); }
        var letter = Consume().Value;
        Expect(LatexToOmmlConverter.TokKind.RightBrace);
        var ch = letter switch
        {
            "N" => "ℕ", "Z" => "ℤ", "Q" => "ℚ", "R" => "ℝ",
            "C" => "ℂ", "H" => "ℍ", "F" => "𝔽", "k" => "𝕜",
            _ => letter
        };
        return MakeRun(ch);
    }

    // ── \not ─────────────────────────────────────────────────────────────────

    private XElement ParseNot()
    {
        // \not\in → ∉, otherwise best-effort
        if (CurKind == LatexToOmmlConverter.TokKind.Command)
        {
            var next = Cur.Value;
            Consume();
            return next switch
            {
                @"\in"  => MakeRun("∉"),
                @"\subset" => MakeRun("⊄"),
                @"\subseteq" => MakeRun("⊈"),
                @"\equiv" => MakeRun("≢"),
                _ => MakeRun("̸")
            };
        }
        return MakeRun("̸");
    }

    // ── \begin{env} ───────────────────────────────────────────────────────────

    private XElement ParseBegin()
    {
        Expect(LatexToOmmlConverter.TokKind.LeftBrace);
        var env = new StringBuilder();
        while (CurKind != LatexToOmmlConverter.TokKind.RightBrace &&
               CurKind != LatexToOmmlConverter.TokKind.End)
            env.Append(Consume().Value);
        Expect(LatexToOmmlConverter.TokKind.RightBrace);

        // Case matters: Vmatrix (‖ ‖) and Bmatrix ({ }) are not vmatrix and bmatrix. This switch read the
        // name lower-cased, so a ‖ matrix came out with single bars and a { } one with square brackets;
        // cases took a closing brace too (8 Nov 2026, the launch bot's issue 44).
        return env.ToString() switch
        {
            "matrix"  => ParseMatrix(""),
            "pmatrix" or "pmatrix*" => ParseMatrix("pmatrix"),
            "bmatrix" or "bmatrix*" => ParseMatrix("bmatrix"),
            "vmatrix" or "vmatrix*" => ParseMatrix("vmatrix"),
            "Vmatrix" or "Vmatrix*" => ParseMatrix("Vmatrix"),
            "Bmatrix" or "Bmatrix*" => ParseMatrix("Bmatrix"),
            "cases" or "dcases" => ParseMatrix("cases"),
            "aligned" or "align" or "align*" or "aligned*" or "split" => ParseAligned(),
            _ => ParseMatrix("")
        };
    }

    private XElement ParseMatrix(string variant)
    {
        var (beg, end) = variant switch
        {
            "pmatrix" => ("(", ")"),
            "bmatrix" => ("[", "]"),
            "Bmatrix" => ("{", "}"),
            "vmatrix" => ("|", "|"),
            "Vmatrix" => ("‖", "‖"),
            // A left brace and no right one: how Word itself writes cases.
            "cases" => ("{", ""),
            _ => ("", "")
        };

        var rows = new List<List<List<XElement>>>();
        var curRow = new List<List<XElement>>();
        var curCell = new List<XElement>();

        while (CurKind != LatexToOmmlConverter.TokKind.End)
        {
            if (CurKind == LatexToOmmlConverter.TokKind.Command && Cur.Value == @"\end")
            {
                Consume();
                Expect(LatexToOmmlConverter.TokKind.LeftBrace);
                ConsumeToClose();
                break;
            }
            if (CurKind == LatexToOmmlConverter.TokKind.DoubleBackslash)
            {
                Consume();
                curRow.Add(curCell);
                rows.Add(curRow);
                curRow = []; curCell = [];
                continue;
            }
            if (CurKind == LatexToOmmlConverter.TokKind.Ampersand)
            {
                Consume();
                curRow.Add(curCell);
                curCell = [];
                continue;
            }
            curCell.AddRange(ParseAtomWithSubSup());
        }
        curRow.Add(curCell);
        if (curRow.Any(c => c.Count > 0)) rows.Add(curRow);

        var mEl = new XElement(_m + "m");
        foreach (var row in rows)
        {
            var mr = new XElement(_m + "mr");
            foreach (var cell in row)
                mr.Add(new XElement(_m + "e", cell));
            mEl.Add(mr);
        }

        if (string.IsNullOrEmpty(beg)) return mEl;

        var dPr = new XElement(_m + "dPr",
            new XElement(_m + "begChr", new XAttribute(_m + "val", beg)),
            new XElement(_m + "endChr", new XAttribute(_m + "val", end)));
        return new XElement(_m + "d", dPr, new XElement(_m + "e", mEl));
    }

    private XElement ParseAligned()
    {
        var equations = new List<List<XElement>>();
        var cur = new List<XElement>();
        // An alignment tab marks the next run as the row's alignment point (m:aln), so Word lines the rows up at it
        // (MCP-94: each row was centred, "=d" under "a=b+c" rather than under its "=").
        var alignNext = false;

        while (CurKind != LatexToOmmlConverter.TokKind.End)
        {
            if (CurKind == LatexToOmmlConverter.TokKind.Command && Cur.Value == @"\end")
            {
                Consume();
                Expect(LatexToOmmlConverter.TokKind.LeftBrace);
                ConsumeToClose();
                break;
            }
            if (CurKind == LatexToOmmlConverter.TokKind.DoubleBackslash)
            {
                Consume(); equations.Add(cur); cur = []; alignNext = false; continue;
            }
            if (CurKind == LatexToOmmlConverter.TokKind.Ampersand)
            {
                // Word takes one alignment point per row: the first tab.
                Consume(); alignNext = !cur.Any(e => e.DescendantsAndSelf(_m + "aln").Any()); continue;
            }
            var atoms = ParseAtomWithSubSup();
            if (alignNext && atoms.SelectMany(a => a.DescendantsAndSelf(_m + "r")).FirstOrDefault() is { } run)
            {
                MarkAlignment(run);
                alignNext = false;
            }
            cur.AddRange(atoms);
        }
        equations.Add(cur);

        var eqArr = new XElement(_m + "eqArr");
        foreach (var eq in equations)
            eqArr.Add(new XElement(_m + "e", eq));
        return eqArr;
    }

    // ── Helpers ───────────────────────────────────────────────────────────────

    private XElement? ConsumeArg()
    {
        ParseBraceGroup();
        return null;
    }

    private void ConsumeToClose()
    {
        while (CurKind != LatexToOmmlConverter.TokKind.RightBrace &&
               CurKind != LatexToOmmlConverter.TokKind.End)
            Consume();
        Expect(LatexToOmmlConverter.TokKind.RightBrace);
    }

    /// <summary>Makes a run its equation array row's alignment point: m:aln, last in the run's math properties.</summary>
    private void MarkAlignment(XElement run)
    {
        var rPr = run.Element(_m + "rPr");
        if (rPr is null) { rPr = new XElement(_m + "rPr"); run.AddFirst(rPr); }
        rPr.Add(new XElement(_m + "aln"));
    }

    private XElement MakeRun(string text) =>
        new(_m + "r", new XElement(_m + "t", text));
}
