using System.Text.RegularExpressions;

namespace Lilia.Import.Services;

/// <summary>
/// A source's own argument-less macros that only lay out the page, expanded where they are used. The parser keeps a
/// macro the source defines as written (its definition goes to the custom preamble, LatexParser.MacrosDefinedIn), which
/// is right for one that prints something (<c>\newcommand{\system}{\textsc{Blockwise}}</c>). One that only lays out
/// printed as a paragraph of its own name: a thesis template's <c>\myemptypage</c> (<c>\null\thispagestyle{empty}
/// \newpage</c>) stood eight times in the body, and <c>\HRule</c> (<c>\rule{\linewidth}{0.5mm}</c>) framed the title as
/// "\HRule … \HRule" (a new user's thesis, 2 Dec 2026). A macro made only of layout commands is dropped where used, as
/// the commands themselves are; one that draws a rule becomes its rule, which the parser keeps as raw LaTeX when it
/// stands on its own line (launch-bot #237).
/// </summary>
internal static class OwnLayoutMacros
{
    private static readonly Regex Definition = new(
        @"\\(?:newcommand|renewcommand|providecommand|DeclareRobustCommand)\*?\s*\{?\s*\\(?<name>[A-Za-z@]+)\s*\}?\s*(?<args>\[[^\]]*\]\s*)?\{"
        + @"|\\def\s*\\(?<name>[A-Za-z@]+)\s*(?<args>#)?[^{]*?\{",
        RegexOptions.Compiled);

    // What lays out without printing: page breaks and styles, counters, vertical and horizontal space, line spacing.
    private static readonly Regex Layout = new(
        @"\\(?:null|newpage|clearpage|cleardoublepage|pagebreak|nopagebreak|vfill|hfill|vfil|hfil|bigskip|medskip|smallskip|par"
        + @"|noindent|indent|singlespacing|doublespacing|onehalfspacing|centering|raggedright|raggedleft|relax|newline|linebreak"
        + @"|flushbottom|raggedbottom|protect)(?![A-Za-z@])"
        + @"|\\(?:thispagestyle|pagestyle|pagenumbering|setstretch|stepcounter|afterpage|enlargethispage\*?|[vh]space\*?)\s*\{[^{}]*\}"
        + @"|\\(?:addtocounter|setcounter|setlength|addtolength)\s*\{[^{}]*\}\s*\{[^{}]*\}"
        // Not \\: a macro for a line break also breaks an alignment's rows, where dropping it would join them.
        + @"|\\[vh]skip\s*-?[\d.]+\s*[a-z]{2}|\\mbox\s*\{\s*\}",
        RegexOptions.Compiled);

    private static readonly Regex Rule = new(
        @"\\rule\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}\s*\{[^{}]*\}|\\hrule(?:fill)?(?![A-Za-z@])", RegexOptions.Compiled);

    /// <summary>The source's argument-less macros by name, with what they stand for.</summary>
    public static Dictionary<string, string> Definitions(string source)
    {
        var found = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in Definition.Matches(source))
        {
            if (m.Groups["args"].Success) continue;
            var open = m.Index + m.Length - 1;
            var close = ThesisClass.CloseOf(source, open);
            if (close < 0) continue;
            found.TryAdd(m.Groups["name"].Value, source[(open + 1)..close]);
        }
        return found;
    }

    /// <summary>Each use in <paramref name="body"/> of a layout-only macro <paramref name="source"/> defines, expanded.</summary>
    public static string Expand(string body, string source)
    {
        foreach (var (name, definition) in Definitions(source))
        {
            // An empty one is a hook, not layout (Lilia's own \providecommand{\liliaTableHead}{}, which its table reader reads).
            if (Blank(definition)) continue;
            var rest = Layout.Replace(definition, "");
            string replacement;
            if (Blank(rest)) replacement = "";
            else if (Blank(Rule.Replace(rest, ""))) replacement = Regex.Replace(definition.Trim(), @"\s+", " ");
            else continue;
            // Not the definition itself (one in the body, \newcommand{\HRule}{…}), should it still be there.
            body = Regex.Replace(body,
                @"(?<!(?:newcommand|renewcommand|providecommand|DeclareRobustCommand|def)\*?\s*\{?\s*)\\" + Regex.Escape(name)
                + @"(?![A-Za-z@])(?:\s*\{\s*\})?[ \t]*",
                _ => replacement.Length == 0 ? "" : replacement + " ");
        }
        return body;
    }

    private static bool Blank(string s) => s.All(c => char.IsWhiteSpace(c) || c is '{' or '}');
}
