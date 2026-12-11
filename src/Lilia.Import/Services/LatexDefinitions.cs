using System.Text.RegularExpressions;

namespace Lilia.Import.Services;

/// <summary>
/// The definition statements of a LaTeX source that belong in the preamble and are never text: xparse commands and
/// environments, <c>\ExplSyntaxOn … \ExplSyntaxOff</c> and <c>\makeatletter … \makeatother</c> blocks, font and
/// symbol declarations, colours, lengths and counters, and <c>\let</c>.
///
/// <para>The launch bot's TeX Stack Exchange run (14 Nov 2026, #99 and #102): an import kept only <c>\newcommand</c>,
/// <c>\newenvironment</c>, <c>\def</c> and <c>\DeclareMathOperator</c> (LatexPreambleExtractor), so an answer's
/// <c>\NewDocumentCommand</c>, expl3 code or <c>\DeclareSymbolFont</c> was lost and the body didn't compile; and in
/// the body, the flattener ate an unknown command and kept its arguments: <c>\colorlet{quack}{black}</c> printed
/// "quack{black}".</para>
///
/// <para>Arguments are read with balanced braces at any depth (the older patterns went one level deep, which an
/// xparse environment's body passes at once), and each command reads only the arguments it takes, so a statement
/// never swallows the text after it.</para>
/// </summary>
public static class LatexDefinitions
{
    // The argument shape of each command: 'c' a control sequence (\name, or {\name}); 'm' a braced group (or one
    // token); 'o' an optional [..] group, absent or present; 's' an optional star; 'p' \\def's parameter text.
    private static readonly Dictionary<string, string> Shapes = new(StringComparer.Ordinal)
    {
        // xparse (in the LaTeX kernel since 2020)
        ["NewDocumentCommand"] = "cmm", ["RenewDocumentCommand"] = "cmm", ["ProvideDocumentCommand"] = "cmm",
        ["DeclareDocumentCommand"] = "cmm", ["NewExpandableDocumentCommand"] = "cmm",
        ["NewDocumentEnvironment"] = "mmmm", ["RenewDocumentEnvironment"] = "mmmm",
        ["ProvideDocumentEnvironment"] = "mmmm", ["DeclareDocumentEnvironment"] = "mmmm",
        // Fonts and maths symbols
        ["DeclareSymbolFont"] = "mmmmm", ["SetSymbolFont"] = "mmmmmm", ["DeclareSymbolFontAlphabet"] = "cm",
        ["DeclareMathAlphabet"] = "cmmmm", ["SetMathAlphabet"] = "cmmmmm", ["DeclareMathSymbol"] = "cmmm",
        ["DeclareMathDelimiter"] = "cmmmmm", ["DeclareMathAccent"] = "cmmm", ["DeclareMathRadical"] = "cmmmm",
        ["DeclareFontFamily"] = "mmm", ["DeclareFontShape"] = "mmmmmm", ["DeclareRobustCommand"] = "socoom",
        // Colours (xcolor)
        ["definecolor"] = "ommm", ["colorlet"] = "omom", ["providecolor"] = "ommm",
        // Lengths, counters
        ["newlength"] = "c", ["newcounter"] = "mo", ["newif"] = "c", ["setlength"] = "cm", ["addtolength"] = "cm",
        // The LaTeX macros themselves, read here at any depth: the older patterns went one brace level deep, so a body
        // like \rot{\parbox[c]{..}{..}} leaked as text (launch bot #105, 14 Nov 2026).
        ["newcommand"] = "scoom", ["renewcommand"] = "scoom", ["providecommand"] = "scoom",
        ["newenvironment"] = "smoomm", ["renewenvironment"] = "smoomm",
        ["def"] = "cpm", ["gdef"] = "cpm", ["edef"] = "cpm", ["xdef"] = "cpm",
        // array's column types
        ["newcolumntype"] = "mom",
        // ifthen's booleans (3 Dec 2026: a Project Gutenberg book's \newboolean{ForPrinting} was lost, so its
        // \ifthenelse{\boolean{ForPrinting}} switch broke the preamble)
        ["newboolean"] = "m", ["provideboolean"] = "m", ["setboolean"] = "mm",
    };

