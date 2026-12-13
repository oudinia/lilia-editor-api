using System.Text;
using System.Text.RegularExpressions;
using Lilia.Core.Entities.Epub;
using Lilia.Engines;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>A piece of prose, read from a block's text: what the inline mappings turn into XHTML.</summary>
public abstract record EpubV2InlineNode;
public sealed record EpubV2InlineText(string Text) : EpubV2InlineNode;
/// <summary>A mark whose element comes from its <c>epub_inline_mappings</c> row (bold, italic, code…).</summary>
public sealed record EpubV2InlineMark(string MarkKey, IReadOnlyList<EpubV2InlineNode> Children) : EpubV2InlineNode;
public sealed record EpubV2InlineMath(string Tex, bool Display) : EpubV2InlineNode;
public sealed record EpubV2InlineLink(string Url, IReadOnlyList<EpubV2InlineNode> Children) : EpubV2InlineNode;
public sealed record EpubV2InlineCite(IReadOnlyList<string> Keys) : EpubV2InlineNode;
/// <summary>A cross-reference: <c>@ref{k}</c>, <c>\ref{k}</c>, <c>\eqref{k}</c> or <c>Kind~(k)</c> (then <see cref="Kind"/> is the word).</summary>
public sealed record EpubV2InlineXref(string Key, string Form, string? Kind) : EpubV2InlineNode;
public sealed record EpubV2InlineNote(IReadOnlyList<EpubV2InlineNode> Children) : EpubV2InlineNode;
public sealed record EpubV2InlineBreak : EpubV2InlineNode;
/// <summary>A display environment written in text (<c>\begin{gather}…\end{gather}</c> in a lemma): displayed and numbered
/// as LaTeX does (4 Dec 2026; before, its command was dropped and its LaTeX printed as text).</summary>
public sealed record EpubV2InlineDisplay(EpubV2Display Display) : EpubV2InlineNode;
/// <summary>A picture placed in text (<c>\includegraphics</c>, a preamble macro that places one, or what an import left of
/// one): the document's image when it has it, else a placeholder naming it (4 Dec 2026). <see cref="Number"/>: the figure
/// number it carried, if any.</summary>
public sealed record EpubV2InlineGraphic(string File, string? Number) : EpubV2InlineNode;
/// <summary>A <c>\label</c> in text (a page label, <c>\Pagelabel{x}</c>): a link target, printing nothing (4 Dec 2026).</summary>
public sealed record EpubV2InlineAnchor(string Key) : EpubV2InlineNode;

/// <summary>
/// Lilia's inline prose (the LML marks and the LaTeX commands authors type) read into <see cref="EpubV2InlineNode"/>s.
///
/// <para>The delimited marks (<c>**bold**</c>, <c>`code`</c>, <c>==highlight==</c>…) come from the catalog: each
/// <c>inline-mark</c> row's <c>lml_syntax</c> names its delimiters around "text" (or "code", which is read literally).
/// A new delimited mark is a new row. Maths, links, citations, references and notes are read by their own handlers
/// (the rows name them: <c>inline-math</c>, <c>link</c>, <c>citation</c>, <c>cross-reference</c>, <c>noteref</c>), and
/// the LaTeX spellings of the marks (<c>\textbf</c>, <c>\emph</c>) are aliases of the same mark keys.</para>
/// </summary>
public sealed class EpubV2InlineParser
{
    private sealed record EpubV2Delim(string Open, string Close, string Key, bool Literal);

    private static readonly Dictionary<string, string> LatexMarks = new(StringComparer.Ordinal)
    {
        ["textbf"] = "bold", ["bf"] = "bold", ["mathbf"] = "bold",
        ["emph"] = "italic", ["textit"] = "italic", ["textsl"] = "italic", ["it"] = "italic",
        ["underline"] = "underline", ["uline"] = "underline", ["textsc"] = "smallcaps", ["scshape"] = "smallcaps",
        ["sout"] = "strike", ["st"] = "strike",
        ["texttt"] = "code",
        ["textsuperscript"] = "superscript", ["textsubscript"] = "subscript",
        ["hl"] = "highlight",
    };

    private static readonly Dictionary<string, string> Words = new(StringComparer.Ordinal)
    {
        ["ldots"] = "…", ["dots"] = "…", ["textendash"] = "–", ["textemdash"] = "—", ["LaTeX"] = "LaTeX", ["TeX"] = "TeX",
        ["quad"] = "\u2003", ["qquad"] = "\u2003\u2003", ["noindent"] = "", ["centering"] = "", ["par"] = " ",
        ["S"] = "§", ["copyright"] = "©", ["textdegree"] = "°", ["textbackslash"] = "\\", ["textasciitilde"] = "~",
        ["textbar"] = "|", ["textless"] = "<", ["textgreater"] = ">", ["nobreakspace"] = "\u00A0", ["slash"] = "/",
        ["today"] = "", ["maketitle"] = "", ["protect"] = "", ["hfill"] = " ", ["smallskip"] = "", ["medskip"] = "", ["bigskip"] = "",
        ["textcelsius"] = "°C", ["textmu"] = "µ", ["texttimes"] = "×", ["textdiv"] = "÷", ["textpm"] = "±", ["textminus"] = "−",
        ["textperthousand"] = "‰", ["textellipsis"] = "…", ["textregistered"] = "®", ["texttrademark"] = "™", ["textcopyright"] = "©",
        ["textsection"] = "§", ["textparagraph"] = "¶", ["P"] = "¶", ["textdagger"] = "†", ["dag"] = "†", ["textdaggerdbl"] = "‡",
        ["ddag"] = "‡", ["textbullet"] = "•", ["textohm"] = "Ω",
        // A bibliography's block separator (thebibliography, BibTeX's .bbl): a space between the parts of a reference
        // (12 Dec 2026, the tester's science EPUB: "Einstein. newblock Über…").
        ["newblock"] = " ",
        // The letters LaTeX writes as commands (Stra\ss e, {\o}, \ae): BibTeX fields and imported references hold them.
        ["ss"] = "ß", ["o"] = "ø", ["O"] = "Ø", ["aa"] = "å", ["AA"] = "Å", ["ae"] = "æ", ["AE"] = "Æ",
        ["oe"] = "œ", ["OE"] = "Œ", ["l"] = "ł", ["L"] = "Ł", ["i"] = "ı", ["j"] = "ȷ",
    };

    /// <summary>
    /// LaTeX's accents (12 Dec 2026, the tester's science EPUB: <c>{\"U}ber</c> read <c>"Uber</c>): the symbol ones
    /// (<c>\' \` \^ \" \~ \= \.</c>) and the one-letter ones (<c>\c{c}</c>, <c>\v{s}</c>…), as combining marks.
    /// </summary>
    private static readonly Dictionary<char, string> AccentMarks = new()
    {
        ['\''] = "\u0301", ['`'] = "\u0300", ['^'] = "\u0302", ['"'] = "\u0308", ['~'] = "\u0303", ['='] = "\u0304", ['.'] = "\u0307",
        ['u'] = "\u0306", ['v'] = "\u030C", ['H'] = "\u030B", ['c'] = "\u0327", ['k'] = "\u0328", ['r'] = "\u030A",
        ['d'] = "\u0323", ['b'] = "\u0331",
    };

