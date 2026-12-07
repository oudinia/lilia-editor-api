using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using System.Text.RegularExpressions;
namespace Lilia.Engines;

/// <summary>
/// Single source of truth for the LaTeX preamble used across
/// full document export, per-block validation, and rendering.
///
/// <para><b>How <c>bm</c> got here, and why <c>physics</c> did not.</b> Six
/// candidate packages were ranked by what they actually recover: each was added
/// to the preamble and the 65 commands nothing could compile were re-probed,
/// scored by how many TeX.SE posts use them. Then — the part that decided it —
/// each candidate was checked for what it <i>breaks</i>, by recompiling all 374
/// corpus samples and diffing the pass set against baseline.</para>
///
/// <code>
///            recovers   reach    newly broken
/// bm             1      30 posts       0
/// physics        3      23 posts       2   ← \qty, \meter
/// </code>
///
/// <para><c>physics</c> loads perfectly well, which is why "does it load" is
/// too weak a question to decide on. It redefines <c>\qty</c>, colliding with
/// <c>siunitx</c> above, so it trades two recovered samples for two broken ones
/// and damages unit-heavy documents to do it.</para>
///
/// <para>The measured basis is <c>latex_facts.command_support</c>; the write-up
/// is <c>lilia-docs/plan/command-support-dataset.md</c>.</para>
/// </summary>
public static partial class LaTeXPreamble
{
    /// <summary>
    /// A citation package the export chooses itself, never carried over from an imported preamble. A <c>biblatex-…</c>
    /// package (biblatex-chicago) is biblatex under another name: it loads biblatex, and kept beside the export's natbib it
    /// stopped the compile ("Incompatible package 'natbib'", "\bibhang already defined"; TeX SE 770389, 5 Dec 2026).
    /// </summary>
    public static bool IsCitationPackage(string name) =>
        name is "biblatex" or "natbib" || IsBiblatexWrapper(name);

    /// <summary>A package that loads biblatex itself: <c>biblatex-chicago</c>, and any <c>biblatex-…</c> package.</summary>
    public static bool IsBiblatexWrapper(string name) =>
        name.StartsWith("biblatex-", StringComparison.Ordinal) && name.Length > "biblatex-".Length;

    /// <summary>
    /// A package that clashes with the algorithm + algorithmic pair Lilia's algorithm blocks use (algorithm2e,
    /// algpseudocode…). An imported preamble's copy is left out, as the custom preamble's is (launch-bot #138,
    /// 17 Nov 2026: a paper's preserved algorithm2e stopped the PDF, "Command \listofalgorithms already defined").
    /// </summary>
    public static bool ClashesWithAlgorithmPackages(string name) => ClashingCustomPackages.Contains(name);

    /// <summary>
    /// Every package name the preamble actually loads, read out of the preamble
    /// itself.
    /// </summary>
    /// <remarks>
    /// <para><b>Derived rather than maintained.</b> Adding a package used to
    /// mean editing three places by hand — <see cref="Packages"/>,
    /// <see cref="ValidationPackages"/>, and the skip-list in
    /// <c>LaTeXExportService</c> that stops an imported document loading the
    /// same package twice. Nothing enforced agreement between them, and the two
    /// ways of getting it wrong both hide:</para>
    ///
    /// <list type="bullet">
    /// <item>miss validation, and a block validates differently from how it
    /// exports — worst when it validates as broken and exports fine, which
    /// tells an author their document is wrong when it is not;</item>
    /// <item>miss the skip-list, and any document importing that package aborts
    /// with "Option clash for package" — a failure that only appears on
    /// documents which happen to import it, so it survives local testing
    /// entirely.</item>
    /// </list>
    ///
    /// <para>Reading the list out of the preamble makes the first impossible and
    /// removes the hand-maintained half of the second.</para>
    ///
    /// <para><b>What this deliberately does not cover.</b> The skip-list also
    /// contains packages we do <i>not</i> load and must still refuse — typeface
    /// swappers that redefine commands amsmath owns, engine-only font loaders,
    /// and packages we shim. Those cannot be derived from a preamble that never
    /// mentions them, so they stay written down where the reason can be
    /// written down with them.</para>
    /// </remarks>
    public static IReadOnlySet<string> LoadedPackageNames => LazyLoadedPackages.Value;

