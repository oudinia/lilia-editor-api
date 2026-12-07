using System.Text;

namespace Lilia.Engines;

/// <summary>
/// Turning user-typed text into LaTeX source.
///
/// <para>This existed as seven separate copies — in RenderService (three times),
/// LaTeXExportService, LmlConversionService, ConvertController and the tools
/// runner — and every one carried the same defect. They escaped by chained
/// <c>Replace</c>: <c>\</c> became <c>\textbackslash{}</c> first, and the
/// <c>{</c> / <c>}</c> replacements that ran afterwards then escaped the braces
/// that step had just inserted. A single backslash in user text came out as
/// <c>\textbackslash\{\}</c>, which renders as <c>\{}</c>.</para>
///
/// <para>A single pass over the characters makes that class of bug impossible:
/// output is never re-examined, so nothing an escape emits can be escaped again.</para>
/// </summary>
public static class LatexText
{
    /// <summary>
    /// Written at the start of a table's header row. A document theme (lilia-theme.sty) styles
    /// the header from it; the table's LaTeX is the same under every theme.
    /// </summary>
    public const string HeadRow = @"\liliaHeadRow ";

    /// <summary>
    /// Written before a table that has a header row: an empty \liliaHeadRow unless a theme defined
    /// one, so the table compiles anywhere it is copied. Empty rather than \relax, because a header
    /// cell may start with \multicolumn, which must come first in its cell.
    /// </summary>
    public const string HeadRowFallback = @"\providecommand{\liliaHeadRow}{}";

    /// <summary>
    /// Written beside <see cref="HeadRowFallback"/>: a pass-through \liliaTableHead unless a theme
    /// defined one, so a copied table compiles and prints exactly as before.
    /// </summary>
    /// Without a parameter (\liliaTableHead{X} is then the group {X}): a #1 written in a beamer frame's body stopped
    /// the deck, "Illegal parameter number" (launch-bot #247, 19 Nov 2026). A theme's \renewcommand still takes one.
    public const string TableHeadFallback = @"\providecommand{\liliaTableHead}{}";

    /// <summary>
    /// Written before a table with fewer than <see cref="BandMinBodyRows"/> body rows: a Banded
    /// paper leaves it unstriped (stripes on two or three rows are noise). Empty without a theme.
    /// The same for every paper, since it depends only on the table.
    /// </summary>
    public const string FewRows = @"\providecommand{\liliaFewRows}{}\liliaFewRows";

    /// <summary>Banded tables need at least this many body rows.</summary>
    public const int BandMinBodyRows = 4;

    /// <summary>
    /// A header cell's content in the theme's header wrapper, its \textbf kept: the theme sets
    /// the face (and, for a header band, the ink) per cell, and without a theme it is the cell.
    /// </summary>
    public static string TableHead(string cell) => @"\liliaTableHead{" + cell + "}";

