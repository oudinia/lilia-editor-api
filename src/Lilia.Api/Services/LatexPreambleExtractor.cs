using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lilia.Api.Services;

/// <summary>
/// Pulls the reusable preamble out of a raw LaTeX source so an import can
/// preserve it onto the finalized document: the document class, the
/// <c>\usepackage</c> set, and the author's custom macros / environments.
///
/// Focused regexes over the preamble region only (everything before
/// <c>\begin{document}</c>) — not a full parser. Brace matching is one level
/// deep (mirrors the strip regex the body parser already uses), which covers
/// the overwhelming majority of real macro bodies; a pathological deeply-nested
/// body simply isn't captured rather than capturing wrong.
/// </summary>
public static class LatexPreambleExtractor
{
    public record Result(string? DocumentClass, string? PackagesJson, string? CustomPreamble);

    // One-level-nested brace group, e.g. {a {b} c}. Reused across macro patterns.
    private const string Braced = @"\{(?:[^{}]|\{[^{}]*\})*\}";

    private static readonly Regex DocClassRe =
        new(@"\\documentclass\s*(?:\[[^\]]*\])?\s*\{([^}]+)\}", RegexOptions.Compiled);

    private static readonly Regex SwitchStart = new(@"^\\(?:if[A-Za-z@]*|IfFileExists|IfPackageLoadedTF|@ifpackageloaded)(?![A-Za-z@])", RegexOptions.Compiled);

    private static readonly Regex UsePackageRe =
        new(@"\\usepackage\s*(?:\[([^\]]*)\])?\s*\{([^}]+)\}", RegexOptions.Compiled);

    // A package loaded inside a switch, with the date it asks for (\usepackage{indentfirst}[1995/11/23], Project Gutenberg's
    // books date every package): taken out with its date. Only the \usepackage{…} went (4 Dec 2026), so "[1995/11/23]" was
    // left in the kept preamble as text: TeX stopped with "Missing \begin{document}" and, run on, printed the dates on page 1.
    private static readonly Regex EngineSwitchStart = new(@"^\\(?:ifPDFTeX|iftutex|ifXeTeX|ifLuaTeX|ifxetex|ifluatex|ifpdftex|ifpdf)(?![A-Za-z@])", RegexOptions.Compiled);

    // polyglossia's and fontspec's language and font setup (and babel's \babelfont, xeCJK's \setCJK…font).
    private static readonly Regex LanguageSetupRe = new(
        @"\\(?:setmainlanguage|setdefaultlanguage|setotherlanguages?|setmainfont|setsansfont|setmonofont|babelfont|setCJK(?:main|sans|mono)font)\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}(?:\s*\[[^\]]*\])?"
        + @"|\\newfontfamily\s*\\[A-Za-z@]+\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}(?:\s*\[[^\]]*\])?", RegexOptions.Compiled);

    /// <summary>The engine switches of a preamble (\ifPDFTeX … \fi, \iftutex … \fi), as start and end offsets, nesting counted.</summary>
    internal static List<(int Start, int End)> EngineSwitches(string preamble)
    {
        var spans = new List<(int, int)>();
        var noComments = Regex.Replace(preamble, @"(?<!\\)%[^\n]*", m => new string(' ', m.Length));
        foreach (Match m in Regex.Matches(noComments, @"\\(?:ifPDFTeX|iftutex|ifXeTeX|ifLuaTeX|ifxetex|ifluatex|ifpdftex|ifpdf)(?![A-Za-z@])"))
        {
            if (spans.Any(sp => m.Index > sp.Item1 && m.Index < sp.Item2)) continue;
            var depth = 0;
            foreach (Match t in Regex.Matches(noComments[m.Index..], @"\\(if[A-Za-z@]*|fi)(?![A-Za-z@])"))
            {
                var name = t.Groups[1].Value;
                if (name == "fi") { if (--depth == 0) { spans.Add((m.Index, m.Index + t.Index + t.Length)); break; } }
                else if (name != "ifthenelse") depth++;
            }
        }
        return spans;
    }