    /// <summary>
    /// The words that print a symbol: as in TeX, the spaces after one are swallowed, so "20\,\textdegree C" reads
    /// "20 °C", not "20 ° C" (3 Dec 2026, the tester's table note). \LaTeX, \TeX and the spacing words keep the
    /// space after them as before.
    /// </summary>
    private static readonly HashSet<string> SymbolWords = new(StringComparer.Ordinal)
    {
        "ldots", "dots", "textendash", "textemdash", "S", "copyright", "textdegree", "textbackslash", "textasciitilde", "textbar",
        "textless", "textgreater", "slash", "textcelsius", "textmu", "texttimes", "textdiv", "textpm", "textminus",
        "textperthousand", "textellipsis", "textregistered", "texttrademark", "textcopyright", "textsection", "textparagraph",
        "P", "textdagger", "dag", "textdaggerdbl", "ddag", "textbullet", "textohm",
        "newblock", "ss", "o", "O", "aa", "AA", "ae", "AE", "oe", "OE", "l", "L", "i", "j",
    };

    /// <summary>Between the two keys of a range reference (<see cref="EpubV2InlineXref"/> of form "range").</summary>
    public const char RangeSeparator = '\u001E';

    private static readonly HashSet<string> RefForms = new(StringComparer.Ordinal) { "ref", "cref", "Cref", "autoref", "nameref", "pageref", "vref" };
    private static readonly Regex CiteCommand = new(@"^(?:no)?cite[a-zA-Z]*$|^(?:paren|text|auto|foot)cite$", RegexOptions.Compiled);

    private readonly List<EpubV2Delim> _delims;
    private readonly EpubV2PreambleMacros _macros;

    /// <summary>The layout and page commands that print nothing a reader reads (4 Dec 2026, the reader check: a Gutenberg
    /// book showed "12pt", "Front MatterFront Matter", "BoilerplateBoilerplate", page labels). Their arguments go too.</summary>
    private static readonly HashSet<string> Silent = new(StringComparer.Ordinal)
    {
        "label", "index", "vspace", "hspace", "color", "rule", "strut", "phantom", "hphantom", "vphantom",
        "pdfbookmark", "phantomsection", "Pagelabel", "pagelabel", "DPPageSep", "DPnote", "addcontentsline", "markboth", "markright",
        "thispagestyle", "pagestyle", "pagenumbering", "setlength", "addtolength", "settowidth", "settoheight", "settodepth",
        "enlargethispage", "newpage", "clearpage", "cleardoublepage", "pagebreak", "nopagebreak", "null", "vfill", "vfil", "hfil",
        "fontsize", "selectfont", "setcounter", "addtocounter", "stepcounter", "refstepcounter", "frontmatter", "mainmatter",
        "backmatter", "tableofcontents", "listoffigures", "listoftables", "hypersetup", "bookmarksetup", "pdfstringdefDisableCommands",
        "indent", "allowbreak", "nolinebreak", "displaybreak", "allowdisplaybreaks", "FloatBarrier", "suppressfloats",
    };

    // A length given as a command's argument ("12pt", "2\MySkip", "0.5\textwidth"): never text to read.
    private static readonly Regex LengthArgument = new(
        @"^\s*[-+]?(?:(?:\d+(?:\.\d*)?|\.\d+)\s*(?:pt|pc|in|cm|mm|em|ex|bp|sp|dd|cc|mu|px)\b(?:\s+(?:plus|minus)\s+\S+)*|(?:\d+(?:\.\d*)?|\.\d+)?\s*\\[A-Za-z]*(?:width|height|skip|Skip|Width|Height|sep|indent|Len))\s*$",
        RegexOptions.Compiled);

    // What an import left of a scanned book's page and figure macros once their names went (4 Dec 2026, the reader check:
    // "001.pngi" from \DPPageSep{001.png}{i}; "022a4" from \Figure[2.5in]{022a}{4}): a page image's name glued to a braced
    // label is dropped; a three-digit picture name glued to a braced figure number is that figure's placeholder.
    // A length an import left of a layout command (\setlength{\MySkip}{12pt}, \enlargethispage{12pt}) once its name went:
    // at the start of the text or glued after punctuation ("12pt **CALCULUS**", "once wrote:12pt"), or glued to the argument
    // that followed it ("-12pt{\Graphic{197b}}", a \raisebox without its name).
    private static readonly Regex LengthLeftover = new(
        @"(?:^\s*|(?<=[:;,.!?]))[-+]?\d+(?:\.\d+)?pt(?=\s|$)\s*|(?<![\w.])[-+]?\d+(?:\.\d+)?(?:pt|ex|em|mm|cm|in)(?=\{)", RegexOptions.Compiled);
    private static readonly Regex PageImageLeftover = new(@"(?<![\\\w])[\w-]+\.(?:png|jpe?g|gif|pdf|svg|eps)\{[^{}]*\}", RegexOptions.Compiled);
    private static readonly Regex FigureLeftover = new(
        @"(?<![\\\w.])(?<file>\d{3}[a-z]?)(?:\{(?<file>\d{3}[a-z]?)\})*(?:\{(?<n>\d{1,3}[a-z]?)\})+", RegexOptions.Compiled);

    public EpubV2InlineParser(EpubV2Catalog catalog, string? preamble = null)
    {
        _macros = EpubV2PreambleMacros.Read(preamble);
        _delims = new List<EpubV2Delim>();
        // The editor's small capitals (^^text^^, LML), which the catalog has no row for: a span with a class.
        _delims.Add(new EpubV2Delim("^^", "^^", "smallcaps", false));
        foreach (var row in catalog.Inlines.Values.Where(r => r.TemplateKey == "inline-mark" && r.Direction != "import"))
        {
            var syntax = row.LmlSyntax ?? "";
            foreach (var placeholder in new[] { "text", "code" })
            {
                var at = syntax.IndexOf(placeholder, StringComparison.Ordinal);
                if (at <= 0) continue;
                var open = syntax[..at];
                var close = syntax[(at + placeholder.Length)..];
                if (open.Length > 0 && close.Length > 0 && !open.Any(char.IsLetterOrDigit))
                    _delims.Add(new EpubV2Delim(open, close, row.MarkKey, placeholder == "code"));
                break;
            }
        }
        _delims = _delims.OrderByDescending(d => d.Open.Length).ToList();
    }

    public IReadOnlyList<EpubV2InlineNode> Parse(string? text)
    {
        if (string.IsNullOrEmpty(text)) return Array.Empty<EpubV2InlineNode>();
        if (text.Contains("pt", StringComparison.Ordinal) || text.Contains('{')) text = LengthLeftover.Replace(text, "");
        if (text.Contains('{'))
        {
            text = PageImageLeftover.Replace(text, "");
            // One figure ("022a{4}") or a pair side by side ("019a{019b}{2}{3}"): a placeholder per figure number.
            text = FigureLeftover.Replace(text, m =>
            {
                var files = m.Groups["file"].Captures.Select(c => c.Value).ToList();
                return string.Join(" ", m.Groups["n"].Captures.Select((n, k) => $"\\includegraphics{{{files[Math.Min(k, files.Count - 1)]}}}{{{n.Value}}}"));
            });
        }
        // A price is not maths (CurrencyDollar): its sign is protected as \$ before reading.
        return ParseRange(CurrencyDollar.Protect(text, p => p));
    }