    /// <summary>
    /// Switches a preamble makes (3 Dec 2026, a Project Gutenberg book): <c>\ifthenelse{…}{…}{…}</c>,
    /// <c>\IfFileExists{…}{…}{…}</c> and TeX's own <c>\if… … \else … \fi</c>, kept whole as one statement. Their
    /// definitions were lifted out one by one, both branches, so <c>\newcommand{\HLinkColor}</c> came twice ("already
    /// defined") and an <c>\iftrue</c> lost its <c>\fi</c> ("Incomplete \iftrue"). Only before <c>\begin{document}</c>
    /// and at the top level (not inside a macro's body); in the body such a switch is the text's.
    /// </summary>
    private static readonly Dictionary<string, string> Switches = new(StringComparer.Ordinal)
    {
        ["ifthenelse"] = "mmm", ["IfFileExists"] = "mmm", ["IfPackageLoadedTF"] = "mmm", ["@ifpackageloaded"] = "mmm",
    };

    private static readonly Regex TexIf = new(@"\\(if[A-Za-z@]*|fi)(?![A-Za-z@])", RegexOptions.Compiled);

    private static readonly (string Open, string Close)[] Blocks =
    [
        (@"\makeatletter", @"\makeatother"),
        (@"\ExplSyntaxOn", @"\ExplSyntaxOff"),
    ];

    private static readonly Regex CommandName = new(@"\\([A-Za-z@]+)", RegexOptions.Compiled);

    /// <summary>Every definition statement, in source order, outside comments: (start, length).</summary>
    public static List<(int Start, int Length)> Find(string source)
    {
        var found = new List<(int Start, int Length)>();
        if (string.IsNullOrEmpty(source)) return found;

        // What is shown or drawn as written is never a definition of the document: code listings and verbatim text,
        // and TikZ pictures, where \def\r{2} is local to the picture.
        var verbatim = Regex.Matches(source, @"\\begin\{(verbatim\*?|Verbatim|lstlisting|minted|comment)\}[\s\S]*?\\end\{\1\}")
            .Select(m => (Start: m.Index, Length: m.Length))
            .Concat(Lilia.Core.Blocks.TikzFigure.FindEnvironments(source).Select(p => (p.Start, p.Length)))
            .ToList();
        // And a group of the body that opens with a definition (LocalGroups): local to the group, which keeps it.
        verbatim.AddRange(LocalGroups(source));
        bool Kept(int pos) => verbatim.Any(v => pos >= v.Start && pos < v.Start + v.Length);

        // Blocks first: what they hold is theirs (a \newcommand inside \makeatletter is the block's).
        foreach (var (open, close) in Blocks)
        {
            var at = 0;
            while ((at = source.IndexOf(open, at, StringComparison.Ordinal)) >= 0)
            {
                if (InComment(source, at) || Kept(at)) { at += open.Length; continue; }
                var end = source.IndexOf(close, at + open.Length, StringComparison.Ordinal);
                if (end < 0) break;
                found.Add((at, end + close.Length - at));
                at = end + close.Length;
            }
        }
        bool Inside(int pos) => found.Any(f => pos >= f.Start && pos < f.Start + f.Length);

        // Switches in the preamble, at the top level: kept whole, with what they define.
        var preambleEnd = DocumentStart(source);
        if (preambleEnd > 0)
        {
            var depth = Depths(source, preambleEnd);
            foreach (Match m in CommandName.Matches(source[..preambleEnd]))
            {
                if (depth[m.Index] != 0 || Inside(m.Index) || InComment(source, m.Index) || Kept(m.Index)) continue;
                var name = m.Groups[1].Value;
                int? end = null;
                if (Switches.TryGetValue(name, out var switchShape)) end = ReadArguments(source, m.Index + m.Length, switchShape);
                else if (IsTexIf(name, source, preambleEnd) && !AfterNewif(source, m.Index)) end = MatchingFi(source, m.Index, preambleEnd);
                if (end is int e && e <= preambleEnd) found.Add((m.Index, e - m.Index));
            }
        }

        foreach (Match m in CommandName.Matches(source))
        {
            if (!Shapes.TryGetValue(m.Groups[1].Value, out var shape)) continue;
            // \foo inside \foobar is not \foo (the regex already takes the whole name); skip nested and commented.
            if (Inside(m.Index) || InComment(source, m.Index) || Kept(m.Index)) continue;
            // A length set inside an environment or a display of the body is that place's own (Calculus Made Easy's
            // \[ \setlength{\arraycolsep}{1.5em} \begin{array}…): taken out, it left a blank line in the display ("Missing $
            // inserted") and widened every array of the book (4 Dec 2026).
            if (m.Groups[1].Value is "setlength" or "addtolength" && m.Index > Math.Max(preambleEnd, 0)
                && InEnvironmentOrDisplay(source, Math.Max(preambleEnd, 0), m.Index)) continue;
            var end = ReadArguments(source, m.Index + m.Length, shape);
            if (end is int e)
            {
                // \expandafter\def\csname name\endcsname{…} is one statement: without \expandafter, \def defines
                // \csname itself ("Use of \csname doesn't match its definition"; 3 Dec 2026).
                var start = m.Index;
                if (m.Groups[1].Value is "def" or "gdef" or "edef" or "xdef" or "let"
                    && Regex.Match(source[..start], @"\\expandafter\s*$") is { Success: true } ex)
                    start = ex.Index;
                found.Add((start, e - start));
            }
        }

        // \let\a\b and \let\a=\b
        foreach (Match m in Regex.Matches(source, @"\\let\s*\\[A-Za-z@]+\s*=?\s*\\[A-Za-z@]+"))
            if (!Inside(m.Index) && !InComment(source, m.Index) && !Kept(m.Index)) found.Add((m.Index, m.Length));

        found.Sort((a, b) => a.Start.CompareTo(b.Start));
        return found;
    }