    /// <summary>Escape every LaTeX-special character. The result is literal text.</summary>
    public static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text) AppendEscaped(sb, c);
        return sb.ToString();
    }

    /// <summary>
    /// Escape a table cell, preserving the small amount of markup the editor
    /// treats as authored rather than typed: <c>\textbf{…}</c> and <c>$…$</c>.
    ///
    /// <para>Cells were previously escaped wholesale, so a cell reading
    /// <c>\textbf{Ours}</c> — which the table tool documents, offers in its
    /// sample, and renders as bold in its own preview — was emitted as literal
    /// text. The client and the server disagreed about what a cell *is*, which
    /// meant the LaTeX shown to the author and the LaTeX we compiled and stored
    /// were different documents.</para>
    ///
    /// <para>The recognised set matches the client's renderer exactly. Widening
    /// it on one side only would recreate the divergence.</para>
    /// </summary>
    /// <summary>
    /// Whether the whole cell is one <c>\textbf{…}</c> — not merely whether it
    /// contains one.
    /// </summary>
    /// <remarks>
    /// Used by the table renderer so a header the author already bolded is not
    /// bolded a second time. Walks the braces rather than matching on the last
    /// character, because <c>\textbf{a} and \textbf{b}</c> also starts with the
    /// command and ends with a brace, and is not wholly bold.
    /// </remarks>
    public static bool IsWhollyBold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        const string Bold = "\\textbf{";
        var t = text.Trim();
        if (!t.StartsWith(Bold, StringComparison.Ordinal) || !t.EndsWith("}", StringComparison.Ordinal))
            return false;

        var depth = 0;
        for (var i = Bold.Length - 1; i < t.Length; i++)
        {
            if (t[i] == '\\') { i++; continue; }          // an escaped brace is literal
            if (t[i] == '{') depth++;
            else if (t[i] == '}')
            {
                depth--;
                // The command's own brace closed before the end, so whatever
                // follows is outside it.
                if (depth == 0) return i == t.Length - 1;
            }
        }
        return false;
    }

    /// <summary>
    /// Whether the whole cell is a single <c>$…$</c> maths run.
    /// </summary>
    /// <remarks>
    /// <c>\textbf</c> switches the TEXT font, and content inside <c>$…$</c> is
    /// typeset in math mode and does not inherit it — so <c>\textbf{$\Delta$}</c>
    /// changes no glyph. Bolding maths needs <c>\bm</c> or <c>\boldmath</c>,
    /// which is a different decision from "headers are bold" and not one to make
    /// on an author's behalf. So the table renderer leaves these unwrapped
    /// rather than emitting a wrapper that does nothing.
    /// </remarks>
    public static bool IsWhollyMaths(string? text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var t = text.Trim();
        if (t.Length < 2 || t[0] != '$' || t[^1] != '$') return false;

        // Exactly one run: the opening $ must close at the very end.
        for (var i = 1; i < t.Length - 1; i++)
        {
            if (t[i] == '\\') { i++; continue; }   // an escaped dollar is literal
            if (t[i] == '$') return false;
        }
        return true;
    }

    public static string EscapeCell(string? text) => EscapeCell(text, null);

    /// <summary>
    /// A cell's text as LaTeX, with the document's own commands (<paramref name="ownCommands"/>, the names its custom
    /// preamble defines: <see cref="CommandsDefinedIn"/>) kept as written, their arguments too, when each argument is
    /// safe in a cell (<see cref="IsInlineMath"/>'s test: no &amp;, #, %, row break or definition). A paragraph keeps them;
    /// a cell printed "\colvalue[query=qux]{two}" as text (TeX SE 770375, 5 Dec 2026).
    /// </summary>
    public static string EscapeCell(string? text, IReadOnlySet<string>? ownCommands)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length + 8);
        var i = 0;

        while (i < text.Length)
        {
            // \textbf{…} and the other text marks — the command survives; its contents are
            // still user text, read the same way (so maths inside bold stays maths). The argument
            // runs to ITS closing brace, not the first one: \textbf{a{b}c} is one bold run.
            var mark = CellMarks.FirstOrDefault(m => string.CompareOrdinal(text, i, m, 0, m.Length) == 0);
            if (mark is not null)
            {
                var close = ClosingBrace(text, i + mark.Length - 1);
                if (close >= 0)
                {
                    sb.Append(mark)
                      .Append(EscapeCell(text[(i + mark.Length)..close], ownCommands))
                      .Append('}');
                    i = close + 1;
                    continue;
                }
            }

            // \ce{…} (mhchem) and the siunitx commands pass as written, arguments and all, when what
            // they hold is safe in a cell (IsInlineMath's test): LTX-85's \ce{C7H6O3} printed as text.
            var raw = RawCellCommands.FirstOrDefault(c => string.CompareOrdinal(text, i, c, 0, c.Length) == 0
                && i + c.Length < text.Length && text[i + c.Length] == '{');
            if (raw is not null)
            {
                var end = i + raw.Length;
                var args = 0;
                while (end < text.Length && text[end] == '{' && args < 2)
                {
                    var close = ClosingBrace(text, end);
                    if (close < 0 || !IsInlineMath(text[(end + 1)..close].Length == 0 ? "x" : text[(end + 1)..close])) { end = -1; break; }
                    end = close + 1;
                    args++;
                }
                if (end > 0)
                {
                    sb.Append(text, i, end - i);
                    i = end;
                    continue;
                }
            }

            // MCP-15: the inline marks a paragraph reads — **bold**, *italic*, `code` — and \(…\)
            // maths. They printed literally (or as \textbackslash{}) in a cell.
            if (MarkdownRun(text, i, "**") is { } bold)
            {
                sb.Append(@"\textbf{").Append(EscapeCell(bold.Inner, ownCommands)).Append('}');
                i = bold.End;
                continue;
            }
            if (text[i] == '*' && MarkdownRun(text, i, "*") is { } italic)
            {
                sb.Append(@"\textit{").Append(EscapeCell(italic.Inner, ownCommands)).Append('}');
                i = italic.End;
                continue;
            }
            if (text[i] == '`' && MarkdownRun(text, i, "`") is { } code)
            {
                sb.Append(@"\texttt{").Append(EscapeCell(code.Inner, ownCommands)).Append('}');
                i = code.End;
                continue;
            }
            if (string.CompareOrdinal(text, i, @"\(", 0, 2) == 0)
            {
                var close = text.IndexOf(@"\)", i + 2, StringComparison.Ordinal);
                if (close >= 0 && IsInlineMath(text[(i + 2)..close]))
                {
                    sb.Append('$').Append(text, i + 2, close - i - 2).Append('$');
                    i = close + 2;
                    continue;
                }
            }

            // $…$ — math is passed through untouched. Escaping inside it would
            // defeat the point, and an invalid expression is caught by verification
            // rather than silently rewritten here. A run that could leave maths — break
            // the table's row or cell, define or read anything — is not maths: its $ is
            // printed as a dollar and the rest escaped (see IsInlineMath).
            if (text[i] == '$')
            {
                var close = text.IndexOf('$', i + 1);
                if (close >= 0 && IsInlineMath(text[(i + 1)..close]))
                {
                    sb.Append(text, i, close - i + 1);
                    i = close + 1;
                    continue;
                }
            }

            // An escaped special character is LaTeX for that character, as in a paragraph: \% printed "\%" in a pasted
            // table, its backslash escaped again (launch-bot #152, 17 Nov 2026).
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is '%' or '&' or '#' or '_' or '$' or '{' or '}')
            {
                sb.Append(text, i, 2);
                i += 2;
                continue;
            }

            // Thin and other small spaces (\, \; \: \!) and the text symbols a measurement is written with
            // (\textdegree, \textmu, \texttimes…) are LaTeX for what they print, as \% is: "Measured at 20\,\textdegree C."
            // in a table note printed its backslashes (3 Dec 2026, the tester's threeparttable). A symbol keeps an
            // empty group after it; the space after one is TeX's to swallow, as in the original.
            if (text[i] == '\\' && i + 1 < text.Length && text[i + 1] is ',' or ';' or ':' or '!')
            {
                sb.Append(text, i, 2);
                i += 2;
                continue;
            }
            if (text[i] == '\\' && CellSymbol(text, i) is { } symbolEnd)
            {
                sb.Append(text, i, symbolEnd - i);
                i = symbolEnd;
                continue;
            }
            if (text[i] == '\\' && ownCommands is { Count: > 0 } && OwnCommandUse(text, i, ownCommands) is { } ownEnd)
            {
                sb.Append(text, i, ownEnd - i);
                i = ownEnd;
                continue;
            }

            AppendEscaped(sb, text[i]);
            i++;
        }

        return sb.ToString();
    }

    // Text symbols a cell may write as LaTeX: each is defined by the LaTeX kernel (textcomp is part of it since 2020).
    private static readonly HashSet<string> CellSymbols = new(StringComparer.Ordinal)
    {
        "textdegree", "textcelsius", "textmu", "texttimes", "textdiv", "textpm", "textperthousand", "textonehalf",
        "textonequarter", "textthreequarters", "textendash", "textemdash", "ldots", "dots", "textellipsis",
        "textregistered", "texttrademark", "copyright", "textcopyright", "textsection", "textparagraph", "S", "P",
        "textdagger", "textdaggerdbl", "dag", "ddag", "textbullet", "textohm", "textmho", "textminus",
    };

    /// <summary>Where a known text symbol written at <paramref name="at"/> ends (its <c>{}</c> included), or null.</summary>
    private static int? CellSymbol(string text, int at)
    {
        var end = at + 1;
        while (end < text.Length && char.IsAsciiLetter(text[end])) end++;
        if (end == at + 1 || !CellSymbols.Contains(text[(at + 1)..end])) return null;
        if (string.CompareOrdinal(text, end, "{}", 0, 2) == 0) end += 2;
        return end;
    }

    /// <summary>
    /// The end of a use of one of the document's own commands opening at <paramref name="at"/> (its name, then each
    /// <c>[…]</c> and <c>{…}</c> argument), or null when it is not one, or an argument could break the cell or the row.
    /// </summary>
    private static int? OwnCommandUse(string text, int at, IReadOnlySet<string> ownCommands)
    {
        var end = at + 1;
        while (end < text.Length && (char.IsAsciiLetter(text[end]) || text[end] == '@')) end++;
        var name = text[(at + 1)..end];
        if (name.Length == 0 || !ownCommands.Contains(name) || NotInCellMaths.Contains(name)) return null;
        while (end < text.Length && text[end] is '[' or '{')
        {
            var open = text[end];
            var close = open == '{' ? ClosingBrace(text, end) : ClosingBracket(text, end);
            if (close < 0) return null;
            var inner = text[(end + 1)..close];
            if (inner.Trim().Length > 0 && !IsInlineMath(inner)) return null;
            end = close + 1;
        }
        return end;
    }

    /// <summary>The index of the <c>]</c> closing the <c>[</c> at <paramref name="open"/>, outside braces, or -1.</summary>
    private static int ClosingBracket(string s, int open)
    {
        var depth = 0;
        for (var i = open + 1; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '{') depth++;
            else if (s[i] == '}') { if (--depth < 0) return -1; }
            else if (s[i] == ']' && depth == 0) return i;
        }
        return -1;
    }

    private static readonly System.Text.RegularExpressions.Regex DefinedCommand = new(
        @"\\(?:(?:re|provide)?newcommand|DeclareRobustCommand|(?:New|Renew|Provide|Declare)(?:Expandable)?DocumentCommand)\*?\s*\{?\s*\\([A-Za-z@]+)"
        + @"|\\[egx]?def\s*\\([A-Za-z@]+)|\\let\s*\\([A-Za-z@]+)",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The names of the commands a custom preamble defines (\newcommand, \NewDocumentCommand, \def, \edef, \let…).</summary>
    public static IReadOnlySet<string> CommandsDefinedIn(string? preamble)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(preamble)) return names;
        foreach (System.Text.RegularExpressions.Match m in DefinedCommand.Matches(preamble))
            names.Add(m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value);
        return names;
    }

    // Commands kept in a cell exactly as written: chemistry and units.
    private static readonly string[] RawCellCommands = [@"\ce", @"\SI", @"\si", @"\qty", @"\num", @"\unit"];

    // Text-mark commands kept in a cell, with their argument read as cell text.
    private static readonly string[] CellMarks = [@"\textbf{", @"\textit{", @"\emph{", @"\underline{", @"\texttt{"];

    /// <summary>A <c>**…**</c>, <c>*…*</c> or <c>`…`</c> run opening at <paramref name="at"/>, as a paragraph reads one.</summary>
    private static (string Inner, int End)? MarkdownRun(string text, int at, string fence)
    {
        if (string.CompareOrdinal(text, at, fence, 0, fence.Length) != 0) return null;
        // At a word's edge, as in Markdown: 2*3*4 is arithmetic, not italic.
        if (at > 0 && char.IsLetterOrDigit(text[at - 1])) return null;
        var start = at + fence.Length;
        if (start >= text.Length || char.IsWhiteSpace(text[start])) return null;
        // A single * is italic only when it is not half of a **.
        if (fence == "*" && text[start] == '*') return null;
        var close = text.IndexOf(fence, start, StringComparison.Ordinal);
        while (fence == "*" && close >= 0 && close + 1 < text.Length && text[close + 1] == '*')
            close = text.IndexOf(fence, close + 2, StringComparison.Ordinal);
        if (close <= start || char.IsWhiteSpace(text[close - 1])) return null;
        var end = close + fence.Length;
        if (end < text.Length && char.IsLetterOrDigit(text[end])) return null;
        return (text[start..close], end);
    }

    /// <summary>
    /// A header cell as the table emitters write it: escaped as a cell, then bolded once — not
    /// around a cell the author already bolded, and not around maths, which <c>\textbf</c> does
    /// not reach. Shared by the preview's emitter and the export's, so the two print one header.
    /// </summary>
    public static string HeaderCell(string? text) => HeaderCell(text, null);

    /// <summary><see cref="HeaderCell(string?)"/>, the document's own commands kept (<see cref="EscapeCell(string?, IReadOnlySet{string}?)"/>).</summary>
    public static string HeaderCell(string? text, IReadOnlySet<string>? ownCommands)
    {
        var escaped = EscapeCell(text, ownCommands);
        return IsWhollyBold(escaped) || IsWhollyMaths(escaped)
            ? escaped
            : $@"\textbf{{{escaped}}}";
    }

    // Control words a maths run in a table cell has no use for, and which could take the source
    // out of maths: environments, definitions, file and terminal I/O, category codes, building a
    // command name, and the alignment's own row and rule commands. TexSourceGuard still scans
    // the whole document; this keeps a cell from being a way to write LaTeX that is not maths.
    private static readonly HashSet<string> NotInCellMaths = new(StringComparer.Ordinal)
    {
        "begin", "end", "input", "include", "InputIfFileExists", "def", "gdef", "edef", "xdef", "let",
        "futurelet", "newcommand", "renewcommand", "providecommand", "DeclareRobustCommand",
        "catcode", "csname", "endcsname", "expandafter", "afterassignment", "aftergroup",
        "write", "read", "readline", "openin", "openout", "closein", "closeout", "immediate",
        "special", "directlua", "latelua", "luaexec", "scantokens", "usepackage", "RequirePackage",
        "makeatletter", "makeatother", "everypar", "everymath", "everydisplay", "everycr", "output",
        "cr", "crcr", "noalign", "omit", "span", "hline", "cline", "multicolumn", "tabularnewline",
        "newline", "par", "uppercase", "lowercase", "jobname", "string", "meaning", "detokenize",
    };

    /// <summary>
    /// Whether the text between two <c>$</c> in a cell is maths that stays maths: braces
    /// balanced, no <c>&amp;</c>, <c>#</c>, <c>%</c> or <c>\\</c> (a cell, a parameter, a comment
    /// that eats the row's end, a row break), and none of <see cref="NotInCellMaths"/>.
    /// </summary>
    public static bool IsInlineMath(string inner)
    {
        if (string.IsNullOrWhiteSpace(inner)) return false;
        var depth = 0;
        for (var i = 0; i < inner.Length; i++)
        {
            var ch = inner[i];
            if (ch == '\\')
            {
                if (i + 1 >= inner.Length) return false;
                var next = inner[i + 1];
                if (char.IsLetter(next))
                {
                    var j = i + 1;
                    while (j < inner.Length && char.IsLetter(inner[j])) j++;
                    if (NotInCellMaths.Contains(inner[(i + 1)..j])) return false;
                    i = j - 1;
                    continue;
                }
                if (next == '\\') return false;     // a row break
                i++;                                // \{ \} \, \; \! \% \& \#: one symbol
                continue;
            }
            if (ch is '&' or '#' or '%') return false;
            if (ch == '{') depth++;
            else if (ch == '}' && --depth < 0) return false;
        }
        return depth == 0;
    }

    /// <summary>The index of the brace closing the one at <paramref name="open"/>, or -1.</summary>
    private static int ClosingBrace(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }      // an escaped brace is literal
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    private static void AppendEscaped(StringBuilder sb, char c)
    {
        switch (c)
        {
            case '\\': sb.Append("\\textbackslash{}"); break;
            case '{': sb.Append("\\{"); break;
            case '}': sb.Append("\\}"); break;
            case '$': sb.Append("\\$"); break;
            case '&': sb.Append("\\&"); break;
            case '#': sb.Append("\\#"); break;
            case '_': sb.Append("\\_"); break;
            case '%': sb.Append("\\%"); break;
            case '^': sb.Append("\\textasciicircum{}"); break;
            case '~': sb.Append("\\textasciitilde{}"); break;
            default: sb.Append(c); break;
        }
    }
    /// <summary>
    /// A title's text without its LaTeX, for a document's name and the PDF's title property: notes (\thanks, \footnote)
    /// go, a line break (\\) is a space, a command keeps its text, groups lose their braces. "Title*\\ {\footnotesize
    /// \textsuperscript{*}Note} \thanks{Funding.}" is "Title* *Note" (launch-bot #226 retest, 19 Nov 2026).
    /// </summary>
    public static string Plain(string? latex)
    {
        if (string.IsNullOrWhiteSpace(latex)) return string.Empty;
        var s = latex;
        foreach (var note in new[] { "thanks", "footnote", "footnotetext", "label", "footnotemark", "protect" })
            s = WithoutCommand(s, note);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\\\\\*?(?:\[[^\]]*\])?|\\newline\b|\\linebreak\b", " ");
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\\(LaTeXe?|TeX)\b(?:\{\})?", m => m.Groups[1].Value == "LaTeXe" ? "LaTeX2e" : m.Groups[1].Value);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\\([&%$#_{}~^ ,;:!])", m => m.Groups[1].Value is "," or ";" or ":" or "!" or " " or "~" ? " " : m.Groups[1].Value);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\\[A-Za-z@]+\*?\s*", "");
        s = s.Replace("{", "").Replace("}", "").Replace("$", "").Replace("~", " ");
        s = s.Replace("``", "\u201C").Replace("''", "\u201D").Replace("---", "\u2014").Replace("--", "\u2013");
        return System.Text.RegularExpressions.Regex.Replace(s, @"\s+", " ").Trim();

        static string WithoutCommand(string text, string name)
        {
            var key = "\\" + name;
            for (var at = text.IndexOf(key, StringComparison.Ordinal); at >= 0; at = text.IndexOf(key, at, StringComparison.Ordinal))
            {
                var k = at + key.Length;
                if (k < text.Length && char.IsLetter(text[k])) { at = k; continue; }
                while (k < text.Length && (text[k] == '*' || char.IsWhiteSpace(text[k]))) k++;
                if (k < text.Length && text[k] == '[') { var close = text.IndexOf(']', k); if (close > 0) k = close + 1; }
                if (k < text.Length && text[k] == '{')
                {
                    var depth = 0;
                    for (; k < text.Length; k++)
                    {
                        if (text[k] == '\\') { k++; continue; }
                        if (text[k] == '{') depth++;
                        else if (text[k] == '}' && --depth == 0) { k++; break; }
                    }
                }
                text = text[..at] + text[Math.Min(k, text.Length)..];
            }
            return text;
        }
    }
    private static readonly System.Text.RegularExpressions.Regex NoteCommand = new(
        @"\\(?:no)?cite[a-zA-Z]*\*?(?:\[[^\]]*\])*\{[^{}]*\}|\\(?:ref|eqref|cref|Cref|autoref|pageref|url)\{[^{}]*\}"
        + @"|\\href\{[^{}]*\}\{[^{}]*\}|\\\\|(?<!\\)\$[^$]+(?<!\\)\$",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// A note's text (a \thanks, a title's \footnote) escaped as text, its citations, references, links, maths and line
    /// breaks kept: "published in~\cite{key}" printed "\textbackslash{}cite\{key\}" (launch-bot #249, 19 Nov 2026).
    /// </summary>
    public static string EscapeNote(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new StringBuilder(text.Length + 16);
        var last = 0;
        foreach (System.Text.RegularExpressions.Match m in NoteCommand.Matches(text))
        {
            sb.Append(Escape(text[last..m.Index])).Append(m.Value);
            last = m.Index + m.Length;
        }
        return sb.Append(Escape(text[last..])).ToString().Replace(@"\textasciitilde{}", "~");
    }
}