    private IReadOnlyList<EpubV2InlineNode> ParseRange(string s)
    {
        var nodes = new List<EpubV2InlineNode>();
        var text = new StringBuilder();
        void Flush()
        {
            if (text.Length == 0) return;
            nodes.Add(new EpubV2InlineText(text.ToString()));
            text.Clear();
        }
        void Add(EpubV2InlineNode n) { Flush(); nodes.Add(n); }

        var kindRefs = new Dictionary<int, Match>();
        foreach (var re in new[] { CrossRefSyntax.KindParen, CrossRefSyntax.KindParenBare })
            foreach (Match m in re.Matches(s))
                kindRefs.TryAdd(m.Index, m);

        var i = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (kindRefs.TryGetValue(i, out var kr) && (i == 0 || !char.IsLetterOrDigit(s[i - 1])))
            {
                var kind = kr.Groups["kind"].Value;
                Add(new EpubV2InlineXref(kr.Groups["key"].Value.Trim(), kind.StartsWith("Eq", StringComparison.Ordinal) ? "eqref" : "ref", kind));
                i = kr.Index + kr.Length;
                continue;
            }
            if (c == '\\' && i + 1 < s.Length && TryCommand(s, ref i, Add, text)) continue;
            if (c == '$' && TryDollar(s, ref i, Add)) continue;
            if (c == '@' && TryAt(s, ref i, Add)) continue;
            if (TryDelim(s, ref i, Add)) continue;
            switch (c)
            {
                case '~': text.Append('\u00A0'); i++; continue;
                case '-' when i + 2 < s.Length && s[i + 1] == '-' && s[i + 2] == '-': text.Append('—'); i += 3; continue;
                case '-' when i + 1 < s.Length && s[i + 1] == '-': text.Append('–'); i += 2; continue;
                case '`' when i + 1 < s.Length && s[i + 1] == '`': text.Append('“'); i += 2; continue;
                case '\'' when i + 1 < s.Length && s[i + 1] == '\'': text.Append('”'); i += 2; continue;
                case '{' or '}': i++; continue;
                case '\r': i++; continue;
                case '\n': text.Append(' '); i++; continue;
            }
            text.Append(c);
            i++;
        }
        Flush();
        return nodes;
    }

    private bool TryDelim(string s, ref int i, Action<EpubV2InlineNode> add)
    {
        foreach (var d in _delims)
        {
            if (string.CompareOrdinal(s, i, d.Open, 0, d.Open.Length) != 0) continue;
            var from = i + d.Open.Length;
            if (from >= s.Length || char.IsWhiteSpace(s[from])) continue;
            // A one-character mark next to its double ("*" beside "**") belongs to the double.
            if (d.Open.Length == 1 && s[from] == d.Open[0]) continue;
            var close = FindClose(s, from, d.Close);
            if (close < 0) continue;
            var inner = s[from..close];
            add(new EpubV2InlineMark(d.Key, d.Literal ? new[] { new EpubV2InlineText(inner) } : ParseRange(inner)));
            i = close + d.Close.Length;
            return true;
        }
        return false;
    }

    private static int FindClose(string s, int from, string close)
    {
        var j = from;
        while ((j = s.IndexOf(close, j, StringComparison.Ordinal)) >= 0)
        {
            if (j == from || char.IsWhiteSpace(s[j - 1]) || s[j - 1] == '\\') { j++; continue; }
            if (close.Length == 1 && j + 1 < s.Length && s[j + 1] == close[0]) { j += 2; continue; }
            return j;
        }
        return -1;
    }

    private static bool TryDollar(string s, ref int i, Action<EpubV2InlineNode> add)
    {
        if (i + 1 < s.Length && s[i + 1] == '$')
        {
            var end = s.IndexOf("$$", i + 2, StringComparison.Ordinal);
            if (end <= i + 2) return false;
            add(new EpubV2InlineMath(s[(i + 2)..end], Display: true));
            i = end + 2;
            return true;
        }
        var j = i + 1;
        while (j < s.Length)
        {
            if (s[j] == '\\') { j += 2; continue; }
            if (s[j] == '$') break;
            j++;
        }
        if (j >= s.Length || j == i + 1) return false;
        add(new EpubV2InlineMath(s[(i + 1)..j], Display: false));
        i = j + 1;
        return true;
    }

    private static bool TryAt(string s, ref int i, Action<EpubV2InlineNode> add)
    {
        var rest = s.AsSpan(i);
        Match m;
        if (rest.StartsWith("@ref") && (m = CrossRefSyntax.AtRef.Match(s, i)).Success && m.Index == i)
        {
            add(new EpubV2InlineXref(m.Groups["key"].Value.Trim(), "at", null));
            i += m.Length;
            return true;
        }
        if (rest.StartsWith("@cite") && (m = CrossRefSyntax.AtCite.Match(s, i)).Success && m.Index == i)
        {
            add(new EpubV2InlineCite(SplitKeys(m.Groups["keys"].Value)));
            i += m.Length;
            return true;
        }
        return false;
    }

    private static List<string> SplitKeys(string keys) =>
        keys.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).ToList();

    private bool TryCommand(string s, ref int i, Action<EpubV2InlineNode> add, StringBuilder text)
    {
        // A display environment (equation, align, gather, multline… and their starred forms) is a display, not a
        // command whose arguments are text: "\begin{gather} \sum_{k=0}^{n-1} q^k …" printed "gather _k=0 n-1 q k …".
        if (string.CompareOrdinal(s, i, @"\begin{", 0, 7) == 0 && EpubV2DisplayMath.EnvironmentAt(s, i) is { } env)
        {
            add(new EpubV2InlineDisplay(env.Display));
            i = env.End;
            return true;
        }
        var next = s[i + 1];
        if (next == '(' || next == '[')
        {
            var closer = next == '(' ? @"\)" : @"\]";
            var end = s.IndexOf(closer, i + 2, StringComparison.Ordinal);
            if (end < 0) return false;
            add(new EpubV2InlineMath(s[(i + 2)..end], Display: next == '['));
            i = end + 2;
            return true;
        }
        if (!char.IsAsciiLetter(next))
        {
            // An accent on the letter after it ({\"U}ber, \'{e}, \^\i): the accented letter.
            if (AccentMarks.ContainsKey(next) && Accented(s, i + 2, next) is { } accented)
            {
                text.Append(accented.Text);
                i = accented.End;
                return true;
            }
            switch (next)
            {
                case '\\':
                    add(new EpubV2InlineBreak());
                    // \\* and \\[3pt]: the break's star and space are layout, never text ("[\MySkip]" printed "[]").
                    var after = i + 2;
                    if (after < s.Length && s[after] == '*') after++;
                    var k = after;
                    while (k < s.Length && s[k] is ' ' or '\t') k++;
                    if (k < s.Length && s[k] == '[' && s.IndexOf(']', k) is var sq and > 0 && sq - k < 40) after = sq + 1;
                    i = after;
                    return true;
                // \, is a thin space that never breaks (TeX's kern): "20\,°C" stays on one line.
                case ',': text.Append('\u202F'); break;
                case ';' or ' ' or ':': text.Append(' '); break;
                case '-' or '/': break;
                default: text.Append(next); break;
            }
            i += 2;
            return true;
        }

        var j = i + 1;
        while (j < s.Length && char.IsAsciiLetter(s[j])) j++;
        var name = s[(i + 1)..j];
        if (j < s.Length && s[j] == '*') j++;
        var optional = new List<string>();
        while (j < s.Length && s[j] == '[')
        {
            var close = s.IndexOf(']', j);
            if (close < 0) break;
            optional.Add(s[(j + 1)..close]);
            j = close + 1;
        }
        var args = new List<string>();
        var wanted = name switch { "href" => 2, _ when Words.ContainsKey(name) => 0, _ => int.MaxValue };
        while (args.Count < wanted && j < s.Length && s[j] == '{')
        {
            var close = ClosingBrace(s, j);
            if (close < 0) break;
            args.Add(s[(j + 1)..close]);
            j = close + 1;
        }
        // A word-like command ends at a space it swallows ("\LaTeX is" keeps one space: the next one).
        i = j;

        // A one-letter accent (\c{c}, \v{s}, \H{o}): its letter accented, any further group read as text.
        if (name.Length == 1 && AccentMarks.ContainsKey(name[0]) && args.Count > 0 && Accented("{" + args[0] + "}", 0, name[0]) is { } letter)
        {
            text.Append(letter.Text);
            foreach (var extra in args.Skip(1)) foreach (var n in ParseRange(extra)) add(n);
            return true;
        }
        // …and its spaced form ({\c c}, {\u g}): the one letter after the space.
        if (name.Length == 1 && AccentMarks.ContainsKey(name[0]) && args.Count == 0 && optional.Count == 0)
        {
            var k = i;
            while (k < s.Length && s[k] == ' ') k++;
            if (k > i && k < s.Length && char.IsLetter(s[k]) && (k + 1 >= s.Length || !char.IsLetter(s[k + 1])))
            {
                text.Append((s[k] + AccentMarks[name[0]]).Normalize(System.Text.NormalizationForm.FormC));
                i = k + 1;
                return true;
            }
        }

        if (LatexMarks.TryGetValue(name, out var mark) && args.Count > 0)
        {
            add(new EpubV2InlineMark(mark, mark == "code" ? new[] { new EpubV2InlineText(args[0]) } : ParseRange(args[0])));
            foreach (var extra in args.Skip(1)) foreach (var n in ParseRange(extra)) add(n);
            return true;
        }
        if (Words.TryGetValue(name, out var word))
        {
            // A space-like word after a space is that space (". \newblock X" reads ". X").
            if (!(word == " " && text.Length > 0 && char.IsWhiteSpace(text[^1]))) text.Append(word);
            // An empty group ends the word ("\textdegree{}C"); otherwise a symbol swallows the spaces after it.
            if (optional.Count == 0 && string.CompareOrdinal(s, i, "{}", 0, 2) == 0) i += 2;
            else if (optional.Count == 0 && SymbolWords.Contains(name))
                while (i < s.Length && s[i] is ' ' or '\t') i++;
            return true;
        }
        if (RefForms.Contains(name) || name == "eqref")
        {
            foreach (var key in SplitKeys(args.FirstOrDefault() ?? ""))
                add(new EpubV2InlineXref(key, name == "eqref" ? "eqref" : "ref", null));
            return true;
        }
        if (CiteCommand.IsMatch(name)) { add(new EpubV2InlineCite(SplitKeys(args.FirstOrDefault() ?? ""))); return true; }
        switch (name)
        {
            case "href" when args.Count == 2:
                add(new EpubV2InlineLink(ProseLatex.LinkTarget(args[0]), ParseRange(args[1])));
                return true;
            case "url" when args.Count >= 1:
                add(new EpubV2InlineLink(ProseLatex.LinkTarget(args[0]), new[] { new EpubV2InlineText(args[0]) }));
                return true;
            case "footnote" when args.Count >= 1:
                add(new EpubV2InlineNote(ParseRange(args[0])));
                return true;
            case "newline" or "linebreak":
                add(new EpubV2InlineBreak());
                return true;
            // Struts and phantoms print nothing a reader reads: "\rule[-12pt]{0pt}{32pt}" wrote "0pt32pt" into a header
            // cell (4 Dec 2026, the tester's Gutenberg book); nor do page and layout commands, nor the document's own
            // macros that only set a label or a bookmark (\DPPageSep, \Pagelabel).
            // A label in text, or a macro that sets one (\Pagelabel{x}): a target for the references to it (4 Dec 2026, the
            // reader check: \pageref{diffrule1} and \Pagerange{stdforms1}{stdforms2} printed their keys).
            case "label" when args.Count >= 1:
                add(new EpubV2InlineAnchor(args[0].Trim()));
                return true;
            case var lm when _macros.Labels.TryGetValue(lm, out var li) && args.Count >= li:
                add(new EpubV2InlineAnchor(args[li - 1].Trim()));
                return true;
            // A page range (\Pagerange{a}{b}) is one reference to both ends: written once when both are the same section
            // (4 Dec 2026, the third reader pass: "Table of Standard Forms–Table of Standard Forms").
            case var pr when _macros.PageRefs.TryGetValue(pr, out var refs) && refs.All(r => args.Count >= r):
                if (refs.Count == 2)
                    add(new EpubV2InlineXref(args[refs[0] - 1].Trim() + RangeSeparator + args[refs[1] - 1].Trim(), "range", null));
                else
                    for (var r = 0; r < refs.Count; r++)
                    {
                        if (r > 0) add(new EpubV2InlineText("–"));
                        add(new EpubV2InlineXref(args[refs[r] - 1].Trim(), "ref", null));
                    }
                return true;
            case var silent when Silent.Contains(silent) || _macros.Silent.Contains(silent):
                return true;
            case "includegraphics" when args.Count >= 1:
                add(new EpubV2InlineGraphic(args[0].Trim(), args.Count > 1 ? args[1].Trim() : null));
                return true;
            case var pick when _macros.Picks.TryGetValue(pick, out var k) && args.Count >= k:
                foreach (var n in ParseRange(args[k - 1])) add(n);
                return true;
            case var graphic when _macros.Graphics.Contains(graphic) && args.Count >= 1:
                add(new EpubV2InlineGraphic(args[0].Trim(), null));
                return true;
            case "textcolor" or "colorbox" when args.Count >= 2:
                foreach (var n in ParseRange(args[^1])) add(n);
                return true;
            // siunitx (12 Dec 2026, the tester's French EPUB): the units from the table the Word export reads too
            // (SiunitxText). This file had its own, shorter one, without \celsius: "(\si{\celsius})" read "(celsius)".
            case "SI" or "qty" when args.Count >= 2:
                text.Append(SiunitxText.Quantity(args[0], args[1]));
                return true;
            case "si" or "unit" when args.Count >= 1:
                text.Append(SiunitxText.Units(args[0]));
                return true;
            case "num" when args.Count >= 1:
                text.Append(SiunitxText.Number(args[0]));
                return true;
            case "ang" when args.Count >= 1:
                text.Append(SiunitxText.Number(args[0])).Append('°');
                return true;
            // A range: both ends, then the unit once ("10–20 °C").
            case "SIrange" or "qtyrange" when args.Count >= 3:
                text.Append(SiunitxText.Number(args[0])).Append('–').Append(SiunitxText.Quantity(args[1], args[2]));
                return true;
            case "numrange" when args.Count >= 2:
                text.Append(SiunitxText.Number(args[0])).Append('–').Append(SiunitxText.Number(args[1]));
                return true;
        }
        // Anything else: its arguments' text, the command itself dropped (\mbox{x} → x); an argument that is a length
        // ("\enlargethispage{12pt}", "\raisebox{-12pt}{…}") is layout, not text.
        foreach (var arg in args.Where(a => !LengthArgument.IsMatch(a))) foreach (var n in ParseRange(arg)) add(n);
        return true;
    }

    /// <summary>
    /// The letter an accent at <paramref name="from"/> puts its mark on: a braced letter (<c>{e}</c>, <c>{\i}</c>), a bare
    /// one (<c>e</c>, <c>\i</c>), or nothing (<c>\^{}</c> is the mark alone, as LaTeX prints it). Null when what follows
    /// isn't one of those (the command is then read as before).
    /// </summary>
    private static (string Text, int End)? Accented(string s, int from, char mark)
    {
        static string? Dotless(string s, int at, out int end)
        {
            end = at;
            if (at + 1 < s.Length && s[at] == '\\' && s[at + 1] is 'i' or 'j' && (at + 2 >= s.Length || !char.IsAsciiLetter(s[at + 2])))
            {
                end = at + 2;
                while (end < s.Length && s[end] == ' ') end++;
                return s[at + 1].ToString();
            }
            return null;
        }
        string Compose(string letter) => (letter + AccentMarks[mark]).Normalize(System.Text.NormalizationForm.FormC);

        var k = from;
        if (k < s.Length && s[k] == '{')
        {
            var close = ClosingBrace(s, k);
            if (close < 0) return null;
            var inner = s[(k + 1)..close].Trim();
            if (inner.Length == 0) return (mark is '"' ? "¨" : mark is '=' ? "¯" : mark.ToString(), close + 1);
            if (inner.Length == 1 && char.IsLetter(inner[0])) return (Compose(inner), close + 1);
            if (Dotless(inner, 0, out var e) is { } d && e == inner.Length) return (Compose(d), close + 1);
            return null;
        }
        if (Dotless(s, k, out var end) is { } dotless) return (Compose(dotless), end);
        if (k < s.Length && char.IsLetter(s[k])) return (Compose(s[k].ToString()), k + 1);
        return null;
    }

    private static int ClosingBrace(string s, int open)
    {
        var depth = 0;
        for (var k = open; k < s.Length; k++)
        {
            if (s[k] == '\\') { k++; continue; }
            if (s[k] == '{') depth++;
            else if (s[k] == '}' && --depth == 0) return k;
        }
        return -1;
    }

    /// <summary>The plain text of nodes: maths as their LaTeX, notes left out (navigation labels, titles, metadata).
    /// <paramref name="reference"/>: a reference's text when known (its target's number), else its key.</summary>
    public static string Plain(IEnumerable<EpubV2InlineNode> nodes, Func<EpubV2InlineXref, string?>? reference = null)
    {
        var sb = new StringBuilder();
        void Walk(IEnumerable<EpubV2InlineNode> ns)
        {
            foreach (var n in ns)
                switch (n)
                {
                    case EpubV2InlineText t: sb.Append(t.Text); break;
                    case EpubV2InlineMark m: Walk(m.Children); break;
                    case EpubV2InlineLink l: Walk(l.Children); break;
                    case EpubV2InlineMath x: sb.Append(x.Tex.Trim()); break;
                    case EpubV2InlineDisplay d: sb.Append(' ').Append(d.Display.Tex.Trim()).Append(' '); break;
                    case EpubV2InlineXref { Form: "range" } range:
                        sb.Append(string.Join("–", range.Key.Split(RangeSeparator)
                            .Select(k => reference?.Invoke(new EpubV2InlineXref(k, "ref", null)) ?? k).Distinct()));
                        break;
                    case EpubV2InlineXref r:
                        var shown = reference?.Invoke(r) ?? r.Key;
                        sb.Append(r.Kind is null ? shown : r.Kind + " " + shown);
                        break;
                    case EpubV2InlineCite: break;
                    case EpubV2InlineGraphic: break;
                    case EpubV2InlineBreak: sb.Append(' '); break;
                }
        }
        Walk(nodes);
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    /// <summary>
    /// Whether nodes give a reader nothing to read or hear: only spaces, line breaks, empty marks or empty maths
    /// (<c>\href{…}{ }</c>, <c>\textbf{~}</c>, <c>\label{x}</c> alone). A reference or a note writes a number, so it
    /// counts as text. Used where XHTML needs an accessible name: a link's text, a table's header cell (3 Dec 2026).
    /// </summary>
    public static bool IsBlank(IEnumerable<EpubV2InlineNode> nodes) => nodes.All(n => n switch
    {
        EpubV2InlineText t => string.IsNullOrWhiteSpace(t.Text),
        EpubV2InlineMark m => IsBlank(m.Children),
        EpubV2InlineLink l => IsBlank(l.Children),
        EpubV2InlineMath x => string.IsNullOrWhiteSpace(x.Tex),
        EpubV2InlineDisplay d => string.IsNullOrWhiteSpace(d.Display.Tex),
        EpubV2InlineCite c => c.Keys.Count == 0,
        EpubV2InlineBreak => true,
        EpubV2InlineAnchor => true,
        _ => false,
    });
}