    /// <summary>Whether <paramref name="pos"/> of the body is inside an environment (other than document) or a \[ … \] display.</summary>
    private static bool InEnvironmentOrDisplay(string source, int bodyStart, int pos)
    {
        var open = 0;
        foreach (Match t in Regex.Matches(source[bodyStart..pos], @"\\(begin|end)\s*\{([^{}]*)\}|\\\[|\\\]"))
        {
            // Text environments become paragraphs, where a length setting has no place to stay: those still give it to the
            // preamble (a title page's \setlength{\MySkip}{12pt} in a center printed "12pt").
            if (t.Groups[2].Value is "document" or "center" or "flushleft" or "flushright" or "quote" or "quotation"
                or "itemize" or "enumerate" or "description" or "abstract") continue;
            if (t.Value == @"\[" || t.Groups[1].Value == "begin") open++;
            else if (open > 0) open--;
        }
        return open > 0;
    }

    /// <summary>The statements' text, in order.</summary>
    public static IEnumerable<(int Start, string Text)> Statements(string source) =>
        Find(source).Select(f => (f.Start, source.Substring(f.Start, f.Length).Trim()));

    /// <summary>The source without its definition statements.</summary>
    public static string Strip(string source)
    {
        var found = Find(source);
        if (found.Count == 0) return source;
        var sb = new System.Text.StringBuilder(source.Length);
        var at = 0;
        foreach (var (start, length) in found)
        {
            if (start < at) continue;
            sb.Append(source, at, start - at);
            at = start + length;
        }
        sb.Append(source, at, source.Length - at);
        return sb.ToString();
    }