    private static readonly Regex MacroImageRe = new(@"\\includegraphics\*?\s*(?:\[[^\]]*\])?\s*\{(?<name>[^{}]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// Each <c>\includegraphics</c> in a kept definition, its name holding the macro's arguments (<c>./images/#2.pdf</c>),
    /// as the image when LaTeX finds it (as written, or under figures/), else a "Missing figure" frame naming it.
    /// </summary>
    internal static string GuardMacroImages(string definition) => MacroImageRe.Replace(definition, m =>
    {
        var name = m.Groups["name"].Value.Trim();
        if (name.Contains('\\') && !name.Contains('#')) return m.Value;
        var bare = name.StartsWith("./", StringComparison.Ordinal) ? name[2..] : name;
        var frame = $@"\fbox{{\parbox{{0.5\linewidth}}{{\small\textit{{[Missing figure: \detokenize{{{name}}}]}}}}}}";
        var underFigures = m.Value.Replace("{" + name + "}", "{figures/" + bare + "}");
        return $@"\IfFileExists{{{name}}}{{{m.Value}}}{{\IfFileExists{{figures/{bare}}}{{{underFigures}}}{{{frame}}}}}";
    });

    // A list's or the contents' name given its own layout (Calculus Made Easy: \renewcommand{\contentsname}{\protect\Large
    // \protect\normalfont\protect\centering CONTENTS.\\}). The name also goes into the running head, set on one line, where
    // \\ stops LaTeX ("Not allowed in LR mode" at the next page, 4 Dec 2026). Lilia names its contents and lists itself.
    private static readonly Regex LaidOutNameRe = new(
        @"^\\(?:re|provide)?newcommand\*?\s*\{?\\(?:contentsname|listfigurename|listtablename|indexname|bibname|refname|abstractname|chaptername|appendixname)\}?\s*\{(?<body>[\s\S]*)\}$",
        RegexOptions.Compiled);

    private static bool LaidOutName(string definition) =>
        LaidOutNameRe.Match(definition.Trim()) is { Success: true } m
        && Regex.IsMatch(m.Groups["body"].Value, @"\\\\|\\(?:protect|centering|raggedright|raggedleft|normalfont|tiny|scriptsize|footnotesize|small|normalsize|large|Large|LARGE|huge|Huge|bfseries|par|vspace|hfill)(?![A-Za-z])");

    private static readonly Regex PaperSizeRe =
        new(@"\\setlength\s*\{?\\paper(?:width|height)\}?\s*\{[^{}]*\}%?", RegexOptions.Compiled);

    private static readonly Regex UsePackageWithDateRe =
        new(@"\\(?:usepackage|RequirePackage)\s*(?:\[[^\]]*\])?\s*\{[^}]+\}(?:[ \t]*\[[^\]\n]*\])?", RegexOptions.Compiled);

    // Capture the WHOLE macro definition verbatim, in source order.
    private static readonly Regex[] MacroRes =
    {
        // \newcommand / \renewcommand / \providecommand {\name}[n][default]{body}
        new(@"\\(?:re|provide)?newcommand\*?\s*\{?\\[A-Za-z@]+\}?\s*(?:\[[^\]]*\])*\s*" + Braced, RegexOptions.Compiled),
        // \newenvironment / \renewenvironment {name}[n][default]{begin}{end}
        new(@"\\(?:re)?newenvironment\*?\s*\{[^}]*\}\s*(?:\[[^\]]*\])*\s*" + Braced + @"\s*" + Braced, RegexOptions.Compiled),
        // \DeclareMathOperator{\name}{text}. The text may hold a group: {\mathrm{Tr}} lost its last brace with [^}]*,
        // and the preamble didn't compile (launch-bot #139, 17 Nov 2026: "File ended while scanning use of \@declmathop").
        // The name braced or not: \DeclareMathOperator\rad{rad} (arXiv 2505.13991, 4 Dec 2026).
        new(@"\\DeclareMathOperator\*?\s*(?:\{[^}]*\}|\\[A-Za-z@]+)\s*" + Braced, RegexOptions.Compiled),
        // \def\name{body}  (TeX primitive form, no args captured beyond the body)
        new(@"\\def\s*\\[A-Za-z@]+\s*" + Braced, RegexOptions.Compiled),
        // The source's theorem kinds and styles: an amsart paper's \newtheorem{df}{Definition} was lost, so
        // \begin{df} was undefined and the paper didn't compile (launch-bot #230, 18 Nov 2026). The emitter leaves out
        // the kinds Lilia declares itself (CustomPreambleForEmit).
        new(@"\\theoremstyle\s*\{[^}]*\}", RegexOptions.Compiled),
        // The paper's own numbering, \numberwithin{equation}{section} (amsmath) or \counterwithin: it was dropped, so the PDF
        // numbered an arXiv paper's equations (1), (2) where the paper prints (1.1) (2505.13991, 4 Dec 2026).
        new(@"\\(?:numberwithin|counterwithin\*?|counterwithout\*?)\s*(?:\[[^\]]*\])?\s*\{[a-zA-Z]+\}\s*\{[a-zA-Z]+\}", RegexOptions.Compiled),
        new(@"\\newtheorem\*?\s*\{[^}]*\}\s*(?:\[[^\]]*\])?\s*\{[^}]*\}\s*(?:\[[^\]]*\])?", RegexOptions.Compiled),
    };

    public static Result Extract(string? rawLatex)
    {
        if (string.IsNullOrWhiteSpace(rawLatex)) return new Result(null, null, null);

        // Preamble only — everything before \begin{document}.
        var beginIdx = Lilia.Import.Services.LatexDefinitions.DocumentStart(rawLatex);
        var preamble = beginIdx >= 0 ? rawLatex[..beginIdx] : rawLatex;

        // Document class (name only; options/columns are handled elsewhere).
        string? docClass = null;
        var dc = DocClassRe.Match(preamble);
        if (dc.Success)
        {
            var c = dc.Groups[1].Value.Trim();
            if (c.Length > 0) docClass = c;
        }

        // A class Lilia can't print (a university's own Thesis.cls, not uploaded and not in TeX Live) falls back to article,
        // where a level-1 heading is \section: the thesis's chapters and sections printed on one level. When its body has
        // \chapter it is stored as the chapter class such a class builds on, book when it uses book's \frontmatter or
        // \mainmatter, report otherwise; the parser reads its headings the same way (ImportMetadata.UsesChapters; 2 Dec 2026).
        if (docClass is not null && !Lilia.Engines.LaTeXPreambleBuilder.IsSafeClass(docClass)
            && !Lilia.Core.Models.HeadingCommands.HasChapters(docClass) && beginIdx >= 0)
        {
            var body = Regex.Replace(rawLatex[beginIdx..], @"(?<!\\)%[^\n]*", "");
            if (Regex.IsMatch(body, @"\\chapter\*?\s*[\[{]"))
                docClass = Regex.IsMatch(body, @"\\(?:frontmatter|mainmatter|backmatter)(?![A-Za-z@])") ? "book" : "report";
        }

        // Packages → JSON array of { name, options? } (matches Document.LatexPackages).
        var pkgs = new List<object>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var engineSwitches = EngineSwitches(preamble);
        foreach (Match m in UsePackageRe.Matches(preamble))
        {
            // A package loaded for one engine only (\ifPDFTeX inputenc, fontenc, babel \else fontspec, polyglossia \fi): both
            // branches went into the list, and the document then "chose its own language" (babel and polyglossia both
            // there), so Lilia set up no Arabic: the tester's RTL file printed no Arabic, its \setmainlanguage undefined and its
            // arguments on page 1 (4 Dec 2026). Lilia loads the engine's encoding, fonts and language itself.
            if (engineSwitches.Any(r => m.Index > r.Start && m.Index < r.End)) continue;
            var opts = m.Groups[1].Success ? m.Groups[1].Value.Trim() : "";
            foreach (var rawName in m.Groups[2].Value.Split(','))
            {
                var name = rawName.Trim();
                if (name.Length == 0 || !seen.Add(name)) continue;
                pkgs.Add(string.IsNullOrEmpty(opts)
                    ? new Dictionary<string, string> { ["name"] = name }
                    : new Dictionary<string, string> { ["name"] = name, ["options"] = opts });
            }
        }
        string? packagesJson = pkgs.Count > 0 ? JsonSerializer.Serialize(pkgs) : null;

        var hits = DefinitionStatements(rawLatex);

        string? customPreamble = null;
        if (hits.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var text in hits) sb.AppendLine(text);
            customPreamble = sb.ToString().TrimEnd();
        }

        return new Result(docClass, packagesJson, customPreamble);
    }