/// <summary>
/// Writes inline nodes as XHTML through the inline mappings: the element, epub:type and role each mark writes, and
/// the manifest properties it makes its file need, come from its row and the target version. What only the whole
/// document knows (a citation's number, a reference's target and number, a note's number) is written as a token.
/// </summary>
public sealed class EpubV2InlineWriter
{
    private readonly EpubV2BlockContext _ctx;

    /// <summary>
    /// Inside a link's text (4 Dec 2026, EPUBCheck RSC-005, blocking): XHTML has no link inside a link, and
    /// <c>\href{…}{see \url{…}}</c>, or a <c>\cite</c>, <c>\eqref</c> or <c>\footnote</c> in a link's text, wrote one. There
    /// the inner part is written as text (a link's words, a citation's "[1]", a reference's number), and a note is
    /// written after the link closes; each with a warning.
    /// </summary>
    private bool _inLink;
    private List<IReadOnlyList<EpubV2InlineNode>>? _notesAfterLink;

    public EpubV2InlineWriter(EpubV2BlockContext ctx) => _ctx = ctx;

    public async Task WriteAsync(IReadOnlyList<EpubV2InlineNode> nodes, StringBuilder sb, bool inNote = false)
    {
        foreach (var node in nodes)
        {
            switch (node)
            {
                case EpubV2InlineText t:
                    // Inside a paragraph of known direction, a run of the other direction keeps its own (4 Dec 2026).
                    sb.Append(_ctx.TextRtl is { } rtl && _ctx.Target.Attribute("dir") ? EpubV2Direction.Write(t.Text, rtl, _ctx.SpanLang) : EpubV2Xml.Text(t.Text));
                    break;
                case EpubV2InlineBreak:
                    sb.Append(_ctx.Target.ElementNamed("br") is { } br ? $"<{br}/>" : " ");
                    break;
                case EpubV2InlineMark m:
                    await WriteMarkAsync(m, sb, inNote);
                    break;
                case EpubV2InlineMath x:
                    await WriteMathAsync(x.Tex, x.Display, sb);
                    break;
                case EpubV2InlineDisplay d:
                    await WriteDisplayAsync(d.Display, sb, inText: true);
                    break;
                case EpubV2InlineAnchor a:
                    sb.Append(EpubV2Tokens.T("anchor", a.Key));
                    break;
                case EpubV2InlineGraphic g:
                    WriteGraphic(g, sb);
                    break;
                case EpubV2InlineLink l when _inLink:
                    _ctx.Warn($"{_ctx.BlockType}: a link inside a link's text is written as text ({Short(l.Url.Trim())}); a link can't hold another");
                    await WriteAsync(l.Children, sb, inNote);
                    break;
                case EpubV2InlineLink l:
                    await WriteLinkAsync(l, sb, inNote);
                    break;
                case EpubV2InlineCite c:
                    Row("cite");
                    if (_inLink) _ctx.Warn($"{_ctx.BlockType}: a citation inside a link's text is written as text, not linked ({string.Join(", ", c.Keys)})");
                    sb.Append(EpubV2Tokens.T("cite", string.Join(",", c.Keys) + (_inLink ? "\u001Fplain" : "")));
                    break;
                case EpubV2InlineXref r:
                    Row("xref");
                    if (_inLink) _ctx.Warn($"{_ctx.BlockType}: a reference inside a link's text is written as text, not linked ({r.Key})");
                    sb.Append(EpubV2Tokens.T("xref", $"{r.Form}\u001F{r.Key}\u001F{r.Kind}" + (_inLink ? "\u001Fplain" : "")));
                    break;
                case EpubV2InlineNote n when !inNote && _inLink:
                    // Its mark after the link (a note's mark is a link too).
                    _ctx.Warn($"{_ctx.BlockType}: a note inside a link's text is marked after the link");
                    (_notesAfterLink ??= new()).Add(n.Children);
                    break;
                case EpubV2InlineNote n when !inNote:
                    await WriteNoteAsync(n.Children, sb);
                    break;
                case EpubV2InlineNote n:
                    sb.Append(" (");
                    await WriteAsync(n.Children, sb, inNote);
                    sb.Append(')');
                    break;
            }
        }
    }