    /// <summary>Where the arguments end, or null when the statement isn't complete.</summary>
    private static int? ReadArguments(string s, int i, string shape)
    {
        foreach (var slot in shape)
        {
            var j = SkipSpace(s, i);
            switch (slot)
            {
                case 'p':
                    // \def's parameter text (#1#2, or delimiters) up to its body; never across a line.
                    var brace = s.IndexOf('{', i);
                    if (brace < 0 || brace - i > 40 || s.AsSpan(i, brace - i).IndexOfAny('\n', '}') >= 0) return null;
                    i = brace;
                    break;
                case 's':
                    if (j < s.Length && s[j] == '*') i = j + 1;
                    break;
                case 'o':
                    if (j < s.Length && s[j] == '[')
                    {
                        var close = Balanced(s, j, '[', ']');
                        if (close is null) return null;
                        i = close.Value + 1;
                    }
                    break;
                case 'c':
                    if (j < s.Length && s[j] == '\\')
                    {
                        var name = CommandName.Match(s, j);
                        if (!name.Success || name.Index != j) return null;
                        i = j + name.Length;
                    }
                    else if (j < s.Length && s[j] == '{')
                    {
                        var close = Balanced(s, j, '{', '}');
                        if (close is null) return null;
                        i = close.Value + 1;
                    }
                    else return null;
                    break;
                case 'm':
                    if (j >= s.Length) return null;
                    if (s[j] == '{')
                    {
                        var close = Balanced(s, j, '{', '}');
                        if (close is null) return null;
                        i = close.Value + 1;
                    }
                    else if (s[j] == '\\')
                    {
                        var name = CommandName.Match(s, j);
                        i = name.Success && name.Index == j ? j + name.Length : j + 2;
                    }
                    else i = j + 1;
                    break;
            }
        }
        return i;
    }

    private static int SkipSpace(string s, int i)
    {
        while (i < s.Length && (s[i] == ' ' || s[i] == '\t' || s[i] == '\r' || s[i] == '\n' || s[i] == '%'))
        {
            // A comment and its line end are nothing to TeX: {begin}%⏎{end} is two arguments (3 Dec 2026, a
            // \newenvironment whose end part was on the next line lost it, and its \begin{alltt} ran in the preamble).
            if (s[i] == '%')
            {
                var nl = s.IndexOf('\n', i);
                if (nl < 0) return s.Length;
                i = nl + 1;
                continue;
            }
            // A blank line ends a statement's arguments.
            if (s[i] == '\n' && s.IndexOf('\n', i + 1) is var next && next > i && string.IsNullOrWhiteSpace(s[(i + 1)..next])) return i;
            i++;
        }
        return i;
    }