    /// <summary>The definitions a LaTeX source makes (macros, environments, theorem kinds, TikZ setup), in source order.</summary>
    private static List<string> DefinitionStatements(string rawLatex)
    {
        // Macros / environments — collect each match with its position so the
        // output preserves source order across the different definition kinds.
        // The body counts too: \newcommand, \def and \newenvironment are legal
        // after \begin{document}, and papers do define macros there. The body
        // parser strips those definitions from the text, so a macro defined in
        // the body used to be lost entirely — its uses were left undefined and
        // the export no longer compiled.
        // A definition inside a TikZ picture (\def\r{2} is a common idiom) is local to the
        // picture, which keeps it verbatim; lifted into the preamble it would redefine \r
        // (the ring accent) for the whole document.
        var pictures = Lilia.Core.Blocks.TikzFigure.FindEnvironments(rawLatex);
        // A group of the body that opens with a definition keeps it, local to the group (LatexDefinitions.LocalGroups).
        var localGroups = Lilia.Import.Services.LatexDefinitions.LocalGroups(rawLatex);
        bool InPicture(int pos) => pictures.Any(p => pos >= p.Start && pos < p.Start + p.Length)
            || localGroups.Any(g => pos >= g.Start && pos < g.Start + g.Length);

        var hits = new List<(int Pos, string Text)>();
        var seenDefinitions = new HashSet<string>(StringComparer.Ordinal);
        // The rest of what a preamble defines (LatexDefinitions, 14 Nov 2026): xparse commands and environments,
        // expl3 and \makeatletter blocks, fonts and maths symbols, colours, lengths, counters, \let. Only these
        // four kinds were kept, so an answer's \NewDocumentCommand or \DeclareSymbolFont was lost (launch bot #99).
        var statements = Lilia.Import.Services.LatexDefinitions.Find(rawLatex).Where(f => !InPicture(f.Start)).ToList();
        bool InStatement(int pos) => statements.Any(f => pos >= f.Start && pos < f.Start + f.Length);
        foreach (var (start, length) in statements)
        {
            var text = rawLatex.Substring(start, length).Trim();
            // A switch kept whole (\ifthenelse, \IfFileExists, \if… \fi; 3 Dec 2026) may load packages: those are in the
            // package list already, and loaded twice with other options they clash.
            if (SwitchStart.IsMatch(text)) text = UsePackageWithDateRe.Replace(text, "").Trim();
            // The paper's size set by hand (a Gutenberg book's \setlength{\paperwidth}{6in} for screens): the page is Lilia's
            // page setup, and kept here it shrank the paper under Lilia's text block, the lines cut at the edge (4 Dec 2026).
            text = PaperSizeRe.Replace(text, "").Trim();
            if (text.Length == 0 || LaidOutName(text)) continue;
            // A macro that places an image of the source's folder (\Graphic → \includegraphics{./images/#2.pdf}): the image
            // may never be uploaded, and LaTeX stopped at its first use ("File `./images/pubmark.pdf' not found", 4 Dec
            // 2026). Guarded as a raw block's images are: the image if it is there, else the Missing figure frame.
            if (text.Contains(@"\includegraphics", StringComparison.Ordinal)) text = GuardMacroImages(text);
            // An engine switch's language and font setup is Lilia's to make (see the package list above); a switch left
            // with nothing else is left out.
            if (EngineSwitchStart.IsMatch(text))
            {
                text = LanguageSetupRe.Replace(text, "");
                if (Regex.Replace(text, @"\\(?:if[A-Za-z@]*|else|fi)(?![A-Za-z@])|%[^\n]*|\s+", "").Length == 0) continue;
                text = Regex.Replace(text, @"\n[ \t]*(?=\n)", "").Trim();
            }
            if (seenDefinitions.Add(text)) hits.Add((start, text));
        }
        foreach (var re in MacroRes)
            foreach (Match m in re.Matches(rawLatex))
                if (!InPicture(m.Index) && !InStatement(m.Index) && !LaidOutName(m.Value) && seenDefinitions.Add(m.Value.Trim()))
                    hits.Add((m.Index, m.Value.Trim()));
        // TikZ setup (\usetikzlibrary, \tikzset, \pgfplotsset, \tikzstyle …), wherever it is
        // outside a picture: the body parser drops it, and the pictures need it on export and
        // in their own compile. Comment-aware, so a commented-out library stays out.
        foreach (var (start, length) in Lilia.Core.Blocks.TikzFigure.SetupStatements(rawLatex))
        {
            var text = rawLatex.Substring(start, length).Trim();
            if (seenDefinitions.Add(text)) hits.Add((start, text));
        }
        // A deck's own look set in its preamble: \setbeamertemplate{itemize item}{$\blacktriangleright$}, \setbeamercolor,
        // \setbeamerfont, \setbeamercovered. They were dropped, and every item printed Beamer's default mark (the blog's
        // Beamer decks, 3 Dec 2026). Kept behind \ifdefined, so the document still compiles under another class.
        var bodyStart = rawLatex.IndexOf(@"\begin{document}", StringComparison.Ordinal);
        foreach (Match m in BeamerSettingRe.Matches(rawLatex))
        {
            if (bodyStart >= 0 && m.Index > bodyStart) break;
            var lineStart = rawLatex.LastIndexOf('\n', Math.Max(0, m.Index - 1)) + 1;
            if (Regex.IsMatch(rawLatex[lineStart..m.Index], @"(?<!\\)%")) continue;
            var text = $@"\ifdefined\{m.Groups[1].Value}{m.Value.Trim()}\fi";
            if (seenDefinitions.Add(text)) hits.Add((m.Index, text));
        }
        hits.Sort((a, b) => a.Pos.CompareTo(b.Pos));
        return hits.Select(h => h.Text).ToList();
    }