    private EpubInlineMapping? Row(string key, bool properties = true)
    {
        if (!_ctx.Catalog.Inlines.TryGetValue(key, out var row)) return null;
        _ctx.InlineMarksUsed.Add(key);
        if (properties) AddProperties(row);
        return row;
    }

    private void AddProperties(EpubInlineMapping row)
    {
        foreach (var p in row.ManifestProperties) if (_ctx.Target.ManifestProperty(p)) _ctx.Properties.Add(p);
    }

    /// <summary>The element an inline row writes for the target (its EPUB 2 element in EPUB 2), or null.</summary>
    private string? ElementOf(EpubInlineMapping row) => _ctx.Target.Element(_ctx.Target.InlineElementId(row));

    /// <summary>
    /// A picture placed in text: the document's image when it has the file (the <c>img</c> token, as a figure's), else a
    /// placeholder naming the figure (4 Dec 2026, the reader check: "pubmark", "022a4" printed as words). Its alt text is the
    /// figure's name and number, never the file's name.
    /// </summary>
    private void WriteGraphic(EpubV2InlineGraphic g, StringBuilder sb)
    {
        var alt = g.Number is { Length: > 0 } n ? $"{_ctx.Names.Figure} {n}" : _ctx.Names.Figure;
        sb.Append(EpubV2Tokens.T("img", System.Text.Json.JsonSerializer.Serialize(new { src = g.File, alt })));
    }