    /// <summary>The index of the bracket closing the one at <paramref name="open"/>, skipping escaped ones and comments.</summary>
    private static int? Balanced(string s, int open, char o, char c)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            var ch = s[i];
            if (ch == '\\') { i++; continue; }
            if (ch == '%') { var nl = s.IndexOf('\n', i); if (nl < 0) return null; i = nl; continue; }
            if (ch == o) depth++;
            else if (ch == c && --depth == 0) return i;
        }
        return null;
    }

    /// <summary>The brace depth at every position up to <paramref name="end"/> (escapes and comments skipped).</summary>
    private static int[] Depths(string s, int end)
    {
        var depth = new int[end + 1];
        var d = 0;
        for (var i = 0; i < end; i++)
        {
            depth[i] = d;
            var ch = s[i];
            if (ch == '\\' && i + 1 < end) { depth[++i] = d; continue; }
            if (ch == '%') { var nl = s.IndexOf('\n', i); if (nl < 0 || nl >= end) { for (var k = i; k < end; k++) depth[k] = d; break; } for (var k = i; k <= nl; k++) depth[k] = d; i = nl; continue; }
            if (ch == '{') d++;
            else if (ch == '}' && d > 0) d--;
        }
        depth[end] = d;
        return depth;
    }

    /// <summary>TeX's own conditionals, and the switches the source declares with \newif (not \iflanguage-like macros, which take arguments and have no \fi).</summary>
    private static readonly HashSet<string> TexConditionals = new(StringComparer.Ordinal)
    {
        "if", "ifx", "ifnum", "ifdim", "ifodd", "ifvoid", "ifcat", "ifcase", "iftrue", "iffalse", "ifdefined", "ifcsname",
        "ifmmode", "ifhmode", "ifvmode", "ifinner", "ifeof", "ifhbox", "ifvbox", "ifincsname", "ifpdf", "ifluatex", "ifxetex",
        "ifPDFTeX", "ifLuaTeX", "ifXeTeX",
    };

    private static bool IsTexIf(string name, string source, int preambleEnd) =>
        TexConditionals.Contains(name) || source.AsSpan(0, preambleEnd).Contains(@"\newif\" + name, StringComparison.Ordinal);

    /// <summary>\newif\ifName declares the switch; it doesn't open one.</summary>
    private static bool AfterNewif(string s, int at) => Regex.IsMatch(s[..at], @"\\newif\s*$");

    /// <summary>Where the \fi closing the \if… at <paramref name="at"/> ends, nested ones counted; null when there is none before <paramref name="limit"/>.</summary>
    private static int? MatchingFi(string s, int at, int limit)
    {
        var depth = 0;
        foreach (Match m in TexIf.Matches(s[..limit], at))
        {
            if (InComment(s, m.Index)) continue;
            if (m.Groups[1].Value == "fi")
            {
                if (--depth == 0) return m.Index + m.Length;
            }
            else if (!AfterNewif(s, m.Index) && IsTexIf(m.Groups[1].Value, s, limit)) depth++;
        }
        return null;
    }

    // A definition that opens a group: what makes the group a local one.
    private static readonly Regex LocalDefinitionStart = new(
        @"\G\{\s*\\(?:let|def|edef|gdef|xdef|(?:re)?newcommand|providecommand|renewenvironment|setlength|addtolength)(?![A-Za-z@])",
        RegexOptions.Compiled);

    // What makes a group more than a run of text: an environment (Lilia's own longtable is written inside
    // {\renewcommand{\arraystretch}{1.3} … }), a paragraph break, a heading. Such a group is read as before.
    private static readonly Regex BlockInside = new(
        @"\\begin\s*\{|\n[ \t]*\n|\\(?:part|chapter|section|subsection|subsubsection|paragraph)\*?\s*[\[{]", RegexOptions.Compiled);

    /// <summary>
    /// The brace groups of the body that open with a definition, <c>{\let\cancel\bcancel \qty{2}{\cancel\metre}}</c>: TeX
    /// grouping, the definition local to the group (11 Dec 2026, the blog's bcancel example). The definition was lifted into
    /// the preamble and the group's braces dropped, so it applied to the whole document, an earlier \cancel included. The
    /// group is the text's, kept as written: its definitions are neither statements of the document (<see cref="Find"/>) nor
    /// stripped from the body. Only at the body's own brace level (a group inside an argument belongs to that command), and
    /// only a group of running text (<see cref="BlockInside"/>).
    /// </summary>
    public static List<(int Start, int Length)> LocalGroups(string source)
    {
        var groups = new List<(int Start, int Length)>();
        var body = DocumentStart(source);
        if (body < 0 || source.IndexOf('{', body) < 0) return groups;
        var depth = 0;
        for (var i = body + @"\begin{document}".Length; i < source.Length; i++)
        {
            var ch = source[i];
            if (ch == '\\') { i++; continue; }
            if (ch == '%') { var nl = source.IndexOf('\n', i); if (nl < 0) break; i = nl; continue; }
            if (ch == '}') { if (depth > 0) depth--; continue; }
            if (ch != '{') continue;
            if (depth == 0 && LocalDefinitionStart.IsMatch(source, i) && ClosingBrace(source, i) is var close and > 0
                && !BlockInside.Match(source, i, close - i).Success)
            {
                groups.Add((i, close + 1 - i));
                i = close;
                continue;
            }
            depth++;
        }
        return groups;
    }

    private static int ClosingBrace(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '%') { var nl = s.IndexOf('\n', i); if (nl < 0) return -1; i = nl; continue; }
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>
    /// Where the document's body begins: the first <c>\begin{document}</c> outside a comment, or -1. A preamble comment that
    /// names it ("% … before \begin{document}") ended the preamble there: the switches and definitions after it were read
    /// one by one, both branches of an \ifthenelse came out ("Command \Xsep already defined") and the rest spilled ("Missing
    /// \begin{document}", the tester's Gutenberg slices, 4 Dec 2026).
    /// </summary>
    public static int DocumentStart(string source)
    {
        if (string.IsNullOrEmpty(source)) return -1;
        var at = 0;
        while ((at = source.IndexOf(@"\begin{document}", at, StringComparison.Ordinal)) >= 0)
        {
            if (!InComment(source, at)) return at;
            at += 1;
        }
        return -1;
    }

    internal static bool InComment(string s, int pos)
    {
        var lineStart = s.LastIndexOf('\n', Math.Max(0, pos - 1)) + 1;
        for (var i = lineStart; i < pos; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '%') return true;
        }
        return false;
    }
}