    // \setbeamertemplate{name}[option]{body}, \setbeamercolor{name}{spec}, \setbeamerfont{name}{spec}, \setbeamercovered{spec}.
    private static readonly Regex BeamerSettingRe = new(
        @"\\(setbeamer(?:template|color|font|covered|size))\*?\s*\{[^{}]*\}(?:\s*\[[^\]]*\])*(?:\s*" + Braced + ")?",
        RegexOptions.Compiled);

    /// <summary>
    /// The definitions of <paramref name="rawLatex"/> that <paramref name="existingPreamble"/> doesn't make yet, one per
    /// line, or null (bulk import, 21 Nov 2026: a PDF read in chunks takes the first chunk's preamble whole, and each later
    /// chunk adds only the macros still missing). A macro, environment or theorem kind counts as present when the existing
    /// preamble defines the same name, whatever its body; anything without a name (\usetikzlibrary…) when its text is there.
    /// </summary>
    public static string? MissingDefinitions(string? existingPreamble, string? rawLatex)
    {
        if (string.IsNullOrWhiteSpace(rawLatex)) return null;
        var have = existingPreamble ?? "";
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in DefinedNameRe.Matches(have)) names.Add(NameOf(m));
        var add = new List<string>();
        foreach (var statement in DefinitionStatements(rawLatex))
        {
            var m = DefinedNameRe.Match(statement);
            if (m.Success && m.Index == 0)
            {
                if (!names.Add(NameOf(m))) continue;
            }
            else if (have.Contains(statement, StringComparison.Ordinal)) continue;
            add.Add(statement);
        }
        return add.Count == 0 ? null : string.Join("\n", add);
    }

    private static string NameOf(Match m) => m.Groups[1].Success ? m.Groups[1].Value : "env:" + m.Groups[2].Value.Trim();

    // The name a definition makes: a command (\newcommand{\x}, \def\x, \DeclareMathOperator{\x}, \NewDocumentCommand\x)
    // or an environment or theorem kind (\newenvironment{x}, \newtheorem{x}).
    private static readonly Regex DefinedNameRe = new(
        @"(?m)^[ \t]*\\(?:(?:(?:re|provide)?newcommand|DeclareMathOperator|(?:New|Renew|Provide|Declare)DocumentCommand|def|let)\*?\s*\{?\s*(\\[A-Za-z@]+)|(?:(?:re)?newenvironment|newtheorem|(?:New|Renew|Provide)DocumentEnvironment)\*?\s*\{([^}]*)\})",
        RegexOptions.Compiled);
}