    private async Task WriteMarkAsync(EpubV2InlineMark m, StringBuilder sb, bool inNote)
    {
        if (m.MarkKey == "smallcaps")
        {
            // No catalog row (the editor's own mark): a span with a class, small capitals by the stylesheet.
            var span = _ctx.Target.ElementNamed("span");
            if (span is not null) sb.Append('<').Append(span).Append(" class=\"smallcaps\">");
            await WriteAsync(m.Children, sb, inNote);
            if (span is not null) sb.Append("</").Append(span).Append('>');
            return;
        }
        var row = Row(m.MarkKey);
        var element = row is null ? null : ElementOf(row);
        if (element is null)
        {
            await WriteAsync(m.Children, sb, inNote);
            return;
        }
        sb.Append('<').Append(element);
        // A mark whose older-readers element is a plain span keeps its meaning as a class (EPUB 2: span class=underline).
        if (element == "span" && _ctx.Catalog.Construct(row!.ElementId)?.Name != "span") sb.Append(" class=\"").Append(EpubV2Xml.Attr(m.MarkKey)).Append('"');
        AppendSemantics(sb, row!.EpubTypeId, row.AriaRoleId);
        if (m.MarkKey == "code" && _ctx.Target.Attribute("translate")) sb.Append(" translate=\"no\"");
        sb.Append('>');
        await WriteAsync(m.Children, sb, inNote);
        sb.Append("</").Append(element).Append('>');
    }

    private void AppendSemantics(StringBuilder sb, Guid? epubType, Guid? role)
    {
        if (_ctx.Target.Semantic(epubType) is { } t) sb.Append(" epub:type=\"").Append(t).Append('"');
        if (_ctx.Target.Semantic(role) is { } r) sb.Append(" role=\"").Append(r).Append('"');
    }