    private static readonly Lazy<IReadOnlySet<string>> LazyLoadedPackages = new(() =>
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Both variants, because a package loaded for validation but not export
        // (or the reverse) is exactly the drift this is meant to prevent.
        foreach (var source in new[] { Packages, ValidationPackages })
        {
            CollectPackageNames(source, names);
        }

        // fontspec arrives only for the Unicode engines, so it is not in either
        // constant above — but an imported \usepackage{fontspec} must still be
        // skipped when we are the ones loading it.
        foreach (var engine in new[] { LatexEngine.Xelatex, LatexEngine.Lualatex })
        {
            CollectPackageNames(EngineAddendum(engine, cjk: true), names);
        }

        return names;
    });

    private static void CollectPackageNames(string preamble, HashSet<string> into)
    {
        foreach (var line in preamble.Split('\n'))
        {
            // A commented-out \usepackage is not loaded, and treating it as
            // loaded would silently drop it from an imported document.
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith('%')) continue;

            foreach (Match match in UsePackageLine().Matches(trimmed))
            {
                // One \usepackage can name several: amsmath,amssymb,amsfonts.
                foreach (var name in match.Groups["names"].Value.Split(','))
                {
                    var cleaned = name.Trim();
                    if (cleaned.Length > 0) into.Add(cleaned);
                }
            }
        }
    }

    /// <summary>
    /// <c>\usepackage</c> with optional bracketed options. The options group is
    /// non-greedy and excludes <c>]</c>, so
    /// <c>\usepackage[dvipsnames,svgnames,table]{xcolor}</c> yields
    /// <c>xcolor</c> rather than swallowing the options as a name.
    /// </summary>
    [GeneratedRegex(@"\\usepackage\s*(?:\[[^\]]*\])?\s*\{(?<names>[^}]*)\}")]
    private static partial Regex UsePackageLine();

    /// <summary>
    /// Engine-specific preamble addendum. Pdflatex gets nothing
    /// (Packages already loads inputenc/fontenc/lmodern). Lualatex
    /// and xelatex get `\usepackage{fontspec}` so blocks containing
    /// `\setmainfont{...}` (the TUG font-catalogue hook) compile
    /// instead of failing with "Undefined control sequence".
    ///
    /// fontspec automatically disables the Type-1 font setup that
    /// inputenc/fontenc/lmodern pull in — both load orders are
    /// safe with lua/xelatex (the package itself defends).
    /// </summary>
    public static string EngineAddendum(LatexEngine engine, bool cjk = false) => engine switch
    {
        LatexEngine.Lualatex or LatexEngine.Xelatex => @"% Engine: lua/xelatex — load fontspec so \setmainfont{…} works.
\usepackage{fontspec}
" + UnicodeFaces + (cjk ? CjkAddendum(engine) : ""),
        _ => "",
    };

    /// <summary>
    /// Under fontspec the default faces are Latin Modern, which has no Cyrillic: the text was dropped
    /// with a "Missing character" warning (MCP-109, LTX-34). Computer Modern Unicode looks the same and
    /// covers Latin, Cyrillic and Greek; it ships with TeX Live and is named by file, as Fandol is.
    /// A font the author chooses (the font family setting, a custom \setmainfont) comes later and wins.
    /// </summary>
    public const string UnicodeFaces =
        "\\setmainfont{cmunrm.otf}[BoldFont=cmunbx.otf,ItalicFont=cmunti.otf,BoldItalicFont=cmunbi.otf]\n"
        + "\\setsansfont{cmunss.otf}[BoldFont=cmunsx.otf,ItalicFont=cmunsi.otf,BoldItalicFont=cmunso.otf]\n"
        + "\\setmonofont{cmuntt.otf}[BoldFont=cmuntb.otf,ItalicFont=cmunit.otf,BoldItalicFont=cmuntx.otf]\n";

    // Packages that redefine what Lilia's algorithm blocks are built on (the algorithm +
    // algorithmic pair loaded in Packages): loading one aborted every compile, with or without
    // an algorithm block (MCP-44, "Command \algorithmic already defined").
    private static readonly HashSet<string> ClashingCustomPackages = new(StringComparer.Ordinal)
    {
        "algpseudocode", "algorithmicx", "algcompatible", "algpascal", "algc", "algorithm2e",
    };

    private static readonly Regex CustomNewTheorem = new(@"\\newtheorem\*?\{([A-Za-z]+)\*?\}(?:\[[^\]]*\])?\{[^}]*\}(?:\[[^\]]*\])?", RegexOptions.Compiled);

    // A \newenvironment's whole definition: {name}[n][default]{begin}{end}, nested braces balanced.
    private const string NestedBraces = @"\{(?>[^{}]+|\{(?<d>)|\}(?<-d>))*(?(d)(?!))\}";
    private static readonly Regex CustomNewEnvironment = new(
        @"\\newenvironment\*?\s*\{(?<n>[A-Za-z@*]+)\}\s*(?:\[[^\]]*\])*\s*" + NestedBraces + @"\s*" + NestedBraces, RegexOptions.Compiled);

    private static readonly Regex CustomRenewCommand = new(@"\\renewcommand\*?\s*\{?\s*\\([A-Za-z]+)\s*\}?", RegexOptions.Compiled);

    // A whole line using a command only natbib defines, its braces balanced on the line (launch-bot #161, 18 Nov 2026).
    private static readonly Regex NatbibOnlyLine = new(
        @"^[ \t]*(?<cmd>(?=[^\r\n%]*\\(?:bibsep|bibhang|bibpunct|setcitestyle|citestyle|defcitealias)(?![A-Za-z]))(?:\\%|[^{}\r\n%]|\{(?:[^{}\r\n]|\{[^{}\r\n]*\})*\})+?)[ \t]*(?<comment>%[^\r\n]*)?\r?$",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly Regex CustomUsePackage = new(
        @"\\usepackage\s*(\[[^\]]*\])?\s*\{([^}]*)\}", RegexOptions.Compiled);

    /// <summary>
    /// The author's custom preamble as emitted: a <c>\usepackage</c> of a package that clashes with
    /// Lilia's own is left out, with a comment saying why, and the rest is kept verbatim.
    /// </summary>
    public static string CustomPreambleForEmit(string? custom)
    {
        if (string.IsNullOrWhiteSpace(custom)) return "";
        // A \renewcommand of a command this class doesn't have stops the compile ("Command ... undefined"): an imported
        // moderncv CV kept moderncv's \renewcommand*{\bibliographyitemlabel}, and Lilia prints CVs on article, so the
        // whole PDF failed (the document sweep, D-018, 15 Nov 2026). A \providecommand first makes it defined; on a
        // command that exists it does nothing.
        custom = CustomRenewCommand.Replace(custom, m => $"\\providecommand{{\\{m.Groups[1].Value}}}{{}}{m.Value}");
        // A \newenvironment the class already defines stops the compile ("already defined"): an arXiv paper made for
        // IEEEtran 1.6 defined IEEEkeywords, which TeX Live's IEEEtran has (launch-bot #235, 18 Nov 2026). Only when
        // undefined, so the class's own stays.
        custom = CustomNewEnvironment.Replace(custom, m => $"\\ifcsname {m.Groups["n"].Value}\\endcsname\\else {m.Value}\\fi");
        // Lilia no longer declares an environment the author's preamble declares (TheoremEnvironmentsFor), so the author's
        // stays, shared counter and style included (launch-bot #230, 19 Nov 2026). Only where the class hasn't one already
        // (llncs's theorem, lemma…), which would stop the compile ("already defined").
        custom = CustomNewTheorem.Replace(custom, m => $"\\ifcsname {m.Groups[1].Value}\\endcsname\\else {m.Value}\\fi");
        // A natbib-only setting (\setlength{\bibsep}, \bibpunct, \setcitestyle…) applies only when natbib is loaded: an
        // imported paper's natbib is left out (the export loads it for \citep and \citet), and its \setlength{\bibsep}
        // stopped the compile, "Undefined control sequence" (18 Nov 2026, launch-bot #161).
        // The source's \theoremstyle lines (launch-bot #230) set the style of what follows: back to plain after them, so
        // Lilia's own kinds keep theirs.
        if (custom.Contains(@"\theoremstyle", StringComparison.Ordinal)) custom = custom.TrimEnd() + "\n\\theoremstyle{plain}";
        custom = NatbibOnlyLine.Replace(custom, m => $"\\ifcsname ver@natbib.sty\\endcsname{m.Groups["cmd"].Value}\\fi"
            + (m.Groups["comment"].Success ? " " + m.Groups["comment"].Value : ""));
        return CustomUsePackage.Replace(custom.Trim(), m =>
        {
            var names = m.Groups[2].Value.Split(',').Select(n => n.Trim()).Where(n => n.Length > 0).ToList();
            var clashing = names.Where(ClashingCustomPackages.Contains).ToList();
            if (clashing.Count == 0) return m.Value;
            var note = $"% [lilia] left out {string.Join(", ", clashing)}: it clashes with the algorithm and algorithmic packages Lilia's algorithm blocks use.";
            var kept = names.Where(n => !ClashingCustomPackages.Contains(n)).ToList();
            return kept.Count == 0 ? note : $"\\usepackage{m.Groups[1].Value}{{{string.Join(",", kept)}}} {note}";
        });
    }

    /// <summary>
    /// Chinese, Japanese and Korean text (<see cref="CjkText"/>): xeCJK over Fandol under xelatex,
    /// luatexja under lualatex. Fandol covers Chinese and kana; Hangul would need a Korean font
    /// this server doesn't have, and prints blank rather than failing.
    /// </summary>
    // xeCJK reads these punctuation characters as it loads; one the Unicode shims made active (·,
    // or — and … from the catalog) stops it with "Missing \endcsname". Their category codes are set
    // aside for the load and put back after, so the shims keep their meaning.
    private static readonly string[] XeCjkPunct =
        ["00B7", "2013", "2014", "2025", "2026", "2027", "2E3A", "3002", "30FB", "FF01", "FF0E", "FF1F", "FF65"];

    private static readonly string XeCjkLoad =
        "\\edef\\liliaCatcodes{" + string.Concat(XeCjkPunct.Select(h => $"\\catcode\"{h}=\\the\\catcode\"{h}\\relax")) + "}\n"
        + string.Concat(XeCjkPunct.Select(h => $"\\catcode\"{h}=12 ")) + "\n"
        + "\\usepackage{xeCJK}\n\\liliaCatcodes\n";

    public static string CjkAddendum(LatexEngine engine) => engine == LatexEngine.Lualatex
        ? "\\usepackage{luatexja-fontspec}\n"
        : XeCjkLoad + "\\setCJKmainfont{FandolSong-Regular.otf}[BoldFont=FandolSong-Bold.otf]\n"
          + "\\setCJKsansfont{FandolHei-Regular.otf}[BoldFont=FandolHei-Bold.otf]\n\\setCJKmonofont{FandolSong-Regular.otf}\n"
          // A document written for pdflatex's CJK package (\begin{CJK}{UTF8}{gbsn}…) keeps its markup:
          // under xeCJK the environment only has to pass its text through (LTX-34).
          + "\\AtBeginDocument{\\ifdefined\\CJK\\else\\newenvironment{CJK}[3][]{}{}\\fi"
          + "\\ifcsname CJK*\\endcsname\\else\\newenvironment{CJK*}[3][]{}{}\\fi"
          + "\\providecommand{\\CJKfamily}[1]{}}\n";

    /// <summary>
    /// All packages needed by the Lilia block system.
    /// Order matters: encoding → math → typography → graphics → tables → lists → code → special → links.
    /// hyperref must come before cleveref.
    /// </summary>
    /// <summary>
    /// The citation commands that only exist once natbib is loaded.
    ///
    /// <para>Plain <c>\cite</c> is deliberately absent: LaTeX defines it
    /// itself, so seeing it tells you nothing about whether natbib is
    /// needed — and loading natbib for a legacy <c>\cite</c>-only document
    /// would silently change its numeric bibliography to author-year.</para>
    /// <para>\citenum, \citealp, \citealt and the capitalised forms are natbib's too: an imported paper kept them and lost
    /// its \usepackage[numbers]{natbib}, so \citenum was undefined (launch-bot #231 retest, 19 Nov 2026).</para>
    /// </summary>
    public static readonly Regex NatbibCommandRe =
        new(@"\\(?:[Cc]ite(?:p|t|author|year|alp|alt|yearpar|fullauthor)|citenum|citetext)\*?\b", RegexOptions.Compiled);

    /// <summary>
    /// Whether any of these LaTeX sources needs natbib.
    ///
    /// <para>This lives here, next to the preamble it guards, because it did
    /// not for a long time and the two paths drifted. The exporter loaded
    /// natbib when it saw <c>\citep</c>; validation and preview did not, and
    /// used <see cref="Packages"/> unchanged. The result, observed on
    /// 2026-09-08: one document that exported a perfectly good 94 KB PDF and
    /// simultaneously failed validation with <c>! Undefined control
    /// sequence</c> — pointing at the <c>\citep</c> the export had just
    /// typeset. The author of that document then deleted their citations to
    /// satisfy the false alarm.</para>
    ///
    /// <para>Callers pass whatever they are about to compile: rendered block
    /// LaTeX where that exists, raw block text otherwise. A false positive
    /// costs one unused package; a false negative costs an undefined control
    /// sequence, so err towards loading it.</para>
    /// </summary>
    public static bool UsesNatbib(IEnumerable<string?> latexSources)
    {
        foreach (var src in latexSources)
        {
            if (!string.IsNullOrEmpty(src) && NatbibCommandRe.IsMatch(src)) return true;
        }
        return false;
    }

    private static readonly Regex MhchemCommandRe = new(@"\\ce\{", RegexOptions.Compiled);

    /// <summary>
    /// mhchem, when the text uses <c>\ce{…}</c> and the author's own packages don't load it: Lilia's
    /// preamble doesn't, so <c>\ce</c> was undefined unless a custom preamble added it (LTX-85).
    /// </summary>
    public static string MhchemLine(IEnumerable<string?> latexSources, params string?[] authorPackages)
    {
        var sources = latexSources.Where(s => !string.IsNullOrEmpty(s)).ToList();
        var lines = sources.Any(src => MhchemCommandRe.IsMatch(src!))
            && !authorPackages.Any(p => (p ?? "").Contains("mhchem", StringComparison.Ordinal))
                ? "\\usepackage[version=4]{mhchem}\n" : "";
        // Filler text: \lipsum / \blindtext in a draft (an imported template, an AI sketch) stopped the
        // compile ("Undefined control sequence") once such text went to LaTeX (#266).
        if (sources.Any(src => LipsumCommandRe.IsMatch(src!)) && !authorPackages.Any(p => (p ?? "").Contains("lipsum", StringComparison.Ordinal)))
            lines += "\\usepackage{lipsum}\n";
        if (sources.Any(src => BlindtextCommandRe.IsMatch(src!)) && !authorPackages.Any(p => (p ?? "").Contains("blindtext", StringComparison.Ordinal)))
            lines += "\\usepackage{blindtext}\n";
        // A tblr table pasted as raw LaTeX without its \usepackage stopped the LaTeX PDF ("Environment tblr
        // undefined"; the launch bot's #113 retest, 15 Nov 2026): the package comes with the table.
        if (sources.Any(src => TblrRe.IsMatch(src!)) && !authorPackages.Any(p => (p ?? "").Contains("tabularray", StringComparison.Ordinal)))
            lines += "\\usepackage{tabularray}\n";
        return lines;
    }

    private static readonly System.Text.RegularExpressions.Regex TblrRe = new(@"\\begin\s*\{(?:long|tall)?tblr\}", System.Text.RegularExpressions.RegexOptions.Compiled);

    private static readonly System.Text.RegularExpressions.Regex LipsumCommandRe = new(@"\\lipsum\b", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly System.Text.RegularExpressions.Regex BlindtextCommandRe = new(@"\\(?:[Bb]lind(?:text|document)|blindlist(?:optional)?)\b", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// Emitted <i>before</i> <see cref="Packages"/> so it precedes hyperref,
    /// which is the load order natbib documents.
    /// </summary>
    public const string Natbib = @"% natbib — author-year / textual citations (\citet, \citep, …)
\usepackage{natbib}
";

    /// <summary>
    /// <paramref name="packages"/> (<see cref="Packages"/> or <see cref="ValidationPackages"/>) for a
    /// document class. Beamer leaves setspace out: setspace rewrites the footnote machinery beamer
    /// relies on, and a slide's \footnote printed its mark but never its text (6 Oct 2026). Line
    /// spacing on a deck is written as \linespread instead (LaTeXPreambleBuilder).
    /// </summary>
    /// <summary>
    /// <see cref="Packages"/> for the engine that will compile it. Under xelatex or lualatex the
    /// pdflatex encoding stack (inputenc, T1 fontenc, lmodern) is left out: fontspec sets the fonts,
    /// and a preamble loading both read as an engine conflict to whoever opened it next, Lilia's own
    /// importer included (LaTeX coverage text.unicode, 15 Oct: a re-import held for review).
    /// </summary>
    public static string PackagesFor(LatexEngine engine) => engine is LatexEngine.Xelatex or LatexEngine.Lualatex
        ? Packages
            .Replace("\\usepackage[utf8]{inputenc}\n", "")
            .Replace("\\usepackage[T1]{fontenc}\n", "")
            .Replace("\\usepackage{lmodern}        % Latin Modern: better scaling + PDF-embedding than default Computer Modern\n", "")
        : Packages;

    public static string ForClass(string packages, string? className) =>
        IsBeamer(className)
            ? packages.Replace("\\usepackage{setspace}\n",
                "% setspace is left out for beamer: it breaks beamer's footnotes.\n")
                .Replace("\\usepackage{enumitem}\n", BeamerEnumitem)
            : Publishers.PublisherClasses.Is(className)
                ? Publishers.PublisherClasses.Packages(packages, className!)
                : packages;

    /// <summary>
    /// enumitem on beamer, with labels of its own. Loaded plainly, it takes beamer's \labelenumi as its default, which
    /// beamer defines through itself, and every numbered list stopped the PDF ("TeX capacity exceeded, grouping
    /// levels=255" at the first \item; the document sweep, B-010, 15 Nov 2026). With explicit labels, plain, nested,
    /// [start=5], [label=(\alph*)] and [nosep] lists all print, and bullets keep beamer's own.
    /// </summary>
    internal const string BeamerEnumitem = @"\usepackage{enumitem}
% beamer: enumitem's lists get labels of their own (it read beamer's self-referring \labelenumi and looped).
\setlist[enumerate,1]{label=\arabic*.}
\setlist[enumerate,2]{label=\alph*.}
\setlist[enumerate,3]{label=\roman*.}
\setlist[enumerate,4]{label=\Alph*.}
\setlist[itemize]{label=\usebeamertemplate{itemize item}}
";

    /// <summary>True for beamer (and the beamer-based classes Lilia treats as decks).</summary>
    public static bool IsBeamer(string? className) =>
        string.Equals(className?.Trim(), "beamer", StringComparison.OrdinalIgnoreCase);

    public const string Packages = @"% Encoding & fonts
\usepackage[utf8]{inputenc}
\usepackage[T1]{fontenc}
\usepackage{textcomp}
\usepackage{lmodern}        % Latin Modern: better scaling + PDF-embedding than default Computer Modern

% Math
\usepackage{amsmath,amssymb,amsfonts,amsthm}
\usepackage{mathtools}
\usepackage{mathrsfs}
\usepackage{cancel}
\usepackage{siunitx}
% bm: \bm{v} for bold maths. Added on measurement, not taste — see the note on
% LaTeXPreamble for what was measured and what was rejected.
\usepackage{bm}

% Typography
\usepackage{microtype}
\usepackage{setspace}
\usepackage{parskip}

% Graphics & floats
\usepackage{graphicx}
\usepackage{float}
\maxdeadcycles=1000  % 50 figures or tables in a row ran out of TeX's 100 passes: ""Float(s) lost"" (the document sweep, 15 Nov 2026)
\usepackage{caption}
\usepackage{subcaption}
\usepackage[dvipsnames,svgnames,table]{xcolor}    % ~200+ named colors (red/blue/… + Apricot/ForestGreen/… + DarkOrchid/MidnightBlue/…)

% Tables
\usepackage{booktabs}
\usepackage{multirow}
\usepackage{tabularx}
\usepackage{longtable}
\usepackage{array}
% threeparttablex (and threeparttable, which it loads): a table's notes print under it,
% \tnote marks in the cells (2g); ThreePartTable carries them under a longtable.
\usepackage{threeparttablex}

% Lists
\usepackage{enumitem}

% Page-break intent (P2.2). needspace provides \Needspace, used by the
% keepWithNext block attribute to reserve room after a heading so LaTeX breaks
% BEFORE it rather than stranding it at the foot of a page.
\usepackage{needspace}

% Code
\usepackage{listings}
% listings ships no JavaScript; js / ts code blocks map to this one (MCP-17).
\lstdefinelanguage{JavaScript}{
  morekeywords={async,await,break,case,catch,class,const,continue,debugger,default,delete,do,else,export,extends,false,finally,for,function,if,import,in,instanceof,let,new,null,of,return,static,super,switch,this,throw,true,try,typeof,undefined,var,void,while,with,yield},
  sensitive=true, morecomment=[l]{//}, morecomment=[s]{/*}{*/},
  morestring=[b]', morestring=[b]"", morestring=[b]`}
% Long code lines wrap at spaces, as in the .tex download: without it every code line wider than the
% column ran into the margin in Lilia's own PDF (the connector's checks, 16 Nov 2026).
\lstset{breaklines=true}

% Algorithms & pseudocode
% NOTE: we bundle algorithm + algorithmic (the legacy interface) only. The alternatives
% clash with it, so a custom preamble that loads one has it left out (CustomPreambleForEmit):
%   - algpseudocode / algorithmicx (redefines \begin{algorithmic})
%   - algorithm2e (floats compete with the algorithm package's floats)
\usepackage{algorithm}
\usepackage{algorithmic}

% Callouts & boxes
\usepackage{tcolorbox}

% NOTE: csquotes is NOT bundled. It is required by many biblatex styles but must be
% loaded AFTER babel/polyglossia so it can pick up language-specific quote styles.
% Since we don't bundle babel either, users who need csquotes must load both in
% the correct order themselves. Bundling csquotes alone would produce silent
% English-style quotes in French/German/Spanish documents.

% Legacy graphics compat — epsfig is arXiv's #4 most-used package; it wraps graphicx
\usepackage{epsfig}

% Text formatting
\usepackage{soul}
\usepackage{ulem}
\normalem
% Comment package — enables \begin{comment}...\end{comment} for the
% multi-line block-comment output from the editor's comment toggle.
% Inline comments use the TeX primitive \iffalse...\fi (no package).
\usepackage{comment}
% Epigraph package — enables \epigraph{text}{source} used by the
% blockquote block's `epigraph` variant. Loaded always so existing
% imports + the new picker both compile cleanly.
\usepackage{epigraph}

% Links & references (hyperref before cleveref).
% PassOptionsToPackage + plain usepackage avoids option-clash when an imported
% package (orcidlink, hyperxmp, etc.) pre-loaded hyperref with default options.
\PassOptionsToPackage{colorlinks=true,linkcolor=blue,citecolor=blue,urlcolor=blue}{hyperref}
\usepackage{url}
\usepackage{hyperref}
\usepackage[nameinlink]{cleveref}
" + UnicodeShims;

    /// <summary>
    /// Packages for per-block validation — uses [demo] graphicx so missing images don't fail.
    /// </summary>
    public const string ValidationPackages = @"% Encoding & fonts
\usepackage[utf8]{inputenc}
\usepackage[T1]{fontenc}
\usepackage{textcomp}
\usepackage{lmodern}        % Latin Modern: better scaling + PDF-embedding than default Computer Modern

% Math
\usepackage{amsmath,amssymb,amsfonts,amsthm}
\usepackage{mathtools}
\usepackage{mathrsfs}
\usepackage{cancel}
\usepackage{siunitx}
% bm: \bm{v} for bold maths. Added on measurement, not taste — see the note on
% LaTeXPreamble for what was measured and what was rejected.
\usepackage{bm}

% Typography
\usepackage{microtype}
\usepackage{setspace}
\usepackage{parskip}

% Graphics & floats (demo mode for validation — no real images needed)
\usepackage[demo]{graphicx}
\usepackage{float}
\usepackage{caption}
\usepackage{subcaption}
\usepackage[dvipsnames,svgnames,table]{xcolor}    % ~200+ named colors (red/blue/… + Apricot/ForestGreen/… + DarkOrchid/MidnightBlue/…)

% Tables
\usepackage{booktabs}
\usepackage{multirow}
\usepackage{tabularx}
\usepackage{longtable}
\usepackage{array}
% threeparttablex (and threeparttable, which it loads): a table's notes print under it,
% \tnote marks in the cells (2g); ThreePartTable carries them under a longtable.
\usepackage{threeparttablex}

% Lists
\usepackage{enumitem}

% Page-break intent (P2.2). needspace provides \Needspace, used by the
% keepWithNext block attribute to reserve room after a heading so LaTeX breaks
% BEFORE it rather than stranding it at the foot of a page.
\usepackage{needspace}

% Code
\usepackage{listings}
% listings ships no JavaScript; js / ts code blocks map to this one (MCP-17).
\lstdefinelanguage{JavaScript}{
  morekeywords={async,await,break,case,catch,class,const,continue,debugger,default,delete,do,else,export,extends,false,finally,for,function,if,import,in,instanceof,let,new,null,of,return,static,super,switch,this,throw,true,try,typeof,undefined,var,void,while,with,yield},
  sensitive=true, morecomment=[l]{//}, morecomment=[s]{/*}{*/},
  morestring=[b]', morestring=[b]"", morestring=[b]`}
% Long code lines wrap at spaces, as in the .tex download: without it every code line wider than the
% column ran into the margin in Lilia's own PDF (the connector's checks, 16 Nov 2026).
\lstset{breaklines=true}

% Algorithms & pseudocode
% NOTE: we bundle algorithm + algorithmic (the legacy interface) only. The alternatives
% clash with it, so a custom preamble that loads one has it left out (CustomPreambleForEmit):
%   - algpseudocode / algorithmicx (redefines \begin{algorithmic})
%   - algorithm2e (floats compete with the algorithm package's floats)
\usepackage{algorithm}
\usepackage{algorithmic}

% Callouts & boxes
\usepackage{tcolorbox}

% NOTE: csquotes is NOT bundled. It is required by many biblatex styles but must be
% loaded AFTER babel/polyglossia so it can pick up language-specific quote styles.
% Since we don't bundle babel either, users who need csquotes must load both in
% the correct order themselves. Bundling csquotes alone would produce silent
% English-style quotes in French/German/Spanish documents.

% Legacy graphics compat — epsfig is arXiv's #4 most-used package; it wraps graphicx
\usepackage{epsfig}

% Text formatting
\usepackage{soul}
\usepackage{ulem}
\normalem
% Comment package — enables \begin{comment}...\end{comment} for the
% multi-line block-comment output from the editor's comment toggle.
% Inline comments use the TeX primitive \iffalse...\fi (no package).
\usepackage{comment}
% Epigraph package — enables \epigraph{text}{source} used by the
% blockquote block's `epigraph` variant. Loaded always so existing
% imports + the new picker both compile cleanly.
\usepackage{epigraph}

% Links & references
\PassOptionsToPackage{colorlinks=true}{hyperref}
\usepackage{url}
\usepackage{hyperref}
\usepackage[nameinlink]{cleveref}
" + UnicodeShims;

    /// <summary>
    /// Maps common literal Unicode that AI-drafted / pasted prose puts directly
    /// in text (Greek letters, sub/superscripts, math operators) onto LaTeX so
    /// pdflatex doesn't fail "Unicode character γ (U+03B3) not set up for use
    /// with LaTeX". Appended to both <see cref="Packages"/> and
    /// <see cref="ValidationPackages"/>; \newunicodechar overrides are safe even
    /// where inputenc/textcomp already cover a glyph, and harmless under
    /// lua/xelatex (which handle these natively).
    /// </summary>
    public const string UnicodeShims = @"
% [lilia] Literal-Unicode → LaTeX shims (Greek, scripts, common operators)
\usepackage{newunicodechar}
% Characters LaTeX's text encoding already maps (¹ ² ³ × ÷ · ± → ←), remapped so they also work in
% maths: under pdflatex \DeclareUnicodeCharacter replaces them without the Redefining Unicode character
% warning \newunicodechar gives (2 Dec 2026, 9 warnings in every export); xelatex and lualatex have no
% such mapping, so \newunicodechar stays there.
\usepackage{iftex}
\ifPDFTeX
\DeclareUnicodeCharacter{00B9}{\ensuremath{^1}}
\DeclareUnicodeCharacter{00B2}{\ensuremath{^2}}
\DeclareUnicodeCharacter{00B3}{\ensuremath{^3}}
\DeclareUnicodeCharacter{00D7}{\ensuremath{\times}}
\DeclareUnicodeCharacter{00F7}{\ensuremath{\div}}
\DeclareUnicodeCharacter{00B7}{\ensuremath{\cdot}}
\DeclareUnicodeCharacter{00B1}{\ensuremath{\pm}}
\DeclareUnicodeCharacter{2192}{\ensuremath{\rightarrow}}
\DeclareUnicodeCharacter{2190}{\ensuremath{\leftarrow}}
\else
\newunicodechar{¹}{\ensuremath{^1}}
\newunicodechar{²}{\ensuremath{^2}}
\newunicodechar{³}{\ensuremath{^3}}
\newunicodechar{×}{\ensuremath{\times}}
\newunicodechar{÷}{\ensuremath{\div}}
\newunicodechar{·}{\ensuremath{\cdot}}
\newunicodechar{±}{\ensuremath{\pm}}
\newunicodechar{→}{\ensuremath{\rightarrow}}
\newunicodechar{←}{\ensuremath{\leftarrow}}
\fi
% Greek lowercase
\newunicodechar{α}{\ensuremath{\alpha}}
\newunicodechar{β}{\ensuremath{\beta}}
\newunicodechar{γ}{\ensuremath{\gamma}}
\newunicodechar{δ}{\ensuremath{\delta}}
\newunicodechar{ε}{\ensuremath{\epsilon}}
\newunicodechar{ϵ}{\ensuremath{\epsilon}}
\newunicodechar{ζ}{\ensuremath{\zeta}}
\newunicodechar{η}{\ensuremath{\eta}}
\newunicodechar{θ}{\ensuremath{\theta}}
\newunicodechar{ϑ}{\ensuremath{\vartheta}}
\newunicodechar{ι}{\ensuremath{\iota}}
\newunicodechar{κ}{\ensuremath{\kappa}}
\newunicodechar{λ}{\ensuremath{\lambda}}
\newunicodechar{μ}{\ensuremath{\mu}}
\newunicodechar{ν}{\ensuremath{\nu}}
\newunicodechar{ξ}{\ensuremath{\xi}}
\newunicodechar{π}{\ensuremath{\pi}}
\newunicodechar{ϖ}{\ensuremath{\varpi}}
\newunicodechar{ρ}{\ensuremath{\rho}}
\newunicodechar{σ}{\ensuremath{\sigma}}
\newunicodechar{ς}{\ensuremath{\varsigma}}
\newunicodechar{τ}{\ensuremath{\tau}}
\newunicodechar{υ}{\ensuremath{\upsilon}}
\newunicodechar{φ}{\ensuremath{\phi}}
\newunicodechar{ϕ}{\ensuremath{\varphi}}
\newunicodechar{χ}{\ensuremath{\chi}}
\newunicodechar{ψ}{\ensuremath{\psi}}
\newunicodechar{ω}{\ensuremath{\omega}}
% Greek uppercase (distinct LaTeX commands only)
\newunicodechar{Γ}{\ensuremath{\Gamma}}
\newunicodechar{Δ}{\ensuremath{\Delta}}
\newunicodechar{Θ}{\ensuremath{\Theta}}
\newunicodechar{Λ}{\ensuremath{\Lambda}}
\newunicodechar{Ξ}{\ensuremath{\Xi}}
\newunicodechar{Π}{\ensuremath{\Pi}}
\newunicodechar{Σ}{\ensuremath{\Sigma}}
\newunicodechar{Φ}{\ensuremath{\Phi}}
\newunicodechar{Ψ}{\ensuremath{\Psi}}
\newunicodechar{Ω}{\ensuremath{\Omega}}
% Greek uppercase that looks Latin (MCP-26: a capital Ε failed the compile)
\newunicodechar{Α}{\ensuremath{\mathrm{A}}}
\newunicodechar{Β}{\ensuremath{\mathrm{B}}}
\newunicodechar{Ε}{\ensuremath{\mathrm{E}}}
\newunicodechar{Ζ}{\ensuremath{\mathrm{Z}}}
\newunicodechar{Η}{\ensuremath{\mathrm{H}}}
\newunicodechar{Ι}{\ensuremath{\mathrm{I}}}
\newunicodechar{Κ}{\ensuremath{\mathrm{K}}}
\newunicodechar{Μ}{\ensuremath{\mathrm{M}}}
\newunicodechar{Ν}{\ensuremath{\mathrm{N}}}
\newunicodechar{Ο}{\ensuremath{\mathrm{O}}}
\newunicodechar{Ρ}{\ensuremath{\mathrm{P}}}
\newunicodechar{Τ}{\ensuremath{\mathrm{T}}}
\newunicodechar{Χ}{\ensuremath{\mathrm{X}}}
\newunicodechar{Υ}{\ensuremath{\Upsilon}}
\newunicodechar{ϱ}{\ensuremath{\varrho}}
% Superscripts
\newunicodechar{⁰}{\ensuremath{^0}}
\newunicodechar{⁴}{\ensuremath{^4}}
\newunicodechar{ⁿ}{\ensuremath{^n}}
\newunicodechar{⁺}{\ensuremath{^+}}
\newunicodechar{⁻}{\ensuremath{^-}}
% Subscripts
\newunicodechar{₀}{\ensuremath{_0}}
\newunicodechar{₁}{\ensuremath{_1}}
\newunicodechar{₂}{\ensuremath{_2}}
\newunicodechar{₃}{\ensuremath{_3}}
\newunicodechar{₄}{\ensuremath{_4}}
\newunicodechar{ₙ}{\ensuremath{_n}}
% Common operators / relations
\newunicodechar{−}{\ensuremath{-}}
\newunicodechar{∓}{\ensuremath{\mp}}
\newunicodechar{≤}{\ensuremath{\leq}}
\newunicodechar{≥}{\ensuremath{\geq}}
\newunicodechar{≠}{\ensuremath{\neq}}
\newunicodechar{≈}{\ensuremath{\approx}}
\newunicodechar{≡}{\ensuremath{\equiv}}
\newunicodechar{∝}{\ensuremath{\propto}}
\newunicodechar{∞}{\ensuremath{\infty}}
\newunicodechar{↔}{\ensuremath{\leftrightarrow}}
\newunicodechar{⇒}{\ensuremath{\Rightarrow}}
\newunicodechar{∂}{\ensuremath{\partial}}
\newunicodechar{∇}{\ensuremath{\nabla}}
\newunicodechar{∑}{\ensuremath{\sum}}
\newunicodechar{∏}{\ensuremath{\prod}}
\newunicodechar{∫}{\ensuremath{\int}}
\newunicodechar{√}{\ensuremath{\sqrt{}}}
\newunicodechar{∈}{\ensuremath{\in}}
\newunicodechar{∉}{\ensuremath{\notin}}
\newunicodechar{⊂}{\ensuremath{\subset}}
\newunicodechar{⊆}{\ensuremath{\subseteq}}
\newunicodechar{∪}{\ensuremath{\cup}}
\newunicodechar{∩}{\ensuremath{\cap}}
\newunicodechar{∀}{\ensuremath{\forall}}
\newunicodechar{∃}{\ensuremath{\exists}}
\newunicodechar{∅}{\ensuremath{\emptyset}}
% Ticks, crosses, warnings and stars that AI-written text puts in prose and tables (the document sweep, 15 Nov 2026:
% each was a LaTeX error and the character was dropped). U+FE0F, the invisible selector after many emoji, prints nothing.
\newunicodechar{✅}{\ensuremath{\checkmark}}
\newunicodechar{✓}{\ensuremath{\checkmark}}
\newunicodechar{✔}{\ensuremath{\checkmark}}
\newunicodechar{✗}{\ensuremath{\times}}
\newunicodechar{✘}{\ensuremath{\times}}
\newunicodechar{❌}{\ensuremath{\times}}
\newunicodechar{⚠}{\textbf{!}}
\newunicodechar{❗}{\textbf{!}}
\newunicodechar{❓}{\textbf{?}}
\newunicodechar{★}{\ensuremath{\bigstar}}
\newunicodechar{☆}{\ensuremath{\star}}
\newunicodechar{ℵ}{\ensuremath{\aleph}}
% Number sets and the script l, in neither this list nor the catalog: ℝ stopped the PDF (the document sweep, E-015, 16 Nov 2026).
\newunicodechar{ℝ}{\ensuremath{\mathbb{R}}}
\newunicodechar{ℕ}{\ensuremath{\mathbb{N}}}
\newunicodechar{ℤ}{\ensuremath{\mathbb{Z}}}
\newunicodechar{ℚ}{\ensuremath{\mathbb{Q}}}
\newunicodechar{ℂ}{\ensuremath{\mathbb{C}}}
\newunicodechar{ℍ}{\ensuremath{\mathbb{H}}}
\newunicodechar{ℙ}{\ensuremath{\mathbb{P}}}
\newunicodechar{ℓ}{\ensuremath{\ell}}
% Script capitals and symbols of the tester's linear-algebra EPUB (4 Dec 2026: ℒ, ℛ, ℰ, ∕, ⊠ each stopped the PDF), and
% the angle brackets U+2329, U+232A, U+27E8, U+27E9 (not U+3008/U+3009: CJK punctuation, which would make every
% document load the Chinese, Japanese and Korean setup): \langle in maths, after \left and \right too (so no \ensuremath there, which \left can't read:
% Missing delimiter), textcomp's in text.
\newunicodechar{ℬ}{\ensuremath{\mathscr{B}}}
\newunicodechar{ℰ}{\ensuremath{\mathscr{E}}}
\newunicodechar{ℱ}{\ensuremath{\mathscr{F}}}
\newunicodechar{ℋ}{\ensuremath{\mathscr{H}}}
\newunicodechar{ℐ}{\ensuremath{\mathscr{I}}}
\newunicodechar{ℒ}{\ensuremath{\mathscr{L}}}
\newunicodechar{ℳ}{\ensuremath{\mathscr{M}}}
\newunicodechar{ℛ}{\ensuremath{\mathscr{R}}}
\newunicodechar{℘}{\ensuremath{\wp}}
\newunicodechar{∕}{\ensuremath{/}}
\newunicodechar{⊠}{\ensuremath{\boxtimes}}
\newunicodechar{■}{\ensuremath{\blacksquare}}
\newunicodechar{♦}{\ensuremath{\blacklozenge}}
\newunicodechar{▴}{\ensuremath{\blacktriangle}}
\newunicodechar{⊈}{\ensuremath{\nsubseteq}}
\newunicodechar{⊄}{\ensuremath{\not\subset}}
\newunicodechar{〈}{\ifmmode\langle\else\textlangle\fi}
\newunicodechar{〉}{\ifmmode\rangle\else\textrangle\fi}
\newunicodechar{⟨}{\ifmmode\langle\else\textlangle\fi}
\newunicodechar{⟩}{\ifmmode\rangle\else\textrangle\fi}
\newunicodechar{️}{}
";

    /// <summary>
    /// Theorem environment declarations used by theorem blocks.
    /// Includes both numbered and unnumbered (*) variants.
    /// </summary>
    public const string TheoremEnvironments = @"\newtheorem{theorem}{Theorem}
\newtheorem{lemma}{Lemma}
\newtheorem{proposition}{Proposition}
\newtheorem{corollary}{Corollary}
\newtheorem{definition}{Definition}
\newtheorem{example}{Example}
\newtheorem{remark}{Remark}
\newtheorem{claim}{Claim}
\newtheorem{assumption}{Assumption}
\newtheorem{axiom}{Axiom}
\newtheorem{conjecture}{Conjecture}
\newtheorem{hypothesis}{Hypothesis}
\newtheorem{exercise}{Exercise}
\newtheorem{problem}{Problem}
\newtheorem{question}{Question}
\newtheorem{observation}{Observation}
\newtheorem{fact}{Fact}
\newtheorem{notation}{Notation}
\newtheorem{property}{Property}
\newtheorem*{theorem*}{Theorem}
\newtheorem*{lemma*}{Lemma}
\newtheorem*{proposition*}{Proposition}
\newtheorem*{corollary*}{Corollary}
\newtheorem*{definition*}{Definition}
\newtheorem*{example*}{Example}
\newtheorem*{remark*}{Remark}
\newtheorem*{claim*}{Claim}
\newtheorem*{assumption*}{Assumption}
\newtheorem*{axiom*}{Axiom}
\newtheorem*{conjecture*}{Conjecture}
\newtheorem*{hypothesis*}{Hypothesis}
\newtheorem*{exercise*}{Exercise}
\newtheorem*{problem*}{Problem}
\newtheorem*{question*}{Question}
\newtheorem*{observation*}{Observation}
\newtheorem*{fact*}{Fact}
\newtheorem*{notation*}{Notation}
\newtheorem*{property*}{Property}
";

    /// <summary>
    /// The theorem environments for the class actually emitted. Beamer defines theorem, lemma,
    /// corollary, definition and example itself (styled as its blocks), so redeclaring them failed
    /// every beamer compile with "Command \theorem already defined" before \begin{document}. In a
    /// beamer document each is declared only where the class has not; every other class gets
    /// <see cref="TheoremEnvironments"/> unchanged.
    /// </summary>
    public static string TheoremEnvironmentsFor(string? className, IReadOnlyDictionary<string, string>? names = null,
        string? customPreamble = null)
    {
        // beamer, and publisher classes (llncs defines theorem, lemma…), keep the ones the class defines.
        var envs = string.Equals(className?.Trim(), "beamer", StringComparison.OrdinalIgnoreCase) || Publishers.PublisherClasses.Is(className)
            ? GuardedTheoremEnvironments.Value
            : TheoremEnvironments;
        // One the document's own preamble declares is the author's, with its shared counter and \theoremstyle: Lilia's
        // came first and the author's was left out (launch-bot #230, 19 Nov 2026).
        if (!string.IsNullOrWhiteSpace(customPreamble))
        {
            var own = TheoremLineName.Matches(customPreamble).Select(m => m.Groups["env"].Value).ToHashSet(StringComparer.Ordinal);
            if (own.Count > 0)
                envs = string.Join("\n", envs.Split('\n').Where(line =>
                    TheoremLineName.Match(line) is not { Success: true } d || !own.Contains(d.Groups["env"].Value)));
        }
        // In the document's language (DocumentLanguage.TheoremNames): \newtheorem{lemma}{Lemme}.
        return names is null ? envs : TheoremName.Replace(envs, m =>
            names.TryGetValue(m.Groups["env"].Value, out var name) ? m.Groups["head"].Value + "{" + name + "}" : m.Value);
    }

    // The environment a line of Lilia's list declares: \newtheorem{lemma}… or, guarded, \@ifundefined{lemma}{\newtheorem….
    private static readonly Regex TheoremLineName = new(@"\\newtheorem\{(?<env>[A-Za-z]+)\}", RegexOptions.Compiled);

    /// <summary>Whether this preamble declares the theorem-like environment <paramref name="env"/> (numbered).</summary>
    public static bool DeclaresTheorem(string? preamble, string env) =>
        !string.IsNullOrEmpty(preamble) && System.Text.RegularExpressions.Regex.IsMatch(env, "^[A-Za-z]+$")
        && Regex.IsMatch(preamble, @"\\newtheorem\s*\{" + env + @"\}");

    private static readonly Regex TheoremName = new(@"(?<head>\\newtheorem\*?\{(?<env>[a-z]+)\*?\})\{[^}]*\}", RegexOptions.Compiled);

    private static readonly Lazy<string> GuardedTheoremEnvironments = new(() =>
        "\\makeatletter\n"
        + Regex.Replace(TheoremEnvironments, @"^(\\newtheorem\*?\{([^}]+)\}.*)$",
            m => $"\\@ifundefined{{{m.Groups[2].Value}}}{{{m.Groups[1].Value}}}{{}}", RegexOptions.Multiline)
        + "\\makeatother\n");

    /// <summary>
    /// The (lowercase, unstarred) theorem environments declared in
    /// <see cref="TheoremEnvironments"/>. The canonical set a block's
    /// theoremType may map onto.
    /// </summary>
    public static readonly HashSet<string> KnownTheoremEnvironments =
        new(StringComparer.OrdinalIgnoreCase)
        {
            "theorem", "lemma", "proposition", "corollary", "definition",
            "example", "remark", "claim", "assumption", "axiom",
            "conjecture", "hypothesis",
            // MCP-30: an exercise printed as a theorem.
            "exercise", "problem", "question", "observation", "fact", "notation", "property",
        };

    /// <summary>
    /// Normalize a block's <c>theoremType</c> to a LaTeX environment the
    /// preamble actually defines. The editor stores capitalized labels
    /// ("Theorem"), but <c>\newtheorem</c> declares lowercase envs — so
    /// <c>\begin{Theorem}</c> / <c>\setcounter{Theorem}</c> fail compilation
    /// with "No counter 'Theorem' defined". Lowercase, keep amsthm's built-in
    /// unnumbered <c>proof</c> as-is, and fall back to the always-defined
    /// <c>theorem</c> for anything unrecognized.
    /// </summary>
    public static string NormalizeTheoremEnv(string? theoremType)
    {
        var t = (theoremType ?? string.Empty).Trim().ToLowerInvariant();
        if (t.Length == 0) return "theorem";
        if (t == "proof") return "proof";
        return KnownTheoremEnvironments.Contains(t) ? t : "theorem";
    }

    // Languages the bundled `listings` package ships with. A `language=` value
    // outside this set (e.g. "text", "json", or an exotic DOCX-import name)
    // causes pdflatex to fail "Package Listings Error: Couldn't load requested
    // language." Unknown languages render as plain code (no `language` option).
    private static readonly HashSet<string> ListingsLanguages = new(StringComparer.Ordinal)
    {
        "Ada", "Assembler", "Awk", "bash", "C", "C++", "Caml", "Clean", "Cobol",
        "Csh", "CSS", "Delphi", "Eiffel", "Erlang", "Euphoria", "Fortran",
        "GCL", "Gnuplot", "Haskell", "HTML", "IDL", "inform", "Java", "JVMIS",
        "ksh", "Lisp", "Logo", "Lua", "make", "Mathematica", "Matlab",
        "Mercury", "MetaPost", "Miranda", "Mizar", "ML", "Modula-2", "MuPAD",
        "NASTRAN", "Oberon-2", "OCL", "Octave", "Oz", "Pascal", "Perl", "PHP",
        "PL/I", "Plasm", "PostScript", "POV", "Prolog", "Promela", "PSTricks",
        "Python", "R", "Reduce", "Rexx", "RSL", "Ruby", "S", "SAS", "Scilab",
        "sh", "SHELXL", "Simula", "SQL", "tcl", "TeX", "VBScript", "Verilog",
        "VHDL", "VRML", "XML", "XSLT",
    };

    // Close-enough substitutions for languages listings doesn't ship natively.
    // Values must be a canonical listings name or "" (plain, no highlighting).
    private static readonly Dictionary<string, string> ListingsAliasMap = new(StringComparer.OrdinalIgnoreCase)
    {
        ["js"] = "JavaScript", ["javascript"] = "JavaScript",
        ["ts"] = "JavaScript", ["typescript"] = "JavaScript",
        ["sh"] = "bash", ["shell"] = "bash", ["zsh"] = "bash",
        ["py"] = "Python", ["cpp"] = "C++", ["c#"] = "Java", ["csharp"] = "Java",
        ["latex"] = "TeX", ["tex"] = "TeX", ["kotlin"] = "Java",
        ["json"] = "", ["yaml"] = "", ["yml"] = "", ["toml"] = "",
        ["go"] = "", ["golang"] = "", ["rust"] = "", ["swift"] = "",
        ["solidity"] = "", ["dart"] = "", ["zig"] = "", ["elixir"] = "",
        ["markdown"] = "", ["md"] = "", ["text"] = "", ["plaintext"] = "",
        ["plain"] = "", ["txt"] = "",
    };

    /// <summary>
    /// Returns a listings-valid language name (canonical casing), or "" when the
    /// input has no safe mapping (caller then omits the <c>language=</c> option).
    /// Single source of truth shared by the export + per-block-validation paths.
    /// </summary>
    public static string NormalizeListingsLanguage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var trimmed = raw.Trim();
        if (ListingsAliasMap.TryGetValue(trimmed, out var mapped)) return mapped;
        foreach (var known in ListingsLanguages)
            if (string.Equals(known, trimmed, StringComparison.OrdinalIgnoreCase)) return known;
        return "";
    }

    /// <summary>
    /// Shims for beamer presentations: \\usetheme, \\usecolortheme, \\usefonttheme
    /// wrapped in \\IfFileExists so institution-specific themes (sintef, wildcat,
    /// Ufg, DEXPI) degrade to the default theme when their .sty isn't on the
    /// TexLive install. Also safe no-ops for \\setbeamercolor / \\setbeamertemplate.
    /// </summary>
    public const string BeamerShims = @"% Shims for beamer theme loads that may not be on the server
\makeatletter
\providecommand{\liliaSafeUseTheme}[1]{\IfFileExists{beamertheme#1.sty}{\usetheme{#1}}{\usetheme{default}}}
\providecommand{\liliaSafeUseColorTheme}[1]{\IfFileExists{beamercolortheme#1.sty}{\usecolortheme{#1}}{}}
\providecommand{\liliaSafeUseFontTheme}[1]{\IfFileExists{beamerfonttheme#1.sty}{\usefonttheme{#1}}{}}
\providecommand{\liliaSafeUseInnerTheme}[1]{\IfFileExists{beamerinnertheme#1.sty}{\useinnertheme{#1}}{}}
\providecommand{\liliaSafeUseOuterTheme}[1]{\IfFileExists{beamerouterthemeH#1.sty}{\useoutertheme{#1}}{}}% typo-safe companion kept for back-compat
\providecommand{\liliaSafeUseOutertheme}[1]{\IfFileExists{beamerouthertheme#1.sty}{\useoutertheme{#1}}{}}
\makeatother
";

    /// <summary>
    /// Shims for CV-class-specific commands (moderncv, altacv, simplehipstercv,
    /// twentysecondcv, curve). Renders as readable text so the CV's content
    /// survives the compile even when we can't honour the custom class.
    /// </summary>
    public const string CvShims = @"% Shims for common CV-class commands (defined only if missing)
\makeatletter
% Personal info — render to printable text so the content is visible.
\providecommand{\name}[2]{\noindent\textbf{\LARGE #1 #2}\par\medskip}
\providecommand{\givenname}[1]{}
\providecommand{\familyname}[1]{}
\providecommand{\born}[1]{\textit{Born:} #1 \par}
\providecommand{\address}[3]{\small #1, #2, #3 \par}
\providecommand{\phone}[2][]{\small \textsuperscript{\textperiodcentered} #2 \par}
\providecommand{\email}[1]{\small \texttt{#1} \par}
\providecommand{\homepage}[1]{\small \url{#1} \par}
\providecommand{\extrainfo}[1]{\small \textit{#1} \par}
\providecommand{\quote}[1]{\begin{quote}\small\textit{#1}\end{quote}}
\providecommand{\social}[2][]{\small [#1] #2 \par}
\providecommand{\photo}[3][]{}
% Style / theme directives — drop silently.
\providecommand{\moderncvcolor}[1]{}
\providecommand{\moderncvstyle}[1]{}
\providecommand{\nopagenumbers}{}
\providecommand{\makecvtitle}{}
\providecommand{\cvtheme}[2][]{}
% Structural CV entries — render as readable paragraphs.
\providecommand{\cvsection}[1]{\par\medskip\noindent\textbf{\Large #1}\par\smallskip}
\providecommand{\cvitem}[3][]{\noindent\textbf{#2:} #3\par}
\providecommand{\cvitemwithcomment}[4][]{\noindent\textbf{#2:} #3 \emph{(#4)}\par}
\providecommand{\cvlistitem}[2][]{\noindent $\bullet$\ #2\par}
\providecommand{\cvlistdoubleitem}[3][]{\noindent $\bullet$\ #2 \quad $\bullet$\ #3\par}
\providecommand{\cventry}[7][]{\noindent\textbf{#3}, \emph{#4} (#5) \hfill #2\par #7\par\medskip}
\providecommand{\cvdoubleitem}[5][]{\noindent\textbf{#2:} #3 \quad \textbf{#4:} #5\par}
\providecommand{\cvline}[3][]{\noindent #2 \dotfill #3\par}
\providecommand{\cvcolumns}[1]{#1}
\providecommand{\cvcolumn}[3][]{\textbf{#2}: #3}
\providecommand{\cvkeyvaluelist}[2][]{}
% Resume.cls / custom resume macros.
\providecommand{\resumeSection}[1]{\par\medskip\noindent\textbf{\Large #1}\par\smallskip}
\providecommand{\resumeItem}[1]{\noindent $\bullet$\ #1\par}
\providecommand{\resumeSubItem}[1]{\quad $-$\ #1\par}
\providecommand{\resumeEntry}[4][]{\noindent\textbf{#2} \hfill #3\par \textit{#4}\par}
\makeatother
";

    /// <summary>
    /// Shims for journal-class-specific commands and environments so documents
    /// imported from mnras / pnas / frontiers / etc. can still compile under
    /// the fallback `article` class. Each shim is a no-op or minimal rendering
    /// that won't crash the compiler.
    /// </summary>
    /// <summary>
    /// <see cref="JournalShims"/> for a class. llncs defines <c>\keywords</c> with \providecommand late
    /// (its own handles <c>\and</c> between keywords), so an earlier shim won and <c>\and</c> broke the
    /// title's table ("Misplaced \crcr", 25 Oct 2026): for llncs both keyword shims (the command and the
    /// environment, whose opening macro is also <c>\keywords</c>) are left out.
    /// </summary>
    public static string JournalShimsFor(string? className) =>
        string.Equals(Publishers.PublisherClasses.Canonical(className), "llncs", StringComparison.Ordinal)
            ? JournalShims.Replace("\\providecommand{\\keywords}[1]{\\paragraph*{Keywords:} #1}\n", "")
                // \newenvironment{keywords} defines \keywords as well, which also hid llncs's.
                .Replace("\\@ifundefined{keywords}{\\newenvironment{keywords}{\\paragraph*{Keywords:}}{}}{}\n", "")
            : JournalShims;

    public const string JournalShims = @"% Shims for common journal-class commands (defined only if missing)
\makeatletter
\providecommand{\affiliation}[1]{}
% REVTeX's \onlinecite (the number without brackets) where the class has none (launch-bot #231).
\providecommand{\onlinecite}{\cite}
\providecommand{\affil}[2][]{#2}
\providecommand{\orcidlink}[1]{}
\providecommand{\orcid}[1]{}
% ACM's author marks, which an imported acmart paper keeps in its author text (launch-bot #239).
\providecommand{\correspondingauthor}{}
\providecommand{\authornotemark}[1][]{}
% REVTeX's front matter commands, which an imported revtex paper keeps (launch-bot #238).
\providecommand{\preprint}[1]{}
\providecommand{\collaboration}[1]{}
\providecommand{\altaffiliation}[2][]{}
\providecommand{\homepage}[1]{}
\providecommand{\keywords}[1]{\paragraph*{Keywords:} #1}
\providecommand{\email}[1]{\texttt{#1}}
\providecommand{\corresp}[1]{#1}
\providecommand{\address}[1]{#1}
\providecommand{\inst}[1]{#1}
\providecommand{\institute}[1]{#1}
\providecommand{\titlerunning}[1]{}
\providecommand{\authorrunning}[1]{}
\providecommand{\offprints}[1]{}
\providecommand{\thanks}[1]{\footnote{#1}}
\@ifundefined{keywords}{\newenvironment{keywords}{\paragraph*{Keywords:}}{}}{}
\@ifundefined{affiliations}{\newenvironment{affiliations}{}{}}{}
\@ifundefined{methods}{\newenvironment{methods}{\section*{Methods}}{}}{}
\@ifundefined{highlights}{\newenvironment{highlights}{\paragraph*{Highlights}}{}}{}
% book has no abstract environment (MCP-68: a thesis's first block stopped the compile).
\@ifundefined{abstractname}{\newcommand{\abstractname}{Abstract}}{}
\@ifundefined{abstract}{\newenvironment{abstract}{\@ifundefined{chapter}{\section*{\abstractname}}{\csname chapter\endcsname*{\abstractname}}}{}}{}
% Lilia's column break: multicol's where it is loaded, the next column under twocolumn, and
% nothing in one column, where \columnbreak alone was undefined (MCP-24).
\providecommand{\liliaColumnBreak}{\ifdefined\columnbreak\columnbreak\else\if@twocolumn\newpage\fi\fi}
\makeatother
";

    /// <summary>
    /// Shims for newsletter / newspaper-class commands. The `newspaper` package
    /// depends on `yfonts.sty` (Fraktur) which isn't on vanilla texlive, so we
    /// skip loading it and no-op the macros it would have defined. Same arc as
    /// JournalShims — accept visual degradation, keep compile green.
    /// </summary>
    public const string NewspaperShims = @"% Shims for newspaper-package commands (defined only if missing)
\providecommand{\SetPaperName}[1]{}
\providecommand{\SetHeaderName}[1]{}
\providecommand{\SetPaperLocation}[1]{}
\providecommand{\SetPaperSlogan}[1]{}
\providecommand{\SetPaperPrice}[1]{}
\providecommand{\currentvolume}[1]{}
\providecommand{\currentissue}[1]{}
";

    /// <summary>
    /// Shims for Overleaf-custom calendar packages (OL-calendar-mods.sty).
    /// These are defined locally inside Overleaf and aren't on texlive, so any
    /// \renewcommand{\SundayColor}{...} etc. in imported bodies would crash on
    /// undefined control sequence. Provide defaults so the renewcommand targets
    /// exist; calendar rendering itself falls back to tikz/calendar defaults.
    /// </summary>
    public const string CalendarShims = @"% Shims for Overleaf calendar-template customisations
\providecommand{\SundayColor}{red}
\providecommand{\SaturdayColor}{red}
\providecommand{\monthcolor}{black}
\providecommand{\watermarkfile}{}
\providecommand{\dhlist}{}
";

    /// <summary>
    /// Wraps a LaTeX fragment in a minimal document for per-block validation.
    /// </summary>
    public static string WrapForValidation(string latexFragment) =>
        WrapForValidation(latexFragment, LatexEngine.Pdflatex);

    /// <summary>
    /// Engine-aware wrapper — adds fontspec when validating against a
    /// block detected as lua/xelatex, so `\setmainfont{Charter}` in the
    /// fragment compiles instead of erroring with "Undefined control
    /// sequence". The wrapper preamble mirrors the production preamble
    /// addendum from <see cref="EngineAddendum"/>.
    /// </summary>
    public static string WrapForValidation(string latexFragment, LatexEngine engine)
    {
        return $@"\documentclass{{article}}
{ValidationPackages}
{EngineAddendum(engine, CjkText.Contains(latexFragment))}{TheoremEnvironments}
\begin{{document}}
{latexFragment}
\end{{document}}";
    }
}