    /// <summary>
    /// A formula. MathML from KaTeX when the target has MathML (its <c>alttext</c> the formula in words since 13 Dec 2026,
    /// else the LaTeX). Otherwise, or when KaTeX
    /// can't write it, the <c>math</c> construct's fallback from the catalog: <c>altimg</c> is a picture of the formula
    /// from Lilia's LaTeX (SVG in EPUB 3, PNG in EPUB 2, whose catalog form is "a PNG of the formula") with the LaTeX as
    /// alt text, or for EPUB 2 a simple formula as text (<see cref="EpubV2MathText"/>); <c>alttext</c> (or no picture)
    /// is the LaTeX as text, with a warning (piece 2, 3 Dec 2026; piece 1 had only the text).
    /// </summary>
    public async Task<bool> WriteMathAsync(string tex, bool display, StringBuilder sb, Func<string, string?>? decorate = null)
    {
        var row = Row("math", properties: false);
        var construct = row is null ? null : _ctx.Catalog.Construct(row.ElementId);
        var element = row is null ? null : _ctx.Target.Element(row.ElementId);
        tex = tex.Trim();
        var mathml = await _ctx.Math.ToMathMLAsync(tex, display, _ctx.Macros);
        // 13 Dec 2026: the formula in words (EpubV2SpokenMath), when the speech engine gave them; a passing failure of the
        // engine keeps the block out of the cache, so the next export asks again.
        string? words = null;
        if (mathml is not null && _ctx.Math is EpubV2SpokenMath spokenMath)
        {
            if (EpubV2SpokenMath.AltTextOf(mathml) is { } alt && alt != tex) words = alt;
            if (spokenMath.Failed(tex, display)) _ctx.Transient = true;
        }
        if (element is not null && mathml is not null)
        {
            _ctx.HasMath = true;
            AddProperties(row!);
            if (!_ctx.Target.Attribute("alttext")) mathml = Regex.Replace(mathml, @"\salttext=""[^""]*""", "");
            if (_ctx.LabelMaths && _ctx.Target.Attribute("role") && (words ?? SpokenText(mathml)) is { Length: > 0 } spoken)
                mathml = mathml.Insert(mathml.IndexOf('>'), $" aria-label=\"{EpubV2Xml.Attr(spoken)}\"");
            // A per-row display's numbers go inside its table (EpubV2DisplayMath.WithRowNumbers) when they can.
            var decorated = decorate?.Invoke(mathml);
            sb.Append(WithReferences(decorated ?? mathml, tex));
            return decorated is not null;
        }

        if (construct?.Fallback == "altimg")
        {
            // EPUB 2: a simple formula reads as text; a formula with structure becomes a picture.
            if (element is null && EpubV2MathText.TryXhtml(mathml) is { } text)
            {
                sb.Append(WithReferences(text, tex));
                return false;
            }
            if (await _ctx.PictureAsync(tex, display) is { } picture)
            {
                _ctx.Images++;
                var style = picture.HeightEm is { } em && !display
                    ? $"height:{em.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)}em;vertical-align:middle" : null;
                sb.Append(EpubV2Tokens.T("img", System.Text.Json.JsonSerializer.Serialize(new
                {
                    src = picture.DataUri, alt = words ?? tex, cls = display ? "math-image display" : "math-image", style,
                })));
                return false;
            }
        }

        if (element is null)
        {
            // No MathML and no picture: the LaTeX as text.
            _ctx.Warn($"maths kept as LaTeX text (no picture could be made): {Short(tex)}");
            sb.Append("<code class=\"tex\">").Append(EpubV2Xml.Text(tex)).Append("</code>");
            return false;
        }
        // The LaTeX as text that wraps (4 Dec 2026, the reader check): it was one MathML mtext, which never wraps, so
        // Calibre showed it in a scrolling box, cut off. Now XHTML text (code.tex: pre-wrap, breaks anywhere), as in EPUB 2.
        _ctx.Warn($"maths kept as LaTeX text (MathML conversion failed): {Short(tex)}");
        sb.Append(display ? "<code class=\"tex display\">" : "<code class=\"tex\">").Append(EpubV2Xml.Text(tex)).Append("</code>");
        return false;
    }

    /// <summary>
    /// A reference in a formula (<c>\text{(\Pageref{differlog})}</c>, 4 Dec 2026, the third reader pass): KaTeX wrote its
    /// placeholder (<see cref="EpubV2UserMacros.Expand"/>); here it becomes the reference's token, its label's text without
    /// a link (MathML holds no links), filled in when the book is written.
    /// </summary>
    private string WithReferences(string written, string tex)
    {
        if (!written.Contains("ZZLILIAREF", StringComparison.Ordinal) || _ctx.Macros is not EpubV2MathMacros own) return written;
        var refs = own.User.Expand(tex).References;
        for (var k = refs.Count - 1; k >= 0; k--)
            written = written.Replace(EpubV2UserMacros.Placeholder(k), EpubV2Tokens.T("xref", $"{refs[k].Form}\u001F{refs[k].Key}\u001F\u001Fplain"));
        return written;
    }

    /// <summary>
    /// A displayed formula as LaTeX numbers it (4 Dec 2026, the comparison's fixes 1 and 2). In text (a proof's
    /// <c>gather</c>) it is a <c>span.equation</c>, valid inside a paragraph, a list item or a cell; in an equation
    /// block the block's own element holds it. Its maths sit in <c>span.eq-body</c> (which scrolls when wide), the
    /// number beside it in <c>span.eq-number</c>. A per-row display (<c>align</c>, <c>gather</c>) numbers each line:
    /// inside the MathML table, each numbered line with its own id, so <c>\eqref</c> to a line lands on it; a formula
    /// written as a picture or text gets the numbers beside it, one per line, with the ids. The numbers and ids are
    /// tokens (<c>eqrow</c>, <c>id eqN</c>) the outline fills, counted per block (<see cref="EpubV2BlockContext.DisplayRows"/>).
    /// </summary>
    public async Task WriteDisplayAsync(EpubV2Display d, StringBuilder sb, bool inText)
    {
        // Text between the lines (\intertext, 4 Dec 2026): the formula's parts as displays, the text between them.
        if (EpubV2DisplayMath.HasIntertext(d) && EpubV2DisplayMath.Segments(d) is var segments && segments.Any(x => x.Text is not null))
        {
            await WriteSegmentsAsync(d, segments, sb, inText);
            return;
        }
        if (d.PerRow)
        {
            var first = _ctx.DisplayRows;
            var count = d.Rows.Count(r => r.Numbered);
            _ctx.DisplayRows += count;
            string No(int k) => EpubV2Tokens.T("eqrow", (first + k).ToString());
            string Id(int k) => EpubV2Tokens.T("id", $"eq{first + k}");
            if (inText) sb.Append("<span class=\"equation equation-rows\">");
            sb.Append("<span class=\"eq-body\">");
            var inside = await WriteMathAsync(d.Tex, true, sb, count == 0 ? null : m => EpubV2DisplayMath.WithRowNumbers(m, d, No, Id));
            sb.Append("</span>");
            if (count > 0 && !inside)
            {
                sb.Append("<span class=\"eq-number eq-numbers\">");
                var br = _ctx.Target.ElementNamed("br") is { } b ? $"<{b}/>" : " ";
                for (var k = 1; k <= count; k++)
                {
                    if (k > 1) sb.Append(br);
                    sb.Append("<span id=\"").Append(Id(k)).Append("\">").Append(No(k)).Append("</span>");
                }
                sb.Append("</span>");
            }
            if (inText) sb.Append("</span>");
            return;
        }
        var numbered = d.NumberedRows.Any();
        if (!inText)
        {
            sb.Append("<span class=\"eq-body\">");
            await WriteMathAsync(d.Tex, true, sb);
            sb.Append("</span>").Append(EpubV2Tokens.T("eqno"));
            return;
        }
        var row = numbered ? ++_ctx.DisplayRows : 0;
        sb.Append("<span class=\"equation\"");
        if (numbered) sb.Append(" id=\"").Append(EpubV2Tokens.T("id", $"eq{row}")).Append('"');
        sb.Append("><span class=\"eq-body\">");
        await WriteMathAsync(d.Tex, true, sb);
        sb.Append("</span>");
        if (numbered) sb.Append("<span class=\"eq-number\">").Append(EpubV2Tokens.T("eqrow", row.ToString())).Append("</span>");
        sb.Append("</span>");
    }

    /// <summary>
    /// A display split at its <c>\intertext</c> (<see cref="EpubV2DisplayMath.Segments"/>): each formula part a
    /// <c>span.equation</c>, each text part a <c>span.intertext</c> (spans, so the same writing is valid inside a
    /// paragraph or a cell). A per-row display's parts number their own lines, continuing the block's count; another
    /// display's one number goes beside its last part.
    /// </summary>
    private async Task WriteSegmentsAsync(EpubV2Display d, List<(string? Text, EpubV2Display? Display)> segments, StringBuilder sb, bool inText)
    {
        var numbered = !d.PerRow && d.NumberedRows.Any();
        var last = segments.FindLastIndex(x => x.Display is not null);
        for (var i = 0; i < segments.Count; i++)
        {
            var (text, part) = segments[i];
            if (text is not null)
            {
                sb.Append("<span class=\"intertext\">");
                await WriteAsync(_ctx.Parser.Parse(text), sb);
                sb.Append("</span>");
                continue;
            }
            if (part is null) continue;
            if (d.PerRow)
            {
                await WriteDisplayAsync(part, sb, inText: true);
                continue;
            }
            var withNumber = numbered && i == last;
            var row = withNumber && inText ? ++_ctx.DisplayRows : 0;
            sb.Append("<span class=\"equation\"");
            if (row > 0) sb.Append(" id=\"").Append(EpubV2Tokens.T("id", $"eq{row}")).Append('"');
            sb.Append("><span class=\"eq-body\">");
            await WriteMathAsync(part.Tex, true, sb);
            sb.Append("</span>");
            if (withNumber)
                sb.Append(inText ? $"<span class=\"eq-number\">{EpubV2Tokens.T("eqrow", row.ToString())}</span>" : EpubV2Tokens.T("eqno"));
            sb.Append("</span>");
        }
    }

    /// <summary>What a formula reads as: its MathML's characters without the LaTeX annotation ("Δx", "3.2×10−3").</summary>
    public static string? SpokenText(string mathml)
    {
        try
        {
            var root = System.Xml.Linq.XElement.Parse(mathml);
            var text = string.Concat(root.DescendantNodes().OfType<System.Xml.Linq.XText>()
                .Where(t => t.Parent?.Name.LocalName is not ("annotation" or "annotation-xml")).Select(t => t.Value));
            return Regex.Replace(text, @"\s+", " ").Trim();
        }
        catch (System.Xml.XmlException) { return null; }
    }

    private static string Short(string s) => s.Length <= 60 ? s : s[..57] + "...";

    private async Task WriteLinkAsync(EpubV2InlineLink l, StringBuilder sb, bool inNote)
    {
        var row = Row("href");
        var element = row is null ? null : ElementOf(row);
        var url = l.Url.Trim();
        var safe = Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" or "mailto";
        if (element is null || !safe)
        {
            if (!safe) _ctx.Warn($"link not written (only http, https and mailto links are): {Short(url)}");
            await WriteAsync(l.Children, sb, inNote);
            return;
        }
        sb.Append('<').Append(element).Append(" href=\"").Append(EpubV2Xml.Attr(uri!.AbsoluteUri)).Append('"');
        AppendSemantics(sb, row!.EpubTypeId, row.AriaRoleId);
        sb.Append('>');
        if (EpubV2InlineParser.IsBlank(l.Children))
        {
            // A link must have a name a screen reader can say (Ace's "link-name", serious): \href{…}{ } wrote a link
            // of one space, which EPUB 3.4's check refused and EPUB 2.0.1 (no Ace) let through (3 Dec 2026). Its
            // address is the only name it has, so that is its text, and the author is told.
            _ctx.Warn($"{_ctx.BlockType}: a link without text shows its address instead ({Short(url)}); give it words that say where it leads");
            sb.Append(EpubV2Xml.Text(LinkLabel(url, uri)));
        }
        else
        {
            _inLink = true;
            try { await WriteAsync(l.Children, sb, inNote); }
            finally { _inLink = false; }
        }
        sb.Append("</").Append(element).Append('>');
        if (_notesAfterLink is { Count: > 0 } after)
        {
            _notesAfterLink = null;
            foreach (var note in after) await WriteNoteAsync(note, sb);
        }
    }

    /// <summary>
    /// The text of a link that has none: its address as written (a mail link's address without "mailto:"). A long
    /// one (over 60 characters) is shortened for reading: the host and path, without the scheme, query or fragment,
    /// cut at 60 with an ellipsis. The link itself still goes to the full address.
    /// </summary>
    public static string LinkLabel(string url, Uri uri)
    {
        const int max = 60;
        if (uri.Scheme == Uri.UriSchemeMailto) return url[(url.IndexOf(':') + 1)..];
        if (url.Length <= max) return url;
        var shown = (uri.Host + Uri.UnescapeDataString(uri.AbsolutePath)).TrimEnd('/');
        var slashes = url.IndexOf("//", StringComparison.Ordinal);
        var whole = (slashes < 0 ? url : url[(slashes + 2)..]).TrimEnd('/');
        if (shown.Length <= max) return shown == whole ? shown : shown + "…";
        return shown[..(max - 1)] + "…";
    }

    /// <summary>
    /// A note: its reference here (the <c>footnote</c> inline row: an <c>a</c> with epub:type noteref), its text in
    /// <see cref="EpubV2BlockContext.Notes"/>, written at the end of the chapter's file inside the element the
    /// <c>footnote</c> block row names (an <c>aside</c> with epub:type footnote). Ids and the number are tokens: two
    /// blocks with the same text share one cached fragment, and the number counts within the file.
    /// </summary>
    public async Task WriteNoteAsync(IReadOnlyList<EpubV2InlineNode> body, StringBuilder sb)
    {
        var n = ++_ctx.NoteCount;
        var refRow = Row("footnote");
        var a = refRow is null ? null : ElementOf(refRow);
        var id = EpubV2Tokens.T("id", $"fn{n}");
        var refId = EpubV2Tokens.T("id", $"fnref{n}");
        var number = EpubV2Tokens.T("fn", n.ToString());
        if (a is not null)
        {
            sb.Append('<').Append(a).Append(" class=\"noteref\" id=\"").Append(refId).Append("\" href=\"#").Append(id).Append('"');
            AppendSemantics(sb, refRow!.EpubTypeId, refRow.AriaRoleId);
            sb.Append('>').Append(number).Append("</").Append(a).Append('>');
        }

        var noteRow = _ctx.Catalog.Mapping("footnote", "");
        // EPUB 2: the row's EPUB 2 element (a div), a linked endnote (its epub2 writer, "endnote": no epub:type there).
        var aside = noteRow is null ? null : _ctx.Target.Element(_ctx.Target.RowElementId(noteRow));
        var notes = _ctx.Notes;
        var wrapper = aside ?? "div";
        notes.Append('<').Append(wrapper).Append(" class=\"footnote\" id=\"").Append(id).Append('"');
        if (noteRow is not null) AppendSemantics(notes, noteRow.EpubTypeId, noteRow.AriaRoleId);
        notes.Append("><p>");
        if (a is not null)
        {
            notes.Append('<').Append(a).Append(" href=\"#").Append(refId).Append('"');
            if (_ctx.Target.SemanticNamed("aria-role", "doc-backlink") is { } back) notes.Append(" role=\"").Append(back).Append('"');
            notes.Append('>').Append(number).Append("</").Append(a).Append(">. ");
        }
        await WriteAsync(body, notes, inNote: true);
        notes.Append("</p></").Append(wrapper).Append('>');
    }
}
