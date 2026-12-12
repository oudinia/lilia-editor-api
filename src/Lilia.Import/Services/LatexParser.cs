using System.Text.RegularExpressions;
using Lilia.Import.Interfaces;
using Lilia.Import.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Import.Services;

/// <summary>
/// Parser for LaTeX files that outputs the intermediate ImportDocument model.
/// </summary>
public class LatexParser : ILatexParser
{
    /// <summary>A tabular row's cells: split at each &amp; that is neither escaped (\&amp;) nor inside braces.</summary>
    internal static string[] SplitCells(string row)
    {
        var cells = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < row.Length; i++)
        {
            var c = row[i];
            if (c == '\\') { i++; continue; }
            if (c == '{') depth++;
            else if (c == '}' && depth > 0) depth--;
            else if (c == '&' && depth == 0)
            {
                cells.Add(row[start..i]);
                start = i + 1;
            }
        }
        cells.Add(row[start..]);
        return cells.ToArray();
    }

    private static readonly string[] SupportedExtensions = [".tex"];

    // Router that resolves (name, kind) → parser-handler decision via
    // the DB-backed catalog. Stage 3 of the parser-reads-catalog
    // migration runs the router in parallel with the hardcoded HashSets
    // below — HashSets are the source of truth for behavior; router
    // is observed for drift. Divergences land in _logger so we can
    // spot when the catalog and parser disagree before the final swap.
    private readonly ITokenRouter _router;
    private readonly ILogger<LatexParser> _logger;
    /// <summary>The preamble's macros whose definition draws a picture (\timeframe → \begin{tikzpicture}…), for a loop calling one;
    /// per parse (Parse and ParseCore run synchronously on one thread; the parser is a singleton).</summary>
    [ThreadStatic] private static HashSet<string>? _pictureMacros;
    private readonly IImportTelemetrySink _telemetry;

    public LatexParser() : this(NullTokenRouter.Instance) { }

    public LatexParser(
        ITokenRouter router,
        ILogger<LatexParser>? logger = null,
        IImportTelemetrySink? telemetry = null)
    {
        _router = router ?? NullTokenRouter.Instance;
        _logger = logger ?? NullLogger<LatexParser>.Instance;
        _telemetry = telemetry ?? new NoopImportTelemetrySink();
    }

    /// <summary>
    /// Stage-3 parallel-run for KnownEnvironments lookup. Returns the
    /// HashSet answer (authoritative) but also consults the router and
    /// logs Warning on disagreement. Centralised so every call site
    /// picks up the instrumentation at once when we add more.
    /// </summary>
    private bool IsKnownEnvironment(string envName) =>
        CheckDrift(envName, "environment", "known-structural", KnownEnvironments.Contains(envName));

    /// <summary>
    /// Stage-3 parallel-run for TheoremEnvironments lookup. Same
    /// pattern — HashSet answer authoritative, router observed.
    /// </summary>
    private bool IsTheoremEnvironment(string envName) =>
        CheckDrift(envName, "environment", "theorem-like", TheoremEnvironments.ContainsKey(envName));

    /// <summary>
    /// Stage-3 parallel-run for PassThroughEnvironments lookup.
    /// </summary>
    private bool IsPassThroughEnvironment(string envName) =>
        CheckDrift(envName, "environment", "pass-through", PassThroughEnvironments.Contains(envName));

    /// <summary>
    /// Stage-3 parallel-run for PreservedInlineCommands lookup
    /// (\cite / \ref / \label / \href / \url / \footnote / …).
    /// </summary>
    private bool IsPreservedInlineCommand(string name) =>
        CheckDrift(name, "command", "inline-preserved", PreservedInlineCommands.Contains(name));

    /// <summary>
    /// Stage-3 parallel-run for CodeDisplayInlineCommands lookup
    /// (\texttt / \verb / \lstinline / \path / …).
    /// </summary>
    private bool IsCodeDisplayInlineCommand(string name) =>
        CheckDrift(name, "command", "inline-code", CodeDisplayInlineCommands.Contains(name));

    /// <summary>
    /// Stage-3 parallel-run for MarkdownInlineWrappers lookup
    /// (\textbf / \textit / \emph / \underline).
    /// </summary>
    private bool IsMarkdownInlineWrapper(string name) =>
        CheckDrift(name, "command", "inline-markdown", MarkdownInlineWrappers.ContainsKey(name));

    /// <summary>
    /// Stage-3 drift check for regex-based dispatch sites (section,
    /// citation, metadata-extract). When a regex alternation matches a
    /// specific command, we expect the catalog to have that command at
    /// the matching <paramref name="expectedHandler"/>. Only logs if
    /// the router returns null — consistent with the two-orphan
    /// semantics in <see cref="CheckDrift"/>.
    /// </summary>
    private void CheckRegexDispatchDrift(string name, string expectedHandler)
    {
        if (_router is NullTokenRouter) return;

        var routerKind = _router.HandlerKindFor(name, "command");
        if (routerKind is null)
        {
            _logger.LogWarning(
                "[TokenRouter drift] command '{Name}' regex-site[{Expected}]=<matched> router=<null> (orphan)",
                name, expectedHandler);
        }
    }

    /// <summary>
    /// Walks every parser HashSet and, for each member, asks the
    /// router what handler_kind the catalog claims. Returns the list
    /// of orphans — HashSet members with NO catalog row. Does not log.
    ///
    /// Pure function over the router state; safe to call from tests or
    /// from production-boot wrappers like <see cref="AuditCatalogAlignment"/>.
    /// </summary>
    public IReadOnlyList<string> FindCatalogOrphans()
    {
        if (_router is NullTokenRouter) return Array.Empty<string>();

        var orphans = new List<string>();

        void Check(string name, string kind, string expected)
        {
            var routerKind = _router.HandlerKindFor(name, kind);
            // Orphan = catalog has no row at all. A different non-null
            // handler_kind is multi-handler (see CheckDrift doc) and
            // not an orphan.
            if (routerKind is null)
                orphans.Add($"{kind}/'{name}' (expected {expected})");
        }

        foreach (var env in KnownEnvironments) Check(env, "environment", "known-structural");
        foreach (var env in TheoremEnvironments.Keys) Check(env, "environment", "theorem-like");
        foreach (var env in PassThroughEnvironments) Check(env, "environment", "pass-through");
        foreach (var cmd in PreservedInlineCommands) Check(cmd, "command", "inline-preserved");
        foreach (var cmd in CodeDisplayInlineCommands) Check(cmd, "command", "inline-code");
        foreach (var cmd in MarkdownInlineWrappers.Keys) Check(cmd, "command", "inline-markdown");

        return orphans;
    }

    /// <summary>
    /// Boot-time audit wrapper — calls <see cref="FindCatalogOrphans"/>
    /// and logs a single summary line at Information / Warning so
    /// operators see the alignment picture on each deploy.
    ///
    /// Meant to be called exactly once per process, after
    /// ILatexCatalogService.PreloadAsync has populated the cache.
    /// Safe to call multiple times; just repeats the log.
    /// </summary>
    public void AuditCatalogAlignment()
    {
        if (_router is NullTokenRouter) return;

        var orphans = FindCatalogOrphans();
        if (orphans.Count == 0)
        {
            _logger.LogInformation("[LatexParser] Catalog audit clean — all hardcoded HashSet members have a catalog row.");
        }
        else
        {
            _logger.LogWarning(
                "[LatexParser] Catalog audit found {Count} orphan(s) — HashSet members with no catalog row: {Orphans}",
                orphans.Count,
                string.Join(", ", orphans));
        }
    }

    /// <summary>
    /// Shared drift-detection helper. Compares a local HashSet verdict
    /// against the router's <c>handler_kind</c>. Returns the local
    /// verdict unchanged; the router is observed, never authoritative.
    ///
    /// Only two cases emit a Warning:
    /// <list type="bullet">
    ///   <item>Orphan in parser: HashSet says True, router says null
    ///   (catalog has no row for this token → catalog is lying by
    ///   omission).</item>
    ///   <item>Orphan in catalog: HashSet says False, router says the
    ///   exact expected kind (catalog claims we handle it, parser
    ///   disagrees).</item>
    /// </list>
    ///
    /// Multi-handler tokens (e.g. \cite — citation-regex primary,
    /// PreservedInlineCommands fallback) are NOT drift — the router
    /// returning a different non-null handler kind is consistent with
    /// the parser having several valid paths for the same token.
    /// </summary>
    private bool CheckDrift(string name, string kind, string expectedHandler, bool localVerdict)
    {
        if (_router is NullTokenRouter) return localVerdict;

        var routerKind = _router.HandlerKindFor(name, kind);
        var isRealDrift =
            (localVerdict && routerKind is null)                              // parser handles it, catalog doesn't
            || (!localVerdict && routerKind == expectedHandler);              // catalog claims this exact handler, parser doesn't
        if (isRealDrift)
        {
            _logger.LogWarning(
                "[TokenRouter drift] {Kind} '{Name}' hashset[{Expected}]={Local} router={RouterKind} (treating as {Decision})",
                kind, name, expectedHandler, localVerdict, routerKind ?? "<null>", localVerdict);
        }
        return localVerdict;
    }

    /// <summary>\newtheorem{env}[shared]{Printed}[within], numbered or not (\newtheorem*).</summary>
    private static readonly Regex DeclaredTheorem = new(
        @"\\newtheorem\*?\s*\{(?<env>[A-Za-z]+)\}\s*(?:\[[^\]]*\]\s*)?\{(?<printed>[^{}]*)\}", RegexOptions.Compiled);

    /// <summary>
    /// Theorem-style environments LaTeX papers use. Mapped to TheoremEnvironmentType.
    /// </summary>
    /// <summary>
    /// beamer's block, alertblock and exampleblock in a beamer deck: kept as written, title and colour, as raw LaTeX. They
    /// were unwrapped to one plain paragraph and their titles lost (launch-bot #247, 19 Nov 2026). Elsewhere (a class
    /// without them) they are still unwrapped.
    /// </summary>
    private static bool KeptBeamerBlock(ImportDocument document, string env) =>
        env is "block" or "alertblock" or "exampleblock"
        && string.Equals(document.Metadata.DocumentClass, "beamer", StringComparison.OrdinalIgnoreCase);

    private static readonly HashSet<string> AmsAuthorClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "proc-l", "tran-l", "mcom-l", "jams-l", "bull-l", "memo-l", "ecgd-l", "ert-l", "proc", "tran", "conm-p-l", "pspum-l",
    };

    private static readonly Dictionary<string, TheoremEnvironmentType> TheoremEnvironments = new(StringComparer.OrdinalIgnoreCase)
    {
        ["theorem"]     = TheoremEnvironmentType.Theorem,
        ["thm"]         = TheoremEnvironmentType.Theorem,
        ["lemma"]       = TheoremEnvironmentType.Lemma,
        ["proposition"] = TheoremEnvironmentType.Proposition,
        ["prop"]        = TheoremEnvironmentType.Proposition,
        ["corollary"]   = TheoremEnvironmentType.Corollary,
        ["cor"]         = TheoremEnvironmentType.Corollary,
        ["conjecture"]  = TheoremEnvironmentType.Conjecture,
        ["definition"]  = TheoremEnvironmentType.Definition,
        ["defn"]        = TheoremEnvironmentType.Definition,
        ["example"]     = TheoremEnvironmentType.Example,
        ["remark"]      = TheoremEnvironmentType.Remark,
        ["note"]        = TheoremEnvironmentType.Note,
        ["proof"]       = TheoremEnvironmentType.Proof,
        // NOTE: "algorithm" is handled by a dedicated parser branch that emits
        // an ImportAlgorithm element — NOT as a theorem. If you add it here
        // it gets stuffed into a theorem block with the algorithmic body as
        // raw text, which is how BG-XXX was produced.
        ["exercise"]    = TheoremEnvironmentType.Exercise,
        ["solution"]    = TheoremEnvironmentType.Solution,
        ["axiom"]       = TheoremEnvironmentType.Axiom,
    };

    /// <summary>
    /// Environments the parser handles in some way (so we don't warn on them).
    /// Compared case-insensitively.
    /// </summary>
    private static readonly HashSet<string> KnownEnvironments = new(StringComparer.OrdinalIgnoreCase)
    {
        "document", "abstract", "thebibliography",
        "equation", "align", "gather", "multline", "eqnarray",
        "lstlisting", "verbatim", "minted",
        "figure", "subfigure", "table", "tabular",
        "itemize", "enumerate", "description",
        "quote", "quotation", "verse", "displayquote",
        "center", "flushleft", "flushright",
        "algorithm", "algorithm2e", "algorithmic",
    };

    /// <summary>
    /// Environments that add styling only (line spacing, alignment, font size)
    /// — they don't introduce structure. When we encounter them we want to
    /// drop the wrapper and parse the body as if the wrapper wasn't there,
    /// so \section inside \begin{spacing} still becomes a heading block.
    ///
    /// Without this, the catch-all unknown-env rule slurps the entire body
    /// into a single embed block — e.g. SPIE's \begin{spacing}{2}...
    /// \end{spacing} wrapped the whole paper in one block.
    /// </summary>
    private static readonly HashSet<string> PassThroughEnvironments = new(StringComparer.OrdinalIgnoreCase)
    {
        "spacing", "singlespace", "doublespace", "onehalfspace",
        "center", "flushleft", "flushright", "raggedright", "raggedleft",
        "small", "footnotesize", "scriptsize", "tiny",
        "large", "Large", "LARGE", "huge", "Huge",
        "normalsize",
        // Layout wrappers — they don't introduce structure; the body
        // contains real content (paragraphs, headings, lists). Without
        // pass-through they hit the unknown-env catch-all and the whole
        // wrapped section becomes one raw embed block.
        // Added 2026-04-27 from FT-TELEMETRY-001 stage-1 flood: minipage
        // and multicols dominated the unknown_env counts. Doc-class
        // structural envs (frontmatter, letter) and language wrappers
        // (CJK*, IEEEkeywords, acronym) belong here too — same shape.
        "minipage", "multicols", "paracol", "tcolorbox",
        "frontmatter", "backmatter", "mainmatter",
        "letter",
        "IEEEkeywords", "keywords",
        "acronym", "acronyms",
        "CJK", "CJK*",
        // CV-template envs — body is a list of \cvitem / \cvevent /
        // \twentyitem children, which NormaliseCvMacros has already
        // unwrapped to markdown. Pass-through lets the parser pick
        // those up as ordinary paragraphs.
        "cvtable", "twenty", "subs",
        // Beamer slide containers — `\begin{block}{Title}body\end{block}`
        // is a callout wrapper; body is real content (paragraphs, lists,
        // figures). Pass-through emits the body as ordinary blocks; the
        // title arg gets stripped by the opener-args regex. We lose the
        // callout-name display but stop leaking the wrapper as raw
        // LaTeX in a giant embed (Beamer flood — block/alertblock/
        // exampleblock dominated unknown_env counts).
        "block", "alertblock", "exampleblock", "examples", "tblock",
        "columns", "column", "frame",
        "ex", // exercise/example wrapper from various exam classes
        // Brazilian abnTeX thesis structures — `\begin{resumo}body...`
        // wraps an abstract; `dedicatoria` / `agradecimentos` /
        // `folhaderosto` / `fichacatalografica` / `apendicesenv` /
        // `anexosenv` are all thesis-section wrappers. Body is real
        // content.
        "dedicatoria", "agradecimentos", "resumo", "folhaderosto",
        "fichacatalografica", "apendicesenv", "anexosenv",
        // Standard thesis/book structures — content wrappers.
        "titlepage", "titlingpage", "declaration", "acknowledgements",
        "abbreviations", "constants", "symbols", "appendices",
        // Tufte-LaTeX: floats/margins (we lose the side-margin layout
        // but keep the content). marginfigure/margintable/marginlisting
        // become regular figure/table content.
        "fullwidth", "docspec", "Sbox",
        // Other styled callouts — content wrappers across packages.
        "kaobox", "kaocounter", "svgraybox", "trailer", "questype",
        "important", "warning", "note", "tip",
        // Pedagogy callouts (non-theorem variants).
        "notation", "problem", "vocabulary",
        // Tracklayout helpers.
        "addmargin",
        // Poster wrapper.
        "poster",
        // Resume / CV variants.
        "rSubsection", "entrylist", "barchart",
        // Invoice template wrapper.
        "invoicetable",
        // Flood-3 catch-up: pedagogy + framed wrappers + i18n variants.
        "homeworkProblem", "question",
        "mdframed", "twothirdswidth",
        "monthCalendar", "calendar",
        "IEEEbiography", "IEEEbiographynophoto",
        "acknowledgement", // singular variant of acknowledgements
        "teorem", // Portuguese/Spanish theorem alias — body is theorem-like
        // Flood-3 second wave — tcolorbox-style callouts, framed
        // wrappers, thesis structure variants. All wrap real content.
        "talert", "texample", "tpatternbox",
        "titleframe", "outlineframe",
        "summary", // Czech-thesis abstract wrapper
        "window", // framed package (image + wrapped text)
        "instlist", // instruction list (Brazilian thesis)
        "tips", "overview", "backgroundinformation", "legaltext", "programcode",
        "body", // thesis body wrapper
        "pseudoc", // pseudocode env (treat as code-like wrapper for now)
        // Flood-3 third wave.
        "tanim", // Turkish theorem-like
        "keyword", // Elsevier elsarticle keyword wrapper
        "sciabstract", // Science journal abstract
        "tocentry", // ACS journals TOC entry
        "scheme", // chemistry scheme float
        "suppinfo", // ACS supplementary info
        "info", "warn", "tip", // pedagogy/callout (tip already had a typo `tip` vs `tips` — both safe)
        "subquestion", // exam package
        "file", "commandline", // editorial code blocks
        "refsection", // biblatex ref section
        "aenumerate", // alpha enumerate (list-like; lose styling)
        // Flood-4 last-mile.
        "recipemethods", "recipeingredients", // recipe template
        "invoice", // invoice template (different from invoicetable)
        "rem", // Spanish/Portuguese remark/theorem alias
    };

    /// <summary>
    /// Match a LaTeX command of the form <c>\name{...}</c> with balanced braces.
    /// Returns the inner content and the full matched span (start..end exclusive).
    /// </summary>
    /// <remarks>
    /// LaTeX captions, titles, and many other commands routinely contain nested
    /// commands like <c>\caption{Loss over \textbf{1000} epochs}</c>, which a
    /// naive <c>\{[^}]+\}</c> regex truncates at the first inner brace. This
    /// walker handles arbitrarily nested braces and skips brace pairs preceded
    /// by a backslash escape.
    /// </remarks>
    private static (string Inner, int Start, int End)? MatchBalanced(string text, string commandName, int searchFrom = 0)
    {
        var token = "\\" + commandName;
        var idx = text.IndexOf(token, searchFrom, StringComparison.Ordinal);
        while (idx >= 0)
        {
            var after = idx + token.Length;
            // Reject longer command names (e.g. \author when looking for \auth).
            if (after < text.Length && (char.IsLetter(text[after]) || text[after] == '*'))
            {
                idx = text.IndexOf(token, after, StringComparison.Ordinal);
                continue;
            }
            // Skip optional [ ... ] argument
            while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
            if (after < text.Length && text[after] == '[')
            {
                var bracketDepth = 1;
                after++;
                while (after < text.Length && bracketDepth > 0)
                {
                    if (text[after] == '[') bracketDepth++;
                    else if (text[after] == ']') bracketDepth--;
                    after++;
                }
            }
            while (after < text.Length && char.IsWhiteSpace(text[after])) after++;
            if (after >= text.Length || text[after] != '{')
            {
                idx = text.IndexOf(token, after, StringComparison.Ordinal);
                continue;
            }
            // Walk balanced braces.
            var depth = 1;
            var contentStart = after + 1;
            var i = contentStart;
            while (i < text.Length && depth > 0)
            {
                var c = text[i];
                if (c == '\\' && i + 1 < text.Length)
                {
                    i += 2; // escaped char — skip both
                    continue;
                }
                if (c == '{') depth++;
                else if (c == '}') depth--;
                if (depth == 0) break;
                i++;
            }
            if (depth != 0) return null;
            var inner = text.Substring(contentStart, i - contentStart);
            return (inner, idx, i + 1);
        }
        return null;
    }

    /// <inheritdoc/>
    public bool CanParse(string filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return false;

        var extension = Path.GetExtension(filePath);
        return SupportedExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase);
    }

    /// <inheritdoc/>
    public async Task<ImportDocument> ParseAsync(string filePath, LatexImportOptions? options = null)
    {
        options ??= LatexImportOptions.Default;

        if (!File.Exists(filePath))
            throw new FileNotFoundException("LaTeX file not found", filePath);

        var content = await File.ReadAllTextAsync(filePath);
        return Parse(content, filePath, options);
    }

    /// <inheritdoc/>
    public Task<ImportDocument> ParseTextAsync(string latexContent, LatexImportOptions? options = null)
    {
        options ??= LatexImportOptions.Default;
        var document = Parse(latexContent, "input.tex", options);
        return Task.FromResult(document);
    }

    private static readonly Regex EmbeddedBibFile = new(
        @"(?m)^[ \t]*\\begin\{filecontents\*?\}\s*(?:\[[^\]]*\]\s*)?\{\s*(?<name>[^{}]*?\.bib)\s*\}(?<body>[\s\S]*?)\\end\{filecontents\*?\}[ \t]*\r?\n?",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// The source without its embedded .bib files (<c>\begin{filecontents}{refs.bib}…\end{filecontents}</c>, starred or
    /// not, with or without <c>[overwrite]</c>), and their BibTeX joined, or null when it has none with an entry. Another
    /// file written this way (a .csv for a plot) is left as it was.
    /// </summary>
    internal static (string Content, string? BibTeX) TakeEmbeddedBibliography(string content)
    {
        if (content.IndexOf("filecontents", StringComparison.Ordinal) < 0) return (content, null);
        var bibs = new List<string>();
        var rest = EmbeddedBibFile.Replace(content, m =>
        {
            var body = m.Groups["body"].Value;
            if (!Regex.IsMatch(body, @"@[A-Za-z]+\s*[{(]")) return m.Value;
            bibs.Add(string.Join("\n", body.Trim('\r', '\n').Split('\n').Select(l => l.TrimEnd('\r'))).Trim());
            return "";
        });
        return bibs.Count == 0 ? (content, null) : (rest, string.Join("\n\n", bibs));
    }

    /// <summary>
    /// The front-matter commands a publisher class writes, out of the body once read into the Title
    /// block (PublisherFrontMatterReader): they leaked as paragraph text ("acmlicensed", "Computing
    /// methodologies~…") or became raw blocks (CCSXML). elsarticle's frontmatter wrapper goes, its
    /// contents (the abstract) stay.
    /// </summary>
    private string StripPublisherFrontMatter(string body, PublisherFrontMatterReader.Result front)
    {
        foreach (var env in new[] { "CCSXML", "keywords", "IEEEkeywords", "keyword" })
            body = Regex.Replace(body, @"\\begin\{" + env + @"\}.*?\\end\{" + env + @"\}", "", RegexOptions.Singleline);
        body = Regex.Replace(body, @"\\(?:begin|end)\{frontmatter\}", "");
        body = Regex.Replace(body, @"\\ccsdesc(?:\[\d+\])?\{[^{}]*\}", "");
        foreach (var line in ((front.AcmRights ?? "") + "\n" + (front.FrontExtra ?? "")).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            body = body.Replace(line, "");
        foreach (var cmd in new[] { "keywords", "email", "institute", "address", "curraddr", "urladdr", "affil", "additionalaffiliation", "orcid", "authornote", "authorsaddresses", "shortauthors", "preprint", "homepage", "collaboration", "altaffiliation" })
            body = StripBalancedCommand(body, cmd);
        // ACM's argumentless author marks travel with their author now (PublisherFrontMatterReader): left here, they printed
        // in the body after \maketitle, "Undefined control sequence" (launch-bot #239, 19 Nov 2026).
        body = Regex.Replace(body, @"\\correspondingauthor(?![A-Za-z@])\s*", "");
        body = Regex.Replace(body, @"\\authornotemark(?:\[[^\]]*\])?(?![A-Za-z@])\s*", "");
        return body;
    }

    private ImportDocument Parse(string content, string sourcePath, LatexImportOptions options)
    {
        // The paper's own macros (\newcommand{\station}…), for this parse: the parser is shared.
        var outer = OwnMacros.Value;
        OwnMacros.Value = MacrosDefinedIn(content);
        // Read before the pictures are set aside (StashTikz takes the preamble's pictures too).
        var outerPictures = _pictureMacros;
        _pictureMacros = PictureMacros(content);
        try { return ParseCore(content, sourcePath, options); }
        finally { OwnMacros.Value = outer; _pictureMacros = outerPictures; }
    }

    // ── What stays as written in text ────────────────────────────────────

    private static readonly AsyncLocal<HashSet<string>?> OwnMacros = new();

    /// <summary>siunitx's commands: Lilia's preamble loads siunitx, so <c>\SI{4}{\percent}</c> prints as written.</summary>
    private static readonly HashSet<string> SiunitxCommands = new(StringComparer.Ordinal)
    {
        "SI", "si", "num", "qty", "unit", "ang", "SIrange", "numrange", "qtyrange", "SIlist", "numlist", "qtylist",
        "qtyproduct", "numproduct", "complexnum", "complexqty", "tablenum",
    };

    // \edef, \gdef and \xdef define a macro as \def does: an \edef\tmp{…} printed "\tmp" (TeX SE 770375, 5 Dec 2026).
    private static readonly Regex MacroDefinitionStart = new(
        @"\\(?:newcommand|renewcommand|providecommand|DeclareRobustCommand)\*?\s*\{?\s*\\([A-Za-z@]+)\s*\}?\s*(?:\[[^\]]*\]\s*){0,2}|\\[egx]?def\s*\\([A-Za-z@]+)\s*(?:#\d\s*)*|\\DeclareMathOperator\*?\s*\{\s*\\([A-Za-z@]+)\s*\}\s*",
        RegexOptions.Compiled);

    private static readonly Regex Structural = new(
        @"\\item\b|\\(?:begin|end)\s*\{|(?<!\\)&|\\\\|\\(?:hline|section|subsection|chapter|cvsection)\b", RegexOptions.Compiled);

    // What a macro that only formats or lays out its argument is made of (a CV's \resumeItem: \item, bold,
    // spacing, a colon).
    private static readonly Regex FormattingOnly = new(
        @"#\d|\\(?:textcolor|color|colorbox)\s*\{[^{}]*\}|\\[vh]space\*?\s*\{[^{}]*\}|\\(?:begin|end)\s*\{[^{}]*\}(?:\[[^\]]*\])?|\\\\"
        + @"|\\(?:textbf|textit|emph|textsf|texttt|textsc|textrm|textmd|textup|textsl|underline|mbox|text|bfseries|itshape|sffamily|ttfamily|scshape"
        + @"|tiny|scriptsize|footnotesize|small|normalsize|large|Large|LARGE|huge|Huge|relax|xspace|ignorespaces|unskip"
        + @"|item|hfill|vfill|noindent|newline|linebreak|par|quad|qquad|centering|raggedright|raggedleft)\b|[{}\s:;,.|()\-–—*]",
        RegexOptions.Compiled);

    /// <summary>
    /// The commands a source defines itself that add something of their own (text, units, symbols):
    /// <c>\newcommand{\system}{\textsc{Blockwise}}</c>, <c>\newcommand{\conc}[1]{\SI{#1}{\milli\gram\per\liter}}</c>.
    /// Their uses stay as written (the custom preamble keeps the definitions): flattened, <c>\system{}</c>
    /// became nothing and <c>\conc{25}</c> a bare 25. One that only formats its argument
    /// (<c>\textsf{#1}</c>), or passes it to another of the paper's macros, still becomes its argument, so the
    /// editor shows text, not commands.
    /// </summary>
    private static HashSet<string> MacrosDefinedIn(string source)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var defined = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Match m in MacroDefinitionStart.Matches(source))
        {
            var name = m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value;
            var open = m.Index + m.Length;
            if (open >= source.Length || source[open] != '{') continue;
            var close = MatchingCloseBrace(source, open);
            if (close < 0) continue;
            defined[name] = source[(open + 1)..close];
        }
        foreach (var (name, body) in defined)
        {
            // Layout (a CV's \resumePOR: \item, a tabular*, &): flattened to its arguments as before.
            if (Structural.IsMatch(body)) continue;
            var rest = FormattingOnly.Replace(body, "");
            // Calls to the paper's other macros are forwarding, not content.
            rest = Regex.Replace(rest, @"\\([A-Za-z@]+)", m => defined.ContainsKey(m.Groups[1].Value) ? "" : m.Value);
            if (rest.Length > 0) names.Add(name);
        }
        return names;
    }

    private static int MatchingCloseBrace(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '\\') { i++; continue; }
            if (s[i] == '{') depth++;
            else if (s[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>
    /// Sets aside, as written, every use of a command whose output the text flattener must not touch:
    /// siunitx's (<c>\SI{25}{\milli\gram\per\liter}</c> came out as <c>25{\milli…</c> and stopped the
    /// compile) and the paper's own macros (<c>\station{R1}</c> became "R1", <c>\system{}</c> nothing), whose
    /// definitions the custom preamble keeps. Each use with all its <c>[…]</c> and <c>{…}</c> arguments.
    /// </summary>
    private static string SetAsideVerbatimCommands(string text, Func<string, string> stash)
    {
        var own = OwnMacros.Value;
        return StashCommandsWithArguments(text, name => SiunitxCommands.Contains(name) || own?.Contains(name) == true, stash);
    }

    private static string StashCommandsWithArguments(string text, Func<string, bool> keep, Func<string, string> stash)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            var at = text.IndexOf('\\', i);
            if (at < 0) { sb.Append(text, i, text.Length - i); break; }
            sb.Append(text, i, at - i);
            var j = at + 1;
            while (j < text.Length && (char.IsAsciiLetter(text[j]) || text[j] == '@')) j++;
            var name = text[(at + 1)..j];
            if (name.Length == 0 || !keep(name))
            {
                // Not one of them (or an escaped character): copy the backslash and what follows it.
                var end = name.Length == 0 ? Math.Min(at + 2, text.Length) : j;
                sb.Append(text, at, end - at);
                i = end;
                continue;
            }
            // Its arguments: any run of [..] and {..}, braces balanced.
            var k = j;
            while (k < text.Length && (text[k] == '[' || text[k] == '{'))
            {
                var close = text[k] == '[' ? ']' : '}';
                var depth = 0;
                var m = k;
                for (; m < text.Length; m++)
                {
                    if (text[m] == '\\') { m++; continue; }
                    if (text[m] == text[k]) depth++;
                    else if (text[m] == close && --depth == 0) break;
                }
                if (m >= text.Length) break;
                k = m + 1;
            }
            sb.Append(stash(text[at..k]));
            i = k;
        }
        return sb.ToString();
    }

    private ImportDocument ParseCore(string content, string sourcePath, LatexImportOptions options)
    {
        PublisherFrontMatterReader.Result? publisherFront = null;
        // For raw-text input ("input.tex" sentinel), default title to empty rather than the literal "input".
        var defaultTitle = sourcePath == "input.tex" ? string.Empty : Path.GetFileNameWithoutExtension(sourcePath);

        // Collapse \ifxetexorluatex / \ifxetex / \ifluatex / \ifpdftex
        // conditional preamble blocks to their pdflatex branch. Our compile
        // stack is pdflatex only — picking the else (or false) branch drops
        // fontspec/unicode-math loads that would otherwise abort compilation.
        content = StripXeLuaConditionals(content);

        // A .bib the source writes itself (filecontents, as TeX Stack Exchange examples do): its entries are the document's
        // bibliography, not text. They were dropped with the preamble, so every citation printed ??? (TeX SE 770389, 5 Dec 2026).
        (content, var embeddedBib) = TakeEmbeddedBibliography(content);

        // TikZ pictures are kept verbatim, comments and all: each is swapped for a
        // placeholder before anything below rewrites the source (comment stripping,
        // the \def / \newcommand strips, \( \) to $), and put back where it becomes a
        // figure (or, anywhere else, back into whatever text it sat in). See TikzFigure.
        var tikz = new List<string>();
        content = StashTikz(content, tikz);

        // \verb|…| is text, not LaTeX: read as LaTeX, \verb|\end{document}| ended the import and \verb+\section{#1}+ became a
        // heading (launch-bot #222, 18 Nov 2026). Each is set aside before anything reads the source and comes back as a
        // code span (`…`, printed as typed) in whatever text it sat in; verbatim and listing environments keep theirs.
        var verbs = new List<string>();
        content = StashVerb(content, verbs);
        // A \texttt holding only printable escapes is code as printed: {\char'134}begin printed "\char92 begin", the
        // character code set aside as LaTeX inside what became a code span (launch-bot #245, 19 Nov 2026).
        content = StashPrintedTexttt(content, verbs);

        // % comments are not content. Nothing removed them, so a trailing
        // "% note to self" imported as paragraph text and exported as a
        // printed "\% note to self". Verbatim-like bodies, \verb and URL
        // arguments keep their percent signs.
        content = StripComments(content);
        // The comment package's environment is a comment too: a thesis template's commented-out title page was kept as a
        // raw LaTeX block (2 Dec 2026).
        content = Regex.Replace(content, @"\\begin\{comment\}[\s\S]*?\\end\{comment\}[ \t]*", "");

        // A reviewer's \todo notes aren't the paper: "Body text.\todo{a note}" printed "Body text.a note" (launch-bot
        // #204, 18 Nov 2026). \todo[…]{…}, \missingfigure[…]{…} and \listoftodos go, like comments.
        content = StripReviewNotes(content);

        // A group of the body that opens with a definition, {\let\cancel\bcancel …}, is kept as written, braces and all, in
        // the text it sits in (LatexDefinitions.LocalGroups): its definition was stripped here and lifted into the preamble,
        // so it applied to the whole document (11 Dec 2026, the blog's bcancel example). Set aside like a \verb, before the
        // definition strips below, and back in its text at the end.
        content = StashLocalGroups(content, verbs);

        // Batch A coverage — normalise well-known environment variants to
        // their kernel equivalents so the rest of the parser doesn't need
        // special cases for each. Cheap regex rewrites; the catalog rows
        // for these tokens get upgraded from partial/shimmed → full.
        content = NormaliseCoverageEnvironments(content);

        // CV-template macros — unwrap the common moderncv/altacv/cv-templates
        // commands to plain markdown so they round-trip through the editor
        // instead of leaking as raw \cmd in block text. Each \cvX{...}{...}
        // becomes `**field1** — field2 — …` then the rest of the parser
        // treats them as ordinary paragraphs / list items.
        // moderncv (the launch bot's #112): \cventry and \makecvtitle become CV blocks after the parse; moderncv's
        // two-argument \cvitem family becomes text. Before the generic CV macros, which read \cvitem as four arguments.
        var isModernCv = ModernCv.Is(content);
        if (isModernCv) content = ModernCv.Mark(content);
        // The "resume" template family (Jake's resume and forks): its own macros as CV entries (the document sweep, D-013, D-014).
        var isResume = !isModernCv && ResumeTemplate.Is(content);
        if (isResume) content = ResumeTemplate.Mark(content);
        // AltaCV and maltacv: their own macros as CV entries, the header as Personal information (the document sweep, V-009, V-016).
        var isAltaCv = !isModernCv && !isResume && AltaCv.Is(content);
        var altaHeader = isAltaCv ? AltaCv.ReadHeader(content) : null;
        if (isAltaCv) content = AltaCv.Mark(content);
        // SixtySecondsCV: its four-argument \cvitem as CV entries, the preamble's \cvname… as Personal information (V-020).
        var isSixty = !isModernCv && !isResume && !isAltaCv && SixtySecondsCv.Is(content);
        var sixtyHeader = isSixty ? SixtySecondsCv.ReadHeader(content) : null;
        if (isSixty) content = SixtySecondsCv.Mark(content);
        // Twenty Seconds CV and its forks: \twentyitem as CV entries, the preamble's \cvname… as Personal information (V-011).
        var isTwenty = !isModernCv && !isResume && !isAltaCv && !isSixty && TwentySecondsCv.Is(content);
        var twentyHeader = isTwenty ? TwentySecondsCv.ReadHeader(content) : null;
        if (isTwenty) content = TwentySecondsCv.Mark(content);
        // The simple hipster CV: \simpleheader as Personal information, \cvevent and \cvdegree as CV entries (D-015, V-015).
        var isHipster = !isModernCv && !isResume && !isAltaCv && !isSixty && !isTwenty && HipsterCv.Is(content);
        var hipsterHeader = isHipster ? HipsterCv.ReadHeader(content) : null;
        if (isHipster) content = HipsterCv.Mark(content);
        // A CV's \smallskip, \medskip and \bigskip separate its entries and go with its other separators. In any other
        // document they are the author's spacing, kept where they stand (11 Dec 2026): they were dropped from every document.
        var cvLike = isModernCv || isResume || isAltaCv || isSixty || isTwenty || isHipster
            || Regex.IsMatch(content, @"\\(?:cv[A-Za-z]+|divider|switchcolumn|sepspace)(?![A-Za-z@])");
        content = NormaliseCvMacros(content, cvLike);

        // Collapse \verb<delim>...<delim> / \lstinline / \mintinline
        // early so the structural dispatcher below doesn't accidentally
        // match \section / \begin inside a verb body. Without this,
        // input like `\verb+\section{x}+` was split into a bogus
        // heading. Converting to backtick-wrapped code keeps the
        // content visible and structurally inert.
        content = CollapseVerbInlines(content);

        var document = new ImportDocument
        {
            SourcePath = sourcePath,
            Title = defaultTitle
        };

        // Extract document title from \title{} with balanced-brace matching so nested
        // commands like \title{Foo \LaTeX{} Bar} survive.
        var titleWritten = false;
        if (options.ExtractDocumentTitle)
        {
            var titleMatch = MatchBalanced(content, "title");
            if (titleMatch.HasValue)
            {
                titleWritten = true;
                CheckRegexDispatchDrift("title", "metadata-extract");
                // The title is plain text in the editor: a character escaped for LaTeX ("Notes \#221") is the character
                // itself. The exports escape it again (launch-bot #221 retest, 28 Nov 2026: the title block showed "\#221").
                document.Title = UnescapeLatexSpecials(StripInlineCommandsForPlainText(WithoutTypeSwitches(titleMatch.Value.Inner)));
                // amsart's document-level note, a \thanks after \title and before the first \author (funding, a preliminary
                // version with its \cite): the title's own. It was dropped with the body's stray \thanks (launch-bot #249,
                // 19 Nov 2026).
                var firstAuthor = content.IndexOf(@"\author", titleMatch.Value.End, StringComparison.Ordinal);
                var frontEnd = firstAuthor >= 0 ? firstAuthor : content.IndexOf(@"\maketitle", titleMatch.Value.End, StringComparison.Ordinal);
                for (var from = titleMatch.Value.End;
                     frontEnd > from && MatchBalanced(content, "thanks", from) is { } note && note.Start < frontEnd;
                     from = note.End)
                    document.Title = $"{document.Title} \\thanks{{{Regex.Replace(note.Inner, @"\s+", " ").Trim()}}}";
            }
        }

        // CV preamble personal info — captured before the main element walk
        // so a later personalInfo/avatar block can draw on it.
        ExtractCvPreambleMetadata(content, document);

        // Extract author if present
        var authorMatch = MatchBalanced(content, "author");
        if (authorMatch.HasValue)
        {
            CheckRegexDispatchDrift("author", "metadata-extract");
            // On one line, as the title editor writes it: "Ann Author \and Bob Author\\Example University" (launch-bot #143,
            // 17 Nov 2026). A source line break inside \author is a space; \\ and \and stay the separators.
            document.Metadata.Author = Regex.Replace(
                // Not \s: a tie, kept as a no-break space (U+00A0, Ties), is one (11 Dec 2026).
                Regex.Replace(StripInlineCommandsForPlainText(authorMatch.Value.Inner), @"[ \t\r\n]+", " "),
                @"\s*\\\\\s*", @"\\");
        }

        // acmart's, REVTeX's and amsart's short title, \title[short]{full}: the same running head (launch-bot #246, 19 Nov 2026).
        if (Regex.Match(content, @"\\title\s*\[(?<short>[^\]]*)\]\s*\{") is { Success: true } shortTitle
            && shortTitle.Groups["short"].Value.Trim() is { Length: > 0 } shortText)
            document.Metadata.TitleRunning = Regex.Replace(shortText, @"\s+", " ");
        // The source's own theorem-like environments (launch-bot #230, 19 Nov 2026): \begin{rem} was dropped to bare text, and
        // \begin{prop} became Lilia's proposition with a counter of its own.
        foreach (Match decl in DeclaredTheorem.Matches(content))
        {
            var envName = decl.Groups["env"].Value;
            if (envName == "proof" || document.Metadata.DeclaredTheorems.ContainsKey(envName)) continue;
            var printed = decl.Groups["printed"].Value.Trim();
            document.Metadata.DeclaredTheorems[envName] =
                Enum.TryParse<TheoremEnvironmentType>(printed, ignoreCase: true, out var kind) && kind != TheoremEnvironmentType.Algorithm
                    ? kind
                    : TheoremEnvironments.TryGetValue(envName, out var known) ? known : TheoremEnvironmentType.Theorem;
        }

        // llncs running heads go to the Title block, not the body (launch-bot #203, 18 Nov 2026).
        if (MatchBalanced(content, "titlerunning") is { } titleRunning)
            document.Metadata.TitleRunning = Regex.Replace(titleRunning.Inner, @"\s+", " ").Trim();
        if (MatchBalanced(content, "authorrunning") is { } authorRunning)
            document.Metadata.AuthorRunning = Regex.Replace(authorRunning.Inner, @"\s+", " ").Trim();
        // acmart's running authors, \renewcommand{\shortauthors}{…} (launch-bot #219).
        else if (Regex.Match(content, @"\\renewcommand\s*\{?\s*\\shortauthors\s*\}?\s*\{") is { Success: true } shortAuthors
                 && ExtractBraceBody(content, shortAuthors.Index + shortAuthors.Length - 1) is { } shortBody)
            document.Metadata.AuthorRunning = Regex.Replace(shortBody.Content, @"\s+", " ").Trim();

        // Extract \date{} if present.
        var dateMatch = MatchBalanced(content, "date");
        if (dateMatch.HasValue)
        {
            CheckRegexDispatchDrift("date", "metadata-extract");
            document.Metadata.Date = StripInlineCommandsForPlainText(dateMatch.Value.Inner);
        }

        // Extract \documentclass[options]{class} and split the options blob
        // into structured columns (font size, paper size, columns) so the
        // create flow can land them on Document.* directly. Anything not
        // recognised stays in DocumentClassOptions verbatim — see
        // ClassOptionsParser for the recognised-token list and rationale.
        var docClassMatch = Regex.Match(content, @"\\documentclass(?:\[([^\]]*)\])?\{([^}]+)\}");
        if (docClassMatch.Success)
        {
            document.Metadata.DocumentClass = docClassMatch.Groups[2].Value.Trim();
            // An AMS author-package class (proc-l, tran-l…) isn't in TeX Live: read and written as amsart, which has its
            // \specialsection, \address, \subjclass and \dedicatory. It fell back to article, which has none of them
            // (launch-bot #243, 19 Nov 2026).
            if (AmsAuthorClasses.Contains(document.Metadata.DocumentClass)) document.Metadata.DocumentClass = "amsart";
            if (docClassMatch.Groups[1].Success)
            {
                var rawOptions = docClassMatch.Groups[1].Value.Trim();
                document.Metadata.RawClassOptions = rawOptions;
                var parsed = ClassOptionsParser.Parse(rawOptions);
                document.Metadata.FontSize = parsed.FontSize;
                document.Metadata.PaperSize = parsed.PaperSize;
                document.Metadata.Columns = parsed.Columns;
                document.Metadata.DocumentClassOptions = parsed.RemainingOptions;
            }
        }

        // A publisher paper's front matter (Overleaf import, 25 Oct 2026): authors with their
        // affiliations and emails, keywords, ACM's CCS concepts and rights block, read the class's own
        // way instead of being stripped (affiliations) or leaking into the body (\email, \keywords…).
        publisherFront = PublisherFrontMatterReader.Read(content, document.Metadata.DocumentClass);
        if (publisherFront is not null)
        {
            if (publisherFront.Authors.Count > 0) document.Metadata.Author = publisherFront.AuthorText;
            // amsart's and REVTeX's title \thanks is now the first author's note (PublisherFrontMatterReader): not in the
            // title, which names the document (launch-bot #143 retest, 18 Nov 2026).
            if (publisherFront.Authors.Count > 0 && PublisherFrontMatterReader.KeepsNotes(document.Metadata.DocumentClass)
                && document.Title is { } t && t.Contains(@"\thanks", StringComparison.Ordinal))
                document.Title = StripBalancedCommand(t, "thanks").Trim();
            if (publisherFront.Keywords.Count > 0) document.Metadata.Keywords = string.Join(", ", publisherFront.Keywords);
            document.Metadata.AcmCcs = publisherFront.AcmCcs;
            document.Metadata.AcmRights = publisherFront.AcmRights;
            document.Metadata.FrontExtra = publisherFront.FrontExtra;
        }

        // Extract all \usepackage[...]{name1,name2,...} references.
        foreach (Match pkgMatch in Regex.Matches(content, @"\\usepackage(?:\[([^\]]*)\])?\{([^}]+)\}"))
        {
            var pkgOptions = pkgMatch.Groups[1].Success ? pkgMatch.Groups[1].Value.Trim() : null;
            var names = pkgMatch.Groups[2].Value.Split(',');
            foreach (var rawName in names)
            {
                var name = rawName.Trim();
                if (name.Length == 0) continue;
                document.Metadata.Packages.Add(new LatexPackageReference { Name = name, Options = pkgOptions });
            }
        }

        // Extract bibliography style.
        var bibStyleMatch = Regex.Match(content, @"\\bibliographystyle\{([^}]+)\}");
        if (bibStyleMatch.Success)
        {
            document.Metadata.BibliographyStyle = bibStyleMatch.Groups[1].Value.Trim();
        }

        // Extract page-layout package metadata.
        // \usepackage[opts]{geometry} → record opts so margins/papersize survive round-trip.
        var geometryMatch = Regex.Match(content, @"\\usepackage\[([^\]]*)\]\{geometry\}");
        if (geometryMatch.Success)
        {
            document.Metadata.GeometryOptions = geometryMatch.Groups[1].Value.Trim();
        }
        // \geometry{margin=1in,...} (alternative form, sometimes used after \usepackage{geometry})
        var geometryAltMatch = Regex.Match(content, @"\\geometry\{([^}]+)\}");
        if (geometryAltMatch.Success && string.IsNullOrEmpty(document.Metadata.GeometryOptions))
        {
            document.Metadata.GeometryOptions = geometryAltMatch.Groups[1].Value.Trim();
        }

        // \usepackage{titlesec} (no options needed — the customizations live in \titleformat
        // and \titlespacing commands which we don't currently round-trip).
        if (Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{titlesec\}"))
        {
            document.Metadata.UsesTitlesec = true;
            document.Warnings.Add(new ImportWarning
            {
                Type = ImportWarningType.UnsupportedElement,
                Message = "Package 'titlesec' loaded — custom section formatting commands (\\titleformat, \\titlespacing) are recorded but not applied at render time. Sections will use Lilia's defaults.",
            });
        }

        // Extract line-spacing setting from the setspace package.
        // We look in both the preamble and the document body.
        if (Regex.IsMatch(content, @"\\doublespacing\b"))
            document.Metadata.LineSpacing = "double";
        else if (Regex.IsMatch(content, @"\\onehalfspacing\b"))
            document.Metadata.LineSpacing = "onehalf";
        else if (Regex.IsMatch(content, @"\\singlespacing\b"))
            document.Metadata.LineSpacing = "single";
        else
        {
            var setStretchMatch = Regex.Match(content, @"\\setstretch\{([^}]+)\}");
            if (setStretchMatch.Success)
                document.Metadata.LineSpacing = setStretchMatch.Groups[1].Value.Trim();
        }

        // Extract fancyhdr usage — record the raw setup commands for round-trip.
        if (Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{fancyhdr\}") ||
            Regex.IsMatch(content, @"\\pagestyle\{fancy\}"))
        {
            document.Metadata.UsesFancyhdr = true;
            // Collect all fancyhdr setup lines as a passthrough block.
            var fancyLines = Regex.Matches(content,
                @"\\(?:pagestyle|fancyhf|fancyhead|fancyfoot|renewcommand\s*\{\\headrulewidth\}|renewcommand\s*\{\\footrulewidth\})[^\n]*");
            if (fancyLines.Count > 0)
                document.Metadata.FancyhdrSource = string.Join("\n", fancyLines.Select(m => m.Value.Trim()));
        }

        // ── Compatibility-trap warnings ────────────────────────────────
        // These don't fail compilation but produce silent rendering bugs
        // (wrong refs, wrong captions, wrong quotes, wrong fonts). We warn so
        // users know where to look when their imported doc renders oddly.
        DetectLatexCompatTraps(content, document);

        // \usepackage[lang]{babel} or \usepackage[lang]{polyglossia}
        // The last language in the option list is conventionally the primary one.
        var babelMatch = Regex.Match(content, @"\\usepackage\[([^\]]*)\]\{(?:babel|polyglossia)\}");
        if (babelMatch.Success)
        {
            var langs = babelMatch.Groups[1].Value.Split(',').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
            if (langs.Count > 0)
            {
                document.Metadata.Language = langs[^1]; // last = primary by convention
            }
        }
        // polyglossia also supports \setdefaultlanguage{french}
        var polyMatch = Regex.Match(content, @"\\setdefaultlanguage\{([^}]+)\}");
        if (polyMatch.Success && string.IsNullOrEmpty(document.Metadata.Language))
        {
            document.Metadata.Language = polyMatch.Groups[1].Value.Trim();
        }

        // Warn about packages the editor can't fully emulate at render time.
        // These produce valid documents but visual output will differ from a local pdflatex run.
        var knownLimitedPackages = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // tikz and pgfplots are not here: a picture imports as a TikZ figure, kept
            // verbatim and drawn by the same TeX (TikzFigure). circuitikz has its own environment.
            "circuitikz", "pst-plot",
            "algorithmic", "algorithm2e",
            "biblatex", // we handle thebibliography but not biblatex's \printbibliography
            "listings",  // we parse lstlisting bodies but syntax-highlighting options are ignored
        };
        foreach (var pkg in document.Metadata.Packages)
        {
            // A package that loads biblatex itself (biblatex-chicago): the import keeps the citations (in natbib's form) and the
            // bibliography, and the PDF prints them with natbib and BibTeX, so the package's own style is not what prints. The
            // review said "Clean parse" (TeX SE 770389, 5 Dec 2026).
            if (pkg.Name.StartsWith("biblatex-", StringComparison.Ordinal))
            {
                document.Warnings.Add(new ImportWarning
                {
                    Type = ImportWarningType.UnsupportedElement,
                    Message = $"Package '{pkg.Name}' loads biblatex, which Lilia does not use: the citations and the bibliography are kept, " +
                              $"but the PDF prints them with natbib and BibTeX in Lilia's style, not in {pkg.Name}'s style with Biber.",
                });
                continue;
            }
            if (knownLimitedPackages.Contains(pkg.Name))
            {
                document.Warnings.Add(new ImportWarning
                {
                    Type = ImportWarningType.UnsupportedElement,
                    Message = $"Package '{pkg.Name}' has limited editor support — import will preserve content but rendering may differ from pdflatex output.",
                });
            }
        }
        if (!string.IsNullOrEmpty(document.Metadata.DocumentClass)
            && string.Equals(document.Metadata.DocumentClass, "beamer", StringComparison.OrdinalIgnoreCase))
        {
            document.Warnings.Add(new ImportWarning
            {
                Type = ImportWarningType.UnsupportedElement,
                Message = "Beamer presentations are not fully supported — frames will import as sections and overlays will be flattened.",
            });
        }

        // Extract content between \begin{document} and \end{document} if requested
        var documentContent = content;
        if (options.OnlyDocumentContent)
        {
            var documentMatch = Regex.Match(content, @"\\begin\{document\}([\s\S]*?)\\end\{document\}", RegexOptions.Singleline);
            if (documentMatch.Success)
            {
                documentContent = documentMatch.Groups[1].Value;
            }
        }

        // An abstract and \keywords set in the preamble, as the Overleaf article template (olplainarticle) does, for the class
        // to print at \maketitle: both were dropped, as only the body was read (launch-bot #232, 19 Nov 2026). The abstract goes
        // first in the body (the document's abstract block), unless the body has its own; the keywords become the title's,
        // unless the publisher front matter set them.
        if (options.OnlyDocumentContent && LatexDefinitions.DocumentStart(content) is var bodyAt and > 0)
        {
            var preamble = Regex.Replace(content[..bodyAt], @"(?<!\\)%[^\n]*", "");
            if (!Regex.IsMatch(documentContent, @"\\begin\{abstract\}")
                && Regex.Match(preamble, @"\\begin\{abstract\}[\s\S]*?\\end\{abstract\}") is { Success: true } preambleAbstract)
                documentContent = preambleAbstract.Value + "\n" + documentContent;
            if (string.IsNullOrWhiteSpace(document.Metadata.Keywords)
                && Regex.Match(preamble, @"\\keywords\s*\{((?:[^{}]|\{[^{}]*\})*)\}") is { Success: true } preambleKeywords
                && preambleKeywords.Groups[1].Value.Trim() is { Length: > 0 } keywords)
                document.Metadata.Keywords = Regex.Replace(keywords, @"\s+", " ");
        }
        // \flushbottom and \raggedbottom are page layout; the template's \flushbottom printed as a paragraph (launch-bot #232).
        // The source's own heading macros (\Chapter[short]{long} built on \chapter*) read as the heading they make, and a
        // Project Gutenberg book's header, credits and licence (PGtext) moved to one section at the end (3 Dec 2026).
        documentContent = GutenbergBook.ExpandHeadingMacros(documentContent, content);
        // The tester's Gutenberg slices (4 Dec 2026), whatever the source: \iffalse … \fi is dead code (a book's commented-out
        // contents came in as raw blocks with paragraphs between); \texorpdfstring{TeX}{plain} is its TeX (a heading read
        // "The abcabc conjecture"); \phantomsection and \pdfbookmark are the PDF's bookmarks ("\phantomsection
        // Boilerplate{Boilerplate}"); a macro of the preamble that places an image (\Graphic{010.png}{x}) is what it
        // places, not its arguments as text.
        documentContent = DeadCode(documentContent, document);
        documentContent = GutenbergBook.TexOrPdfString(documentContent);
        documentContent = GutenbergBook.ProofreadersMacros(documentContent);
        documentContent = GutenbergBook.ExpandImageMacros(documentContent, content);
        // A layout macro wrapped around displays (\BindMath{\begin{DPalign*}…}, 4 Dec 2026) gives way to what it holds: split
        // into blocks, its opening brace was left in a paragraph and the PDF stopped ("File ended while scanning use of \BindMath").
        documentContent = GutenbergBook.UnwrapBlockArguments(documentContent, content, document);
        documentContent = GutenbergBook.TexLineLayout(documentContent);
        if (GutenbergBook.Is(documentContent))
            documentContent = GutenbergBook.Prepare(documentContent, document,
                Lilia.Core.Models.HeadingCommands.HasChapters(document.Metadata.DocumentClass) || Regex.IsMatch(documentContent, @"\\chapter\*?\s*[\[{]"));
        documentContent = Regex.Replace(documentContent, @"\\(?:flushbottom|raggedbottom)(?![A-Za-z@])\s*", "");

        // P0-8: strip preamble/metadata commands from the body so they don't leak into
        // the first paragraph block. Done AFTER the \begin{document} extraction so we
        // also catch papers that put \title/\author inside the document body.
        documentContent = StripBalancedCommand(documentContent, "title");
        documentContent = StripBalancedCommand(documentContent, "author");
        documentContent = StripBalancedCommand(documentContent, "date");
        documentContent = StripBalancedCommand(documentContent, "thanks");
        documentContent = StripBalancedCommand(documentContent, "affil");
        documentContent = StripBalancedCommand(documentContent, "affiliation");
        // REVTeX's second affiliation: front matter too (PublisherFrontMatterReader puts it on its author as a \thanks). It was
        // flattened into a loose "E-mail: …" paragraph under the abstract (launch-bot #143, 17 Nov 2026).
        documentContent = StripBalancedCommand(documentContent, "altaffiliation");
        documentContent = StripBalancedCommand(documentContent, "titlerunning");
        documentContent = StripBalancedCommand(documentContent, "authorrunning");
        if (publisherFront is not null) documentContent = StripPublisherFrontMatter(documentContent, publisherFront);

        // Also strip preamble commands that the metadata pass already captured so
        // they don't get dumped into the body as raw text.
        documentContent = Regex.Replace(documentContent, @"\\documentclass(?:\[[^\]]*\])?\{[^}]+\}", "");
        documentContent = Regex.Replace(documentContent, @"\\usepackage(?:\[[^\]]*\])?\{[^}]+\}", "");
        documentContent = Regex.Replace(documentContent, @"\\bibliographystyle\{[^}]+\}", "");
        documentContent = Regex.Replace(documentContent, @"\\bibliography\{[^}]+\}", "");
        // biblatex forms — \addbibresource{refs.bib} declares the database
        // (the .bib itself is ingested by the project extractor's Bib pass)
        // and \printbibliography[...] prints it. Strip both so neither leaks
        // into the body as raw text.
        documentContent = Regex.Replace(documentContent, @"\\addbibresource(?:\[[^\]]*\])?\{[^}]+\}", "");
        documentContent = Regex.Replace(documentContent, @"\\printbibliography(?:\[[^\]]*\])?", "");

        // \newtheorem / \newcommand / \renewcommand / \newenvironment —
        // preamble macros that don't translate to any block. Without
        // these strips, the generic command-flattener downstream eats
        // `\new` and leaks the rest as paragraph text — e.g.
        // `\newtheorem{theorem}{Theorem}[section]` becomes a paragraph
        // reading "theorem{Theorem}[section]".
        documentContent = Regex.Replace(documentContent, @"\\newtheorem\*?\s*\{[^}]*\}\s*(?:\[[^\]]*\]|\{[^}]*\})*", "");
        documentContent = Regex.Replace(documentContent, @"\\(?:re)?newcommand\*?\s*\{[^}]*\}\s*(?:\[[^\]]*\])*\s*\{(?:[^{}]|\{[^{}]*\})*\}", "");
        documentContent = Regex.Replace(documentContent, @"\\newenvironment\*?\s*\{[^}]*\}\s*(?:\[[^\]]*\])*\s*\{(?:[^{}]|\{[^{}]*\})*\}\s*\{(?:[^{}]|\{[^{}]*\})*\}", "");
        // \def\name{…}, \theoremstyle{…} and \DeclareMathOperator — also
        // definitions, not text. They leaked as "\defour method" and a stray
        // "definition" paragraph. (LatexPreambleExtractor carries the macro
        // definitions onto the document's custom preamble.)
        documentContent = Regex.Replace(documentContent, @"\\def\s*\\[A-Za-z@]+\s*(?:#\d)*\s*\{(?:[^{}]|\{[^{}]*\})*\}", "");
        documentContent = Regex.Replace(documentContent, @"\\theoremstyle\s*\{[^}]*\}", "");
        // Its text may hold a group ({\mathrm{Tr}}): [^}]* stopped at the inner brace and left a } in the body (launch-bot #139, 17 Nov 2026).
        documentContent = Regex.Replace(documentContent, @"\\DeclareMathOperator\*?\s*\{[^}]*\}\s*\{(?:[^{}]|\{[^{}]*\})*\}", "");
        // And the rest of what defines rather than prints (LatexDefinitions: xparse, expl3 and \makeatletter blocks,
        // fonts, colours, lengths, \let). The flattener ate the unknown command and kept its arguments:
        // \colorlet{quack}{black} printed "quack{black}" (launch bot #102, 14 Nov 2026). LatexPreambleExtractor
        // carries them onto the document's custom preamble.
        documentContent = LatexDefinitions.Strip(documentContent);
        // The source's own macros that only lay out the page (\myemptypage, \HRule): dropped, or their rule (OwnLayoutMacros).
        documentContent = OwnLayoutMacros.Expand(documentContent, content);

        // When a user pastes a full document, \begin{document} /
        // \end{document} are wrappers, not content. The generic
        // flattener would turn them into a stray "document" paragraph.
        documentContent = Regex.Replace(documentContent, @"\\begin\{document\}", "");
        documentContent = Regex.Replace(documentContent, @"\\end\{document\}", "");
        // REVTeX's appendix environment is the \appendix switch around its content: read as \appendix, so its sections,
        // theorems and equations are blocks. As an unknown environment it was one raw block (launch-bot #146, 17 Nov 2026).
        documentContent = Regex.Replace(documentContent, @"\\begin\{appendix\}", @"\appendix ");
        documentContent = Regex.Replace(documentContent, @"\\end\{appendix\}", "");

        // Inline math \(...\) — promote to TeX-style $...$ so the
        // imported paragraph renders the math (the editor's inline-math
        // input rule reads $...$, not \(...\)).
        documentContent = Regex.Replace(documentContent, @"\\\(\s*(.+?)\s*\\\)", "$$$1$$", RegexOptions.Singleline);

        // Harvest citation keys + cross-reference labels from the RAW content
        // BEFORE downstream passes mutate it: the strip below rewrites
        // \ref{label} → label, and NormaliseInlineCommands reduces uncatalogued
        // biblatex cite commands (\parencite, \textcite, …) to their bare
        // argument. Once mutated, those commands are gone and the per-element
        // scan in ExtractInlineReferences would miss them.
        var (harvestedCites, harvestedLabels) = HarvestInlineReferences(documentContent);

        // Cross-references stay as \ref{…} / \eqref{…} / \cref{…} … in block
        // text: the editor has a reference node for each form
        // (content-converter.ts) and the exporter writes each back as-is.
        // They used to be flattened here to the bare label ("see eq:pyth"),
        // from before that node existed — every cross-reference in an
        // imported paper became plain text. Plain-text fields (captions,
        // titles, table cells) still get the label, in
        // StripInlineCommandsForPlainText / CleanCellText.

        // Remove document setup commands
        documentContent = Regex.Replace(documentContent, @"\\maketitle\b", "");
        // Language switches keep their text (4 Dec 2026, the tester's Arabic document: \begin{english}…, \textenglish{…},
        // \selectlanguage stayed raw, and the PDF compiled "with problems"). Lilia sets each script in its own language
        // and direction from its letters (DocumentLanguage), so the switch itself has nothing left to say.
        documentContent = LanguageSwitches(documentContent, mark: true);
        // \tableofcontents is kept: it becomes a contents block (the dispatcher's "toc"). Stripped here, every imported
        // document lost its contents (the document sweep's chunk 7, 16 Nov 2026).
        // A numbered list that starts later (\setcounter{enumi}{4} first, the usual way) as enumitem's [start=5], which the
        // list reads: the counter went with the line below and the slide printed 1. Five (launch-bot #247, 19 Nov 2026).
        documentContent = Regex.Replace(documentContent,
            @"\\begin\{enumerate\}(?:\[(?<opt>[^\]]*)\])?\s*\\setcounter\s*\{enumi\}\s*\{(?<n>\d+)\}",
            m => $@"\begin{{enumerate}}[{(m.Groups["opt"].Success && m.Groups["opt"].Value.Trim().Length > 0 ? m.Groups["opt"].Value.Trim() + "," : "")}start={int.Parse(m.Groups["n"].Value) + 1}]");
        // A counter set by hand goes with its arguments: \setcounter{page}{123} left "page{123}" in the text.
        documentContent = Regex.Replace(documentContent, @"\\(?:setcounter|addtocounter)\s*\{[^{}]*\}\s*\{[^{}]*\}", "");
        // A sectioning command with an empty title (\subsection*{} to start a layout, a template's placeholder) has no
        // heading to make: the heading pattern needs a title, so it stayed in the text as a bare "\subsection*" that took
        // the next line (the import sweep's hipster CV, D-015; the TeX Stack Exchange sweep's W-315, 16 Nov 2026).
        documentContent = Regex.Replace(documentContent, @"\\(?:part|chapter|section|subsection|subsubsection|paragraph|subparagraph)\*?\s*(?:\[\s*\])?\s*\{\s*\}", "");
        documentContent = Regex.Replace(documentContent, @"\\newpage\b", "");
        documentContent = Regex.Replace(documentContent, @"\\clearpage\b", "");
        // Page numbering and page styles in the body go with their argument, as \newpage does. The flattener kept the
        // argument as text: a thesis's "\pagenumbering{roman}\thispagestyle{empty}" printed "romanempty", and "empty"
        // stood under an article's title. The document's numbering is read from the source on its own
        // (LatexPageSetupExtractor), so nothing is lost here (launch-bot #183, 19 Nov 2026).
        // \setstretch{1.3} too: the line spacing is the document's own setting, and the thesis template printed "1.3" and
        // "1.5" in its front matter (launch-bot #237, 19 Nov 2026).
        documentContent = Regex.Replace(documentContent, @"\\(?:pagenumbering|thispagestyle|pagestyle|setstretch)\s*\{[^{}]*\}", "");
        // setspace's switches likewise (the line spacing is read above): a thesis template's \singlespacing and \doublespacing
        // were paragraphs, and the one after \chapter{…} kept the chapter's \label from its heading (2 Dec 2026).
        documentContent = Regex.Replace(documentContent, @"\\(?:singlespacing|doublespacing|onehalfspacing)(?![A-Za-z@])[ \t]*", "");
        // fancyhdr's header and footer lines (\lhead{\emph{Contents}}, \rhead{\thepage}) print on the page, not in the text: they
        // were paragraphs, "Contents", "\thepage" and "Chapter I. Introduction". The setup is kept apart (FancyhdrSource).
        documentContent = Regex.Replace(documentContent,
            @"\\(?:lhead|chead|rhead|lfoot|cfoot|rfoot|fancyhead|fancyfoot|fancyhf)\s*(?:\[[^\]]*\])?\s*\{(?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*\}[ \t]*", "");
        // \hypersetup sets the PDF's metadata and link colours: its keys printed as a paragraph, "pdftitle={\ttitle} …".
        documentContent = Regex.Replace(documentContent, @"\\hypersetup\s*\{(?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*\}[ \t]*", "");
        // An empty \addtocontents{toc}{} adds nothing; one with content stays raw LaTeX (launch-bot #237).
        documentContent = Regex.Replace(documentContent, @"\\addtocontents\s*\{[^{}]*\}\s*\{\s*\}[ \t]*", "");

        // The old Masters/Doctoral Thesis class's front matter (\Declaration{…}, \abstract{…}, \listofsymbols{ll}{…}) as the
        // headings, abstract and tables they print (ThesisClass). Their levels follow \chapter, as the headings' do.
        document.Metadata.UsesChapters = Regex.IsMatch(documentContent, @"\\chapter\*?\s*[\[{]");
        documentContent = ThesisClass.Normalise(documentContent, document.Metadata.UsesChapters
            || Lilia.Core.Models.HeadingCommands.HasChapters(document.Metadata.DocumentClass));

        // A title that is only a macro nothing here defines (\title{\ttitle}, the class's): the source's own definition, the
        // class's setter, or the title page's own title. It was the title "\ttitle". Its author likewise (2 Dec 2026).
        if (options.ExtractDocumentTitle) documentContent = ResolveTitle(document, content, documentContent, titleWritten);

        // TikZ setup lines (\usetikzlibrary, \tikzset, …) are not text. The
        // preamble extractor carries them onto the document's custom preamble.
        documentContent = RemoveSpans(documentContent, Lilia.Core.Blocks.TikzFigure.SetupStatements(documentContent));

        // Parse the content
        ParseContent(documentContent, document, options, tikz);
        if (isModernCv) ModernCv.Build(document);
        else if (isResume) ResumeTemplate.Build(document);
        else if (isAltaCv) AltaCv.Build(document, altaHeader!);
        else if (isSixty) SixtySecondsCv.Build(document, sixtyHeader!);
        else if (isTwenty) TwentySecondsCv.Build(document, twentyHeader!);
        else if (isHipster) HipsterCv.Build(document, hipsterHeader!);

        // A picture that did not become a figure (inside an equation, a table cell,
        // a list item) goes back into that text exactly as it was written.
        if (tikz.Count > 0) RestoreTikzInElements(document, tikz);
        if (verbs.Count > 0) RestoreVerbInElements(document, verbs);
        if (documentContent.IndexOf(LangOpen) >= 0) ApplyLanguageMarks(document);

        // The embedded .bib's entries, where \printbibliography (or \bibliography) printed them: at the end.
        if (embeddedBib is not null)
            document.Elements.Add(new ImportBibliographyEntry
            {
                Order = document.Elements.Count == 0 ? 0 : document.Elements.Max(e => e.Order) + 1,
                BibTeX = embeddedBib,
                DetectionReason = BibliographyDetectionReason.SectionContext,
            });

        // Walk all text-bearing elements and harvest citation keys + reference labels.
        // The editor uses these to validate "you cited X but it's not in your bibliography"
        // and "you referenced label Y but it doesn't exist anywhere in the document".
        // Pre-harvested keys/labels (from the raw content, before downstream
        // passes mutated the cite/ref commands) are merged in.
        ExtractInlineReferences(document, harvestedCites, harvestedLabels);

        return document;
    }

    /// <summary>
    /// The title and author when the source names them only through a macro it doesn't define (the Masters/Doctoral Thesis
    /// class's <c>\title{\ttitle}</c>, set by <c>\thesistitle{…}</c> the template's user deleted): the source's own
    /// definition of that macro, then the class's setters (<c>\thesistitle</c>, <c>\authors</c>), then the title page the
    /// source draws itself (ThesisClass.ReadTitlePage, which takes them out of it so they print once). A title still
    /// unresolved is none, not the macro's name. A source without <c>\title</c> takes its title page's too.
    /// </summary>
    private string ResolveTitle(ImportDocument document, string source, string body, bool titleWritten)
    {
        var own = OwnLayoutMacros.Definitions(source);
        string? Resolve(string? written, string setter)
        {
            if (!IsUnresolvedMacro(written)) return written;
            var name = written!.Trim().TrimStart('\\');
            name = Regex.Replace(name, @"\s*\{\s*\}$", "");
            if (own.TryGetValue(name, out var defined) && PlainTitle(defined) is { Length: > 0 } definedText) return definedText;
            if (ThesisClass.Argument(source, setter) is { } set && PlainTitle(set) is { Length: > 0 } setText) return setText;
            return null;
        }

        var titleUnresolved = !titleWritten || ThesisClass.IsUnresolved(document.Title);
        var authorUnresolved = ThesisClass.IsUnresolved(document.Metadata.Author);
        if (!titleUnresolved && !authorUnresolved) return body;

        string? title = titleWritten ? Resolve(document.Title, "thesistitle") : ThesisClass.Argument(source, "thesistitle") is { } t ? PlainTitle(t) : null;
        string? author = string.IsNullOrWhiteSpace(document.Metadata.Author)
            ? ThesisClass.Argument(source, "authors") is { } a ? PlainTitle(a) : null
            : Resolve(document.Metadata.Author, "authors");
        if (string.IsNullOrEmpty(title)) title = null;
        if (string.IsNullOrEmpty(author)) author = null;

        var (rest, pageTitle, pageAuthor) = ThesisClass.ReadTitlePage(body, titleUnresolved && title is null, authorUnresolved && author is null, PlainTitle);
        title ??= pageTitle;
        author ??= pageAuthor;
        if (titleUnresolved && (titleWritten || title is not null)) document.Title = title ?? "";
        if (authorUnresolved && (author is not null || !string.IsNullOrWhiteSpace(document.Metadata.Author))) document.Metadata.Author = author ?? "";
        return rest;
    }

    private static bool IsUnresolvedMacro(string? text) => !string.IsNullOrWhiteSpace(text) && ThesisClass.IsUnresolved(text);

    /// <summary>A title's text: no commands, marks, braces or line breaks.</summary>
    private string PlainTitle(string latex)
    {
        // A tie the normaliser kept (Ties) is a no-break space in a plain-text title.
        var text = NormaliseInlineCommands(latex).Replace('~', '\u00A0');
        text = Regex.Replace(text, @"\*\*|__|\^\^|(?<![\\$])\*", "");
        text = Regex.Replace(text, @"(?<!\\)[{}]", "");
        return UnescapeLatexSpecials(Regex.Replace(text, @"[ \t\r\n]+", " ").Trim());
    }

    // ── Lists ────────────────────────────────────────────────────────────

    private static readonly Regex ListBoundary = new(@"\\(begin|end)\{(itemize|enumerate|description)\}", RegexOptions.Compiled);

    /// <summary>The first list environment, to its own <c>\end</c> (nested lists counted).</summary>
    private static Match BalancedListMatch(string text)
    {
        var open = Regex.Match(text, @"\\begin\{(itemize|enumerate|description)\}");
        if (!open.Success) return Match.Empty;
        var depth = 0;
        for (var m = ListBoundary.Match(text, open.Index); m.Success; m = m.NextMatch())
        {
            depth += m.Groups[1].Value == "begin" ? 1 : -1;
            if (depth == 0)
            {
                var end = m.Index + m.Length;
                return new Regex(@"\G\\begin\{(itemize|enumerate|description)\}([\s\S]*)\\end\{(?:itemize|enumerate|description)\}")
                    .Match(text[..end], open.Index);
            }
        }
        return Match.Empty;
    }

    /// <summary>
    /// A list's items, split at its own <c>\item</c>s (not a nested list's); a nested list becomes the
    /// item's children. Each item's text is normalised like a paragraph's (2026-04-25).
    /// </summary>
    private List<ImportListItem> ReadListItems(string body, bool numbered)
    {
        // Split at depth-0 \item.
        var starts = new List<int>();
        var depth = 0;
        foreach (Match m in Regex.Matches(body, @"\\(begin|end)\{(?:itemize|enumerate|description)\}|\\item\b"))
        {
            if (m.Value.StartsWith(@"\begin", StringComparison.Ordinal)) depth++;
            else if (m.Value.StartsWith(@"\end", StringComparison.Ordinal)) depth--;
            else if (depth == 0) starts.Add(m.Index);
        }
        var items = new List<ImportListItem>();
        for (var k = 0; k < starts.Count; k++)
        {
            var from = starts[k] + @"\item".Length;
            var raw = body[from..(k + 1 < starts.Count ? starts[k + 1] : body.Length)];
            // A nested list inside the item: its items are this one's children.
            var children = new List<ImportListItem>();
            var nested = BalancedListMatch(raw);
            var own = raw;
            if (nested.Success)
            {
                children = ReadListItems(nested.Groups[2].Value, nested.Groups[1].Value == "enumerate");
                own = raw.Remove(nested.Index, nested.Length);
            }
            var itemText = own.Trim();
            // \item[label] (description list) — strip the optional [label].
            var optMatch = Regex.Match(itemText, @"^\[([^\]]*)\]\s*");
            string? marker = null;
            if (optMatch.Success)
            {
                marker = optMatch.Groups[1].Value;
                itemText = itemText[optMatch.Length..];
            }
            if (string.IsNullOrWhiteSpace(itemText) && children.Count == 0) continue;
            items.Add(new ImportListItem
            {
                Text = NormaliseInlineCommands(itemText, paragraph: true),
                IsNumbered = numbered,
                ListMarker = marker,
                Formatting = ParseLatexFormatting(itemText),
                Children = children,
            });
        }
        return items;
    }

    // ── Image figures ────────────────────────────────────────────────────

    private static readonly Regex SubfigureEnv = new(
        @"\\begin\{subfigure\}(?:\[[^\]]*\])?\{(?:[^{}]|\{[^{}]*\})*\}([\s\S]*?)\\end\{subfigure\}", RegexOptions.Compiled);
    private static readonly Regex LabelCommand = new(@"\\label\{([^}]+)\}", RegexOptions.Compiled);

    private static readonly Regex BeginOrEnd = new(@"\\(begin|end)\s*\{[^}]*\}", RegexOptions.Compiled);

    /// <summary>How many environments are open at <paramref name="index"/> of <paramref name="text"/> (launch-bot #162, 18 Nov 2026).</summary>
    private static int EnvironmentDepth(string text, int index) =>
        BeginOrEnd.Matches(text[..index]).Sum(m => m.Groups[1].Value == "begin" ? 1 : -1);

    private static readonly Regex IncludeGraphics = new(@"\\includegraphics\*?(?:\[([^\]]*)\])?\{([^}]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// An image figure as an Overleaf paper writes it (26 Oct 2026, the six test projects): the image, the
    /// caption with its references and maths, the <c>\label</c> (also when it sits inside the caption, as
    /// REVTeX's template has it), ACM's <c>\Description</c>, the width, and subfigures with their own image,
    /// caption and label. Before, only the image and the caption (flattened to plain text) were kept, so
    /// every reference to a figure printed ??.
    /// </summary>
    private ImportImage ReadImageFigure(string figContent, bool pageWide, int order)
    {
        var subfigures = new List<ImportSubfigure>();
        foreach (Match sub in SubfigureEnv.Matches(figContent))
        {
            var body = sub.Groups[1].Value;
            var (subCaption, subLabel) = CaptionAndLabel(body);
            subfigures.Add(new ImportSubfigure
            {
                Filename = IncludeGraphics.Match(body) is { Success: true } g ? g.Groups[2].Value.Trim() : null,
                Caption = subCaption,
                Label = subLabel,
            });
        }
        // What belongs to the figure itself: everything outside its subfigures.
        var own = SubfigureEnv.Replace(figContent, "");
        // Several images and no subfigure environments (a tabular of \includegraphics, sub-captions on the row below):
        // each image a subfigure. Only the first was kept (a new user's thesis, 2 Dec 2026).
        if (subfigures.Count == 0 && IncludeGraphics.Matches(own).Count > 1) subfigures = GridSubfigures(own);
        var (caption, label) = CaptionAndLabel(own);
        var graphics = IncludeGraphics.Match(own);
        var description = MatchBalanced(own, "Description");
        return new ImportImage
        {
            Order = order,
            Filename = subfigures.Count == 0 && graphics.Success ? graphics.Groups[2].Value.Trim() : null,
            Caption = caption,
            Label = label,
            AltText = description.HasValue
                ? StripInlineCommandsForPlainText(Regex.Replace(description.Value.Inner, @"\s+", " "))
                : caption is null ? null : CaptionText(caption).Replace('~', '\u00A0'), // plain text: a tie is a no-break space
            Description = description.HasValue ? Regex.Replace(description.Value.Inner, @"\s+", " ").Trim() : null,
            Width = graphics.Success ? WidthOf(graphics.Groups[1].Value) : null,
            Subfigures = subfigures,
            Span = pageWide ? "page" : "column",
            Data = []
        };
    }

    /// <summary>
    /// The images of a figure drawn as a grid, in order, each with the sub-caption under it: a tabular whose rows of
    /// images are followed by rows of text in the same columns ("(a) Left view." under the first image), a
    /// <c>\multicolumn</c> cell counting as its columns. Images outside a tabular come after, uncaptioned. The "(a)" goes:
    /// the subfigure prints its own letter.
    /// </summary>
    private List<ImportSubfigure> GridSubfigures(string own)
    {
        var subfigures = new List<ImportSubfigure>();
        var tabular = Regex.Match(own, @"\\begin\{tabular\*?\}(?:\[[^\]]*\])?\{((?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*)\}([\s\S]*?)\\end\{tabular\*?\}");
        var outside = own;
        if (tabular.Success)
        {
            outside = own.Remove(tabular.Index, tabular.Length);
            var above = new List<(int Column, ImportSubfigure Sub)>();
            foreach (var row in SplitRows(tabular.Groups[2].Value))
            {
                var images = new List<(int Column, ImportSubfigure Sub)>();
                var texts = new List<(int Column, string Text)>();
                var column = 0;
                foreach (var rawCell in SplitCells(row))
                {
                    var cell = rawCell.Trim();
                    var span = 1;
                    if (Regex.Match(cell, @"^\\multicolumn\s*\{\s*(\d+)\s*\}\s*\{[^{}]*\}\s*\{") is { Success: true } multi
                        && ExtractBraceBody(cell, multi.Index + multi.Length - 1) is { } inner)
                    {
                        span = Math.Max(1, int.Parse(multi.Groups[1].Value));
                        cell = inner.Content;
                    }
                    var graphics = IncludeGraphics.Matches(cell);
                    if (graphics.Count > 0)
                        foreach (Match g in graphics) images.Add((column, new ImportSubfigure { Filename = g.Groups[2].Value.Trim() }));
                    else if (Regex.Replace(NormaliseInlineCommands(cell), @"\s+", " ").Trim() is { Length: > 0 } text)
                        texts.Add((column, Regex.Replace(text, @"^\(\s*[A-Za-z0-9]{1,3}\s*\)\s*", "")));
                    column += span;
                }
                if (images.Count > 0)
                {
                    subfigures.AddRange(images.Select(i => i.Sub));
                    above = images;
                }
                else if (texts.Count > 0 && above.Count > 0)
                {
                    for (var t = 0; t < texts.Count; t++)
                    {
                        var target = above.FirstOrDefault(i => i.Column == texts[t].Column).Sub
                            ?? (texts.Count == above.Count ? above[t].Sub : null);
                        if (target is not null && target.Caption is null) target.Caption = texts[t].Text;
                    }
                    above = [];
                }
            }
        }
        foreach (Match g in IncludeGraphics.Matches(outside))
            subfigures.Add(new ImportSubfigure { Filename = g.Groups[2].Value.Trim() });
        return subfigures;
    }

    /// <summary>
    /// A tabular body's rows: split at each <c>\\</c> outside braces (one inside <c>\makecell{Type\\of site}</c> breaks a
    /// line of its cell, and was a new row: a new user's thesis, 2 Dec 2026), each row without the spacing a break takes
    /// (<c>\\[2pt]</c>).
    /// </summary>
    private static readonly Regex RowBreakSpacing = new(@"\G\s*\[[^\]\n]*\]", RegexOptions.Compiled);

    internal static List<string> SplitRows(string body)
    {
        var rows = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var c = body[i];
            if (c == '\\')
            {
                if (i + 1 < body.Length && body[i + 1] == '\\' && depth == 0)
                {
                    rows.Add(body[start..i]);
                    var next = i + 2;
                    if (next < body.Length && body[next] == '*') next++;
                    var skip = RowBreakSpacing.Match(body, next);
                    start = skip.Success ? next + skip.Length : next;
                    i = start - 1;
                    continue;
                }
                i++;
                continue;
            }
            if (c == '{') depth++;
            else if (c == '}' && depth > 0) depth--;
        }
        rows.Add(body[start..]);
        return rows;
    }

    /// <summary>One <c>key=value</c> of lstlisting's options, braced (<c>caption={A, b}</c>) or not.</summary>
    private static string? ListingOption(string options, string key)
    {
        var m = Regex.Match(options, @"(?:^|[\[,])\s*" + key + @"\s*=\s*(?:\{((?:[^{}]|\{[^{}]*\})*)\}|([^,\]]*))");
        if (!m.Success) return null;
        var value = (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
        return value.Length > 0 ? value : null;
    }

    /// <summary>A float's caption (LaTeX text, its <c>\label</c> taken out) and label (in or after the caption).</summary>
    private (string? Caption, string? Label) CaptionAndLabel(string body)
    {
        var captionMatch = MatchBalanced(body, "caption");
        string? caption = null;
        string? label = null;
        if (captionMatch.HasValue)
        {
            var inner = captionMatch.Value.Inner;
            if (LabelCommand.Match(inner) is { Success: true } inCaption)
            {
                label = inCaption.Groups[1].Value.Trim();
                inner = inner.Remove(inCaption.Index, inCaption.Length);
            }
            caption = NormaliseInlineCommands(Regex.Replace(inner, @"\s+", " ").Trim());
        }
        label ??= LabelCommand.Match(body) is { Success: true } l ? l.Groups[1].Value.Trim() : null;
        return (caption, label);
    }

    /// <summary><c>width=0.8\textwidth</c> → 0.8, <c>width=\linewidth</c> → 1; null for an absolute width.</summary>
    private static double? WidthOf(string options)
    {
        var m = Regex.Match(options, @"width\s*=\s*([0-9]*\.?[0-9]*)\s*\\(?:textwidth|linewidth|columnwidth|hsize)");
        if (!m.Success) return null;
        return m.Groups[1].Value.Length == 0
            ? 1.0
            : double.TryParse(m.Groups[1].Value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : null;
    }

    // ── TikZ pictures ────────────────────────────────────────────────────

    // Private-use characters: no LaTeX source has them, no text normaliser touches them.
    private const char TikzOpen = '\uE0F0';
    private const char TikzClose = '\uE0F1';
    private static readonly Regex TikzToken = new("\uE0F0(\\d+)\uE0F1", RegexOptions.Compiled);

    // A picture outside a figure, with what it sits in: display math (\[ \begin{tikzcd} … \] is
    // how commutative diagrams are written), a \resizebox / \scalebox / \adjustbox, or nothing.
    private const string TikzTokenPattern = "\uE0F0\\d+\uE0F1";
    private static readonly Regex BareTikzRx = new(
        @"\\\[\s*" + TikzTokenPattern + @"\s*\\\]"
        + @"|\$\$\s*" + TikzTokenPattern + @"\s*\$\$"
        + @"|\\(?:resizebox\*?\s*\{(?:[^{}]|\{[^{}]*\})*\}\s*\{(?:[^{}]|\{[^{}]*\})*\}|scalebox\s*\{[^{}]*\}(?:\s*\[[^\]]*\])?|adjustbox\s*\{[^{}]*\})\s*\{\s*" + TikzTokenPattern + @"\s*\}"
        + "|" + TikzTokenPattern,
        RegexOptions.Compiled);

    /// <summary>Each picture in <paramref name="content"/> swapped for a numbered placeholder; the originals go in <paramref name="stash"/>.</summary>
    internal static string StashTikz(string content, List<string> stash)
    {
        var spans = WithTheirLoops(content, Lilia.Core.Blocks.TikzFigure.FindEnvironments(content));
        if (spans.Count == 0) return content;
        var sb = new System.Text.StringBuilder(content.Length);
        var last = 0;
        foreach (var (start, length) in spans)
        {
            sb.Append(content, last, start - last);
            sb.Append(TikzOpen).Append(stash.Count).Append(TikzClose);
            stash.Add(content.Substring(start, length));
            last = start + length;
        }
        sb.Append(content, last, content.Length - last);
        return sb.ToString();
    }

    /// <summary>The head of a <c>\foreach</c> loop outside a picture: its variables, "in", and the list's opening brace.</summary>
    private static readonly Regex ForeachHead = new(
        @"\\foreach\s*\\[A-Za-z@]+(?:\s*/\s*\\[A-Za-z@]+)*\s*(?:\[[^\]]*\]\s*)?in\s*\{", RegexOptions.Compiled);

    /// <summary>
    /// The pictures' spans, plus each <c>\foreach \t in {…}{…}</c> loop of the document's body as one span, kept whole
    /// (a picture inside it goes with it). The blog's Fick example drew one frame per value with a macro of its preamble,
    /// <c>\foreach \tauval in {0.05,0.12}{\diffusionframe{\tauval}}</c>: the loop became one paragraph, its braces and the
    /// macro's call gone ("\foreach \tauval in 0.05, …{ \tauval }"), and the copy did not compile (3 Dec 2026). With the
    /// picture written in the loop, the picture was taken out of it, its \tauval undefined. A loop is LaTeX to run, not
    /// text: a loop of pictures becomes a TikZ picture, any other loop raw LaTeX (the "tikz" case reads which).
    /// </summary>
    private static IReadOnlyList<(int Start, int Length)> WithTheirLoops(string content, IReadOnlyList<(int Start, int Length)> spans)
    {
        if (!content.Contains(@"\foreach", StringComparison.Ordinal)) return spans;
        var bodyStart = content.IndexOf(@"\begin{document}", StringComparison.Ordinal);
        var loops = new List<(int Start, int Length)>();
        var depthAt = bodyStart < 0 ? 0 : bodyStart;
        var depth = 0;
        foreach (Match head in ForeachHead.Matches(content))
        {
            if (head.Index < bodyStart) continue;
            // Inside a picture, the loop is the picture's own; inside a loop already taken, that loop's.
            if (spans.Any(p => head.Index > p.Start && head.Index < p.Start + p.Length)) continue;
            if (loops.Any(l => head.Index < l.Start + l.Length)) continue;
            // At the body's own level only: inside braces (a definition, an argument) it belongs to what holds it.
            for (; depthAt < head.Index; depthAt++)
            {
                var c = content[depthAt];
                if (c == '\\') { depthAt++; continue; }
                if (c == '%') { while (depthAt < content.Length && content[depthAt] != '\n') depthAt++; continue; }
                if (c == '{') depth++;
                else if (c == '}' && depth > 0) depth--;
            }
            if (depth != 0) continue;
            var listEnd = ClosingBrace(content, head.Index + head.Length - 1);
            if (listEnd < 0) continue;
            var bodyOpen = listEnd + 1;
            while (bodyOpen < content.Length && char.IsWhiteSpace(content[bodyOpen])) bodyOpen++;
            if (bodyOpen >= content.Length || content[bodyOpen] != '{') continue;
            var bodyEnd = ClosingBrace(content, bodyOpen);
            if (bodyEnd < 0) continue;
            loops.Add((head.Index, bodyEnd + 1 - head.Index));
        }
        if (loops.Count == 0) return spans;
        return spans.Where(p => !loops.Any(l => p.Start >= l.Start && p.Start < l.Start + l.Length))
            .Concat(loops).OrderBy(p => p.Start).ToList();
    }

    /// <summary>A kept <c>\foreach</c> loop with no picture written in it: raw LaTeX, not a TikZ picture (see <see cref="WithTheirLoops"/>).</summary>
    private static bool IsLoopWithoutPicture(string source) =>
        source.TrimStart().StartsWith(@"\foreach", StringComparison.Ordinal)
        && Lilia.Core.Blocks.TikzFigure.FindEnvironments(source).Count == 0
        // A loop calling a macro of the preamble that draws a picture (\foreach \t in {…}{\timeframe{\t}}) draws pictures
        // too: a TikZ block, drawn in the editor with the preamble, not raw LaTeX (the tester's retest, 4 Dec 2026).
        && !Regex.Matches(source, @"\\([A-Za-z@]+)").Any(m => _pictureMacros?.Contains(m.Groups[1].Value) == true);

    /// <summary>The names of the preamble's macros whose definition draws a picture (tikzpicture or \tikz).</summary>
    private static HashSet<string> PictureMacros(string source)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        var end = LatexDefinitions.DocumentStart(source);
        if (end < 0 || !source.Contains("tikz", StringComparison.Ordinal)) return names;
        var preamble = source[..end];
        foreach (Match d in Regex.Matches(preamble, @"\\(?:re|provide)?newcommand\*?\s*\{?\\(?<name>[A-Za-z@]+)\}?\s*(?:\[[^\]]*\]\s*)*\{"))
        {
            var open = d.Index + d.Length - 1;
            var close = ClosingBrace(preamble, open);
            if (close > open && Regex.IsMatch(preamble[open..close], @"\\begin\s*\{tikzpicture\}|\\tikz\b"))
                names.Add(d.Groups["name"].Value);
        }
        return names;
    }

    /// <summary>The index of the brace closing the one at <paramref name="open"/>, escaped braces skipped; -1 if none.</summary>
    private static int ClosingBrace(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '\\') { i++; continue; }
            if (text[i] == '{') depth++;
            else if (text[i] == '}' && --depth == 0) return i;
        }
        return -1;
    }

    internal static string RestoreTikz(string text, IReadOnlyList<string> stash) =>
        text.IndexOf(TikzOpen) < 0
            ? text
            : TikzToken.Replace(text, m => int.TryParse(m.Groups[1].Value, out var n) && n < stash.Count ? stash[n] : m.Value);

    /// <summary>
    /// A frame's title as an unnumbered heading; an empty one (<c>\frametitle{}</c>, <c>\begin{frame}{}</c>) is a frame
    /// without a title. As <c>\section*{}</c> it wasn't read as a heading, and a bare <c>\section*</c> stayed in the
    /// text, taking the next line as its title and stopping the PDF (the document sweep's TeX Stack Exchange answers,
    /// W-315, 16 Nov 2026).
    /// </summary>
    private static string FrameHeading(string title) =>
        string.IsNullOrWhiteSpace(title) ? "" : $"\\section*{{{title}}}";

    private static string RemoveSpans(string text, IReadOnlyList<(int Start, int Length)> spans)
    {
        if (spans.Count == 0) return text;
        var sb = new System.Text.StringBuilder(text.Length);
        var last = 0;
        foreach (var (start, length) in spans)
        {
            sb.Append(text, last, start - last);
            last = start + length;
        }
        sb.Append(text, last, text.Length - last);
        return sb.ToString();
    }

    /// <summary>The whitespace between the start of the line and <paramref name="index"/>, when there is only whitespace there.</summary>
    private static string IndentBefore(string text, int index)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, index - 1)) + 1;
        if (index <= 0 || lineStart > index) return "";
        var prefix = text[lineStart..index];
        return prefix.Trim(' ', '\t').Length == 0 ? prefix : "";
    }

    // What brings a figure's picture from elsewhere (a file, an input): such a figure stays an image figure, as before.
    private static readonly Regex PictureFromElsewhere = new(
        @"\\(?:includegraphics|includesvg|includestandalone|includepdf|pgfimage|epsfig|epsfbox|psfig|input|include|import|subimport|inputminted)(?![A-Za-z@])"
        + @"|\\begin\{sub(?:figure|table)\}|\\sub(?:captionbox|float|figure)(?![A-Za-z@])",
        RegexOptions.Compiled);

    // What a figure's body holds besides its drawing: its caption, label, alignment, description, spacing and size switches.
    private static readonly Regex FigureFrame = new(
        @"\\(?:centering|raggedright|raggedleft|small|footnotesize|scriptsize|tiny|normalsize|large|Large|par|noindent|hfill|vfill|smallskip|medskip|bigskip)(?![A-Za-z@])"
        + @"|\\[vh]space\*?\s*\{[^{}]*\}|\\label\s*\{[^{}]*\}|\\captionsetup\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}|\\(?:begin|end)\{center\}",
        RegexOptions.Compiled);

    /// <summary>
    /// A figure whose body draws its picture in LaTeX (a coloured \rule, a \fbox, a picture environment, a tabular): no
    /// image brought in from elsewhere, and something left once its caption, label, alignment and spacing are taken out.
    /// </summary>
    private static bool IsDrawnFigure(string body)
    {
        if (PictureFromElsewhere.IsMatch(body)) return false;
        var rest = body.Replace(@"\caption*", @"\caption", StringComparison.Ordinal);
        foreach (var name in new[] { "caption", "Description" })
            while (MatchBalanced(rest, name) is { } arg)
            {
                var start = arg.Start;
                rest = rest.Remove(start, arg.End - start);
            }
        rest = FigureFrame.Replace(rest, "");
        return !string.IsNullOrWhiteSpace(rest);
    }

    /// <summary>
    /// A figure whose body holds a picture: the figure's own \centering, \caption and \label (at
    /// the top level of the body, not a subfigure's) go to the block's fields; everything else,
    /// the picture and whatever wraps it, is the source, verbatim.
    /// </summary>
    private static ImportTikzFigure TikzFigureFrom(string figureLatex, string body, bool starred, IReadOnlyList<string> tikz, int order)
    {
        string? caption = null, label = null, position = null, captionLabel = null;
        var rest = new System.Text.StringBuilder(body.Length);
        var depth = 0;
        var i = 0;
        while (i < body.Length)
        {
            var c = body[i];
            if (c == '{') { depth++; rest.Append(c); i++; continue; }
            if (c == '}') { depth--; rest.Append(c); i++; continue; }
            if (c != '\\') { rest.Append(c); i++; continue; }

            var j = i + 1;
            while (j < body.Length && char.IsAsciiLetter(body[j])) j++;
            var name = body[(i + 1)..j];
            if (name.Length == 0) { rest.Append(body, i, Math.Min(2, body.Length - i)); i += 2; continue; }
            if (name == "begin") depth++;
            else if (name == "end") depth--;

            if (depth == 0 && name is "centering" or "raggedright" or "raggedleft")
            {
                position = name switch { "raggedright" => "left", "raggedleft" => "right", _ => null };
                i = j;
                continue;
            }
            if (depth == 0 && name is "caption" or "label")
            {
                var arg = MatchBalanced(body, name, i);
                if (arg is { } a && a.Start == i)
                {
                    if (name == "caption")
                    {
                        caption ??= CaptionText(a.Inner).Trim();
                        // \caption{… \label{fig:bars}}: the label written inside the caption is the figure's (11 Dec
                        // 2026). CaptionText takes it out of the caption, and it was lost: the figure had no label, so
                        // the review's source didn't show it and a \ref to it printed ??. An image figure kept it
                        // (CaptionAndLabel). A \label of its own, beside the caption, still wins.
                        captionLabel ??= Regex.Match(a.Inner, @"\\label\s*\{([^{}]*)\}") is { Success: true } inner
                            ? inner.Groups[1].Value.Trim() : null;
                    }
                    else label ??= a.Inner.Trim();
                    i = a.End;
                    continue;
                }
            }
            rest.Append(body, i, j - i);
            i = j;
        }

        label ??= captionLabel is { Length: > 0 } ? captionLabel : null;

        // A picture written with no alignment command sits at the left, as in the original.
        var hadCentering = System.Text.RegularExpressions.Regex.IsMatch(body, @"\\centering\b");
        if (position is null && !hadCentering) position = "left";

        var restText = rest.ToString();
        var firstContent = restText.TakeWhile(char.IsWhiteSpace).Count();
        var indent = IndentBefore(restText, firstContent);
        var source = Lilia.Core.Blocks.TikzFigure.Dedent(RestoreTikz(restText.Trim(), tikz), indent);

        // No specifier, or one that is not a single clear choice: LaTeX placed it ("auto",
        // [htbp]); absent would print [H], which the original did not ask for.
        var spec = Regex.Match(figureLatex, @"^\\begin\{figure\*?\}\s*\[([^\]]*)\]");
        var placement = (spec.Success ? PlacementOf(spec.Groups[1].Value) : null) ?? "auto";

        return new ImportTikzFigure
        {
            Order = order,
            Source = source,
            Caption = caption,
            Label = label,
            Position = position,
            Placement = placement,
            Span = starred ? "page" : "column",
            Floating = true,
            LatexCode = RestoreTikz(figureLatex, tikz),
            Description = "TikZ figure",
        };
    }

    /// <summary>A float specifier as the block's placement; anything but a single clear choice is LaTeX's default.</summary>
    private static string? PlacementOf(string spec) => spec.Replace("!", "").Trim() switch
    {
        "H" => "here",
        "t" => "top",
        "b" => "bottom",
        "p" => "page",
        _ => null,
    };

    /// <summary>Puts every leftover placeholder back into the text it sat in.</summary>
    private static void RestoreTikzInElements(ImportDocument document, IReadOnlyList<string> tikz)
    {
        static void RestoreStrings(object target, IReadOnlyList<string> stash)
        {
            foreach (var prop in target.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (prop.PropertyType != typeof(string) || !prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0) continue;
                if (prop.GetValue(target) is string v && v.IndexOf(TikzOpen) >= 0)
                    prop.SetValue(target, RestoreTikz(v, stash));
            }
        }

        foreach (var element in document.Elements)
        {
            RestoreStrings(element, tikz);
            if (element is ImportTable table)
                foreach (var row in table.Rows)
                    foreach (var cell in row)
                        RestoreStrings(cell, tikz);
            if (element is ImportAlgorithm algorithm)
                foreach (var line in algorithm.Lines)
                    RestoreStrings(line, tikz);
        }
    }

    // Regions where % is literal: verbatim-like environments, \verb|…| and the
    // URL argument of \url / \href.
    private static readonly Regex CommentProtected = new(
        @"\\begin\{(verbatim\*?|Verbatim\*?|lstlisting|minted|comment)\}[\s\S]*?\\end\{\1\}"
        + @"|\\(?:verb|lstinline)\*?([^a-zA-Z\s{]).*?\2"
        + @"|\\(?:url|href)\{[^{}]*\}",
        RegexOptions.Compiled | RegexOptions.Singleline);

    // A line that is only a comment goes with its newline, so it cannot turn
    // one paragraph into two. A % after an even run of backslashes (\\%) is a
    // comment; after an odd run (\%) it is a percent sign.
    private static readonly Regex CommentLine = new(@"^[ \t]*(?<!\\)%[^\n]*(?:\n|$)", RegexOptions.Compiled | RegexOptions.Multiline);

    // A trailing comment goes as TeX reads it: the rest of the line, its newline, and the next line's leading spaces
    // and tabs. It went only up to the newline, so "\hspace{4pt}%" then "\rule{1cm}{3cm}" on the next line was stored with
    // the newline, an end-of-line space TeX now set between the bars of a drawn figure, and "word%" then "word" read as
    // two words (11 Dec 2026). The newline stays when the next line is blank, a paragraph break ("foo%c", "", "bar" is
    // still two paragraphs), and at the end of the text. The next line's spaces are taken whole (atomic), so a line of
    // spaces counts as blank. In the middle of the source (a \url or a verbatim follows the piece being read) the end of
    // the piece is not the end of the text: the newline goes there too.
    private const string TrailingCommentPattern = @"(?<=(?:^|[^\\])(?:\\\\)*)%[^\r\n]*";
    private static readonly Regex TrailingComment = new(
        TrailingCommentPattern + @"(?:\r?\n(?>[ \t]*)(?![\r\n]|\z))?", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex TrailingCommentBeforeMore = new(
        TrailingCommentPattern + @"(?:\r?\n(?>[ \t]*)(?![\r\n]))?", RegexOptions.Compiled | RegexOptions.Multiline);
    private static readonly Regex AnyTrailingComment = new(TrailingCommentPattern, RegexOptions.Compiled | RegexOptions.Multiline);

    internal static string StripComments(string content)
    {
        if (content.IndexOf('%') < 0) return content;

        var sb = new System.Text.StringBuilder(content.Length);
        var last = 0;
        foreach (Match m in CommentProtected.Matches(content))
        {
            // A \url (or \verb, or a verbatim) inside a comment is part of the comment: protected, it split the commented
            // line, and the half after it came back as text ("} is commented out …", "Too many }'s": launch-bot #217,
            // 18 Nov 2026). From the line's start, or the end of the last protected region on that line.
            var lineStart = Math.Max(last, content.LastIndexOf('\n', Math.Max(0, m.Index - 1)) + 1);
            if (m.Index > lineStart && AnyTrailingComment.IsMatch(content[lineStart..m.Index])) continue;
            sb.Append(StripCommentsIn(content[last..m.Index], TrailingCommentBeforeMore));
            sb.Append(m.Value);
            last = m.Index + m.Length;
        }
        sb.Append(StripCommentsIn(content[last..], TrailingComment));
        return sb.ToString();
    }

    private static string StripCommentsIn(string text, Regex trailing)
    {
        if (text.IndexOf('%') < 0) return text;
        var kept = CommentLine.Replace(text, "");
        return trailing.Replace(kept, m => JoinsAControlWord(kept, m) ? " " : "");
    }

    // TeX ends a control word before its comment: "\item%", then "Text" on the next line, is \item and Text. Joined, they
    // read as \itemText. A space keeps them apart, and TeX skips a space after a control word, so it prints nothing.
    private static bool JoinsAControlWord(string text, Match comment)
    {
        var after = comment.Index + comment.Length;
        if (!comment.Value.Contains('\n') || after >= text.Length || !(char.IsAsciiLetter(text[after]) || text[after] == '@')) return false;
        var i = comment.Index;
        while (i > 0 && (char.IsAsciiLetter(text[i - 1]) || text[i - 1] == '@')) i--;
        if (i == comment.Index) return false;
        var slashes = 0;
        while (i - slashes > 0 && text[i - slashes - 1] == '\\') slashes++;
        return slashes % 2 == 1;
    }

    /// <summary>
    /// Detect LaTeX package combinations that produce silent rendering bugs
    /// (not compile errors). Based on well-documented community "traps":
    /// load-order rules for hyperref/cleveref/varioref, mutually incompatible
    /// subfigure families, algorithm package conflicts, csquotes+babel ordering.
    /// </summary>
    private static void DetectLatexCompatTraps(string content, ImportDocument document)
    {
        // Trap 1: cleveref must load AFTER hyperref.
        // Walk the raw preamble looking for the two \usepackage lines and compare positions.
        var hyperrefMatch = Regex.Match(content, @"\\usepackage(?:\[[^\]]*\])?\{hyperref\}");
        var cleverefMatch = Regex.Match(content, @"\\usepackage(?:\[[^\]]*\])?\{cleveref\}");
        if (hyperrefMatch.Success && cleverefMatch.Success && cleverefMatch.Index < hyperrefMatch.Index)
        {
            document.Warnings.Add(new ImportWarning
            {
                Type = ImportWarningType.UnsupportedElement,
                Message = "Load-order trap: \\usepackage{cleveref} appears BEFORE \\usepackage{hyperref}. cleveref must be loaded AFTER hyperref or smart cross-references (\\cref, \\Cref) will silently fall back to plain \\ref text.",
            });
        }

        // Trap 2: subfig / subfigure / subcaption are mutually incompatible.
        var hasSubfig = Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{subfig\}");
        var hasSubfigure = Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{subfigure\}");
        var hasSubcaption = Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{subcaption\}");
        var subfigCount = (hasSubfig ? 1 : 0) + (hasSubfigure ? 1 : 0) + (hasSubcaption ? 1 : 0);
        if (subfigCount > 1)
        {
            document.Warnings.Add(new ImportWarning
            {
                Type = ImportWarningType.UnsupportedElement,
                Message = "Load-order trap: multiple sub-figure packages loaded (subfig/subfigure/subcaption). These are mutually incompatible — pick one. Lilia bundles subcaption by default.",
            });
        }

        // Trap 3: algorithm2e + algorithmic together — they compete over the algorithm float.
        var hasAlg2e = Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{algorithm2e\}");
        var hasAlgorithmic = Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{algorithmic\}");
        var hasAlgpseudocode = Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{algpseudocode\}");
        if (hasAlg2e && (hasAlgorithmic || hasAlgpseudocode))
        {
            document.Warnings.Add(new ImportWarning
            {
                Type = ImportWarningType.UnsupportedElement,
                Message = "Load-order trap: algorithm2e and algorithmic/algpseudocode both loaded — they define incompatible algorithm environments. Algorithms will render inconsistently.",
            });
        }
        if (hasAlgorithmic && hasAlgpseudocode)
        {
            document.Warnings.Add(new ImportWarning
            {
                Type = ImportWarningType.UnsupportedElement,
                Message = "Load-order trap: both algorithmic and algpseudocode loaded — they both define \\begin{algorithmic} with different syntax. Pick one.",
            });
        }

        // Trap 4: csquotes must load AFTER babel/polyglossia to pick up language-specific quotes.
        var babelMatch2 = Regex.Match(content, @"\\usepackage(?:\[[^\]]*\])?\{(?:babel|polyglossia)\}");
        var csquotesMatch = Regex.Match(content, @"\\usepackage(?:\[[^\]]*\])?\{csquotes\}");
        if (babelMatch2.Success && csquotesMatch.Success && csquotesMatch.Index < babelMatch2.Index)
        {
            document.Warnings.Add(new ImportWarning
            {
                Type = ImportWarningType.UnsupportedElement,
                Message = "Load-order trap: \\usepackage{csquotes} appears BEFORE babel/polyglossia. csquotes must load AFTER the language package or it will silently use English-style quotes even in French/German/Spanish documents.",
            });
        }

        // Trap 5: varioref must load BEFORE hyperref (the reverse of cleveref).
        var variorefMatch = Regex.Match(content, @"\\usepackage(?:\[[^\]]*\])?\{varioref\}");
        if (hyperrefMatch.Success && variorefMatch.Success && variorefMatch.Index > hyperrefMatch.Index)
        {
            document.Warnings.Add(new ImportWarning
            {
                Type = ImportWarningType.UnsupportedElement,
                Message = "Load-order trap: varioref should load BEFORE hyperref. \"On the following page\"-style cross-references may show wrong text.",
            });
        }

        // Trap 6: fontspec is for XeLaTeX/LuaLaTeX only; warns if used with pdflatex's inputenc.
        var hasFontspec = Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{fontspec\}");
        var hasInputenc = Regex.IsMatch(content, @"\\usepackage(?:\[[^\]]*\])?\{inputenc\}");
        if (hasFontspec && hasInputenc)
        {
            document.Warnings.Add(new ImportWarning
            {
                Type = ImportWarningType.UnsupportedElement,
                Message = "Engine trap: both fontspec (XeLaTeX/LuaLaTeX only) and inputenc (pdflatex only) are loaded. Pick one engine family — Lilia exports via pdflatex so fontspec font selections will be ignored.",
            });
        }
    }

    /// <summary>
    /// Walks paragraph / theorem / abstract / blockquote / list element text and records
    /// every \cite{}/\citep{}/\citet{}/\parencite{}/\textcite{} key and every
    /// \ref{}/\eqref{}/\cref{}/\Cref{}/\autoref{} label into <see cref="ImportMetadata"/>.
    /// </summary>
    private static void ExtractInlineReferences(
        ImportDocument document,
        IEnumerable<string>? preHarvestedCites = null,
        IEnumerable<string>? preHarvestedLabels = null)
    {
        var citedKeys = new HashSet<string>(StringComparer.Ordinal);
        var referencedLabels = new HashSet<string>(StringComparer.Ordinal);

        // Keys/labels harvested from the raw content before cite/ref commands
        // were mutated by downstream passes.
        if (preHarvestedCites != null)
            foreach (var key in preHarvestedCites)
                if (!string.IsNullOrEmpty(key)) citedKeys.Add(key);
        if (preHarvestedLabels != null)
            foreach (var label in preHarvestedLabels)
                if (!string.IsNullOrEmpty(label)) referencedLabels.Add(label);

        foreach (var element in document.Elements)
        {
            string? text = element switch
            {
                ImportParagraph p     => p.Text,
                ImportHeading h       => h.Text,
                ImportTheorem th      => th.Text,
                ImportAbstract ab     => ab.Text,
                ImportBlockquote bq   => bq.Text,
                ImportListItem li     => li.Text,
                ImportBibliographyEntry be => be.Text,
                _ => null,
            };
            if (string.IsNullOrEmpty(text)) continue;

            foreach (Match m in CitePattern.Matches(text))
            {
                foreach (var key in m.Groups[1].Value.Split(','))
                {
                    var trimmed = key.Trim();
                    if (trimmed.Length > 0) citedKeys.Add(trimmed);
                }
            }
            foreach (Match m in RefPattern.Matches(text))
            {
                var label = m.Groups[1].Value.Trim();
                if (label.Length > 0) referencedLabels.Add(label);
            }
        }

        document.Metadata.CitedKeys = citedKeys.OrderBy(k => k, StringComparer.Ordinal).ToList();
        document.Metadata.ReferencedLabels = referencedLabels.OrderBy(l => l, StringComparer.Ordinal).ToList();
    }

    // Citation commands the natbib + biblatex ecosystems use. Captured key list
    // is comma-separated inside a single \cite{}: e.g. \cite{a,b,c}.
    private static readonly Regex CitePattern = new(
        @"\\(?:cite|citep|citet|citealp|citealt|parencite|textcite|footcite|autocite|nocite)\*?(?:\[[^\]]*\])?(?:\[[^\]]*\])?\{([^}]+)\}");
    private static readonly Regex RefPattern = new(
        @"\\(?:ref|eqref|cref|Cref|autoref|pageref|nameref)\{([^}]+)\}");

    /// <summary>
    /// Scans raw LaTeX for citation keys and cross-reference labels. Run before
    /// downstream passes rewrite \ref{label} → label and strip uncatalogued
    /// biblatex cite commands to their argument, which would otherwise erase
    /// them from the per-element harvest in <see cref="ExtractInlineReferences"/>.
    /// </summary>
    private static (List<string> Cites, List<string> Labels) HarvestInlineReferences(string rawContent)
    {
        var cites = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in CitePattern.Matches(rawContent))
            foreach (var key in m.Groups[1].Value.Split(','))
            {
                var trimmed = key.Trim();
                if (trimmed.Length > 0) cites.Add(trimmed);
            }

        var labels = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in RefPattern.Matches(rawContent))
        {
            var label = m.Groups[1].Value.Trim();
            if (label.Length > 0) labels.Add(label);
        }
        return (cites.ToList(), labels.ToList());
    }

    /// <summary>Remove every occurrence of <c>\name{...}</c> from <paramref name="text"/> using balanced braces.</summary>
    private static string StripBalancedCommand(string text, string commandName)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        var cursor = 0;
        while (cursor < text.Length)
        {
            var match = MatchBalanced(text, commandName, cursor);
            if (!match.HasValue)
            {
                sb.Append(text, cursor, text.Length - cursor);
                break;
            }
            sb.Append(text, cursor, match.Value.Start - cursor);
            cursor = match.Value.End;
        }
        return sb.ToString();
    }

    /// <summary>Strip simple inline LaTeX commands (\textbf{x} → x) so a string is safe to use as plain text.</summary>
    private static readonly Regex CrossReference = new(
        @"\\(?:eqref|cref|Cref|autoref|pageref|nameref|ref)\{([^}]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// Control spaces ("\ ": a backslash before a space or a line end, not the second half of \\) as spaces, outside
    /// maths, where "\ " is real spacing.
    /// </summary>
    internal static string ControlSpaces(string text) => text.Contains('\\')
        ? ControlSpaceOrMath.Replace(text, m => m.Value.StartsWith('$') || m.Value.StartsWith(@"\(") ? m.Value : " ")
        : text;

    private static readonly Regex ControlSpaceOrMath = new(@"\$\$[\s\S]*?\$\$|\$[^$]*\$|\\\([\s\S]*?\\\)|(?<!\\)\\(?:[ \t]|(?=\n))", RegexOptions.Compiled);

    /// <summary>
    /// A caption's text: as plain text, but its references stay references (\Cref{algo:1,algo:2} printed the keys:
    /// launch-bot #233) and a \label inside it goes, since the float's label is read on its own and was written twice
    /// (launch-bot #234, 18 Nov 2026).
    /// </summary>
    private static string CaptionText(string text)
    {
        text = Regex.Replace(text, @"\\label\s*\{[^}]*\}\s*", "");
        var refs = new List<string>();
        // Not \uE0F4/\uE0F5, a body placeholder (BodyOpen) the caption may hold.
        text = CrossReference.Replace(text, m => { refs.Add(m.Value); return $"\uE0FA{refs.Count - 1}\uE0FB"; });
        // A \texttt word is the caption's code span, which the export writes back as \texttt: flattened, REVTeX's
        // "\textbackslash\texttt{multicolumn}" became the unknown command \textbackslashmulticolumn and the PDF stopped
        // (launch-bot #252, 19 Nov 2026).
        text = Regex.Replace(text, @"\\texttt\{([^{}\\`\n]+)\}", "`$1`");
        // A caption is written through the paragraph pipeline, which writes a tie back as one.
        text = StripInlineCommandsForPlainText(text, "~");
        return Regex.Replace(text, "\uE0FA(\\d+)\uE0FB", m => refs[int.Parse(m.Groups[1].Value)]);
    }

    // Size and series switches in a title are layout: "\LARGE \bf Residual-Guided…" and IEEE's
    // "{\footnotesize \textsuperscript{*}Note: …}" printed as text (launch-bot #226, 18 Nov 2026).
    // The group a switch opened goes with it: {\footnotesize \textsuperscript{*}Note…} printed its braces, and the
    // superscript stays a superscript (launch-bot #226 retest, 19 Nov 2026).
    private static readonly Regex TypeSwitch = new(
        @"\\(?:tiny|scriptsize|footnotesize|small|normalsize|large|Large|LARGE|huge|Huge|bf|it|rm|sf|tt|sc|bfseries|itshape|mdseries|normalfont)\b\s*",
        RegexOptions.Compiled);

    private static string WithoutTypeSwitches(string text)
    {
        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '{' && (i == 0 || text[i - 1] != '\\')
                && TypeSwitch.Match(text, i + 1) is { Success: true } sw && text[(i + 1)..sw.Index].Trim().Length == 0)
            {
                var close = MatchingBrace(text, i);
                if (close > i)
                {
                    sb.Append(text[(sw.Index + sw.Length)..close]);
                    i = close;
                    continue;
                }
            }
            sb.Append(text[i]);
        }
        return TypeSwitch.Replace(sb.ToString(), "");

        static int MatchingBrace(string s, int open)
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
    }

    /// <summary>LaTeX's escaped specials as the characters they print: \# \$ \% \&amp; \_ \{ \} (a double backslash is a line break, left as is).</summary>
    internal static string UnescapeLatexSpecials(string text) =>
        string.IsNullOrEmpty(text) ? text : Regex.Replace(text, @"(?<!\\)\\([#$%&_{}])", "$1");

    // A tie as the block model writes it (TieSyntax in Lilia.Engines): a ~ between two characters, not next to another ~
    // (~~ is strikethrough). \G: tested at one ~'s index.
    private static readonly Regex TieAt = new(@"\G(?<=[^\s~])~(?=[^\s~])", RegexOptions.Compiled);
    // Lilia's own reference shorthand, Figure~(fig:a) (CrossRefSyntax): a tie before "(" and a letter would be read as one.
    private static readonly Regex TieBeforeShorthand = new(@"\G~\(\p{L}", RegexOptions.Compiled);

    /// <summary>
    /// LaTeX's ties (11 Dec 2026, the blog's Prism example): <c>Table~\ref{tab:errors}</c> imported as
    /// "Table \ref{…}", the non-breaking space lost. A tie between two characters stays <c>~</c>, which the
    /// editor keeps and the export writes back as a tie (TieSyntax); one that would read as Lilia's
    /// <c>Kind~(label)</c> shorthand is a no-break space character (U+00A0, LaTeX's \nobreakspace). Any other
    /// <c>~</c> (alone, after a space, two in a row) is a space, as before. <paramref name="tie"/> is what a tie
    /// becomes: <c>~</c> for text the export writes through its paragraph pipeline, U+00A0 for plain-text fields
    /// (the title, author and date), whose writer prints a <c>~</c> as a tilde.
    /// </summary>
    internal static string Ties(string text, string tie = "~")
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('~') < 0) return text;
        // Not \~ (an accent). Every other ~ was a space before.
        return Regex.Replace(text, @"(?<!\\)~", m =>
            !TieAt.IsMatch(text, m.Index) ? " "
            : tie == "~" && TieBeforeShorthand.IsMatch(text, m.Index) ? "\u00A0"
            : tie);
    }

    private static string StripInlineCommandsForPlainText(string text) => StripInlineCommandsForPlainText(text, "\u00A0");

    /// <param name="tie">What a tie becomes (<see cref="Ties"/>): a caption keeps <c>~</c>; a title, author or date U+00A0.</param>
    private static string StripInlineCommandsForPlainText(string text, string tie)
    {
        text = CrossReference.Replace(text, "$1");
        text = Regex.Replace(text, @"\\(?:textbf|textit|emph|texttt|textsc|textrm|textsf|underline)\{([^{}]*)\}", "$1");
        // An empty {} pair only: \{?\}? took a lone } too, so "\part{Designing with \LaTeX}" lost its closing brace
        // (the document sweep's chunk 7, a TeX Stack Exchange answer, 16 Nov 2026).
        text = Regex.Replace(text, @"\\LaTeX(?:\{\})?", "LaTeX");
        text = Regex.Replace(text, @"\\TeX(?:\{\})?", "TeX");
        text = Ties(text, tie).Replace("\\,", " ");
        // Vertical spacing has no place in one line of text (NormaliseCvMacros keeps it outside CVs).
        text = Regex.Replace(text, @"\\(?:smallskip|medskip|bigskip)(?![A-Za-z@])\s*", " ");
        text = ControlSpaces(text);
        return text.Trim();
    }

    // Commands we preserve verbatim — they have semantic meaning the editor
    // handles (citations, refs, hyperlinks, footnotes, math, labels).
    private static readonly HashSet<string> PreservedInlineCommands = new(StringComparer.Ordinal)
    {
        "cite", "citep", "citet", "citeauthor", "citeyear", "nocite",
        // REVTeX's \onlinecite and the other forms papers use: flattened, the key printed (launch-bot #231, 18 Nov 2026).
        "onlinecite", "citenum", "citealp", "citealt", "parencite", "textcite", "autocite",
        "ref", "pageref", "eqref", "autoref", "cref", "Cref",
        "label", "href", "url", "hyperref",
        "footnote", "footnotemark", "footnotetext",
        "input", "include",
    };

    // Inline commands that render their argument as monospace code. We wrap
    // the argument in Markdown backticks so LaTeX-about-LaTeX docs keep the
    // visual hint ("\inlinecode{\section}" → "`\section`").
    private static readonly HashSet<string> CodeDisplayInlineCommands = new(StringComparer.Ordinal)
    {
        "texttt", "inlinecode", "code", "cmdname", "macroname", "pkgname",
        "filename", "path", "envname", "lstinline", "mintinline",
    };

    /// <summary>
    /// <c>\textsuperscript{e}</c> and <c>\textsubscript{2}</c> as the editor's marks (12 Dec 2026, the tester's French
    /// file: "XIX\textsuperscript{e} siècle" was imported as "XIXe siècle", the superscript lost in the editor, the PDF
    /// and the EPUB alike). A superscript is <c>^e^</c>, written word by word as the editor writes it (its reader takes no
    /// space inside one); a subscript is <c>%%2%%</c>. An argument the marks can't hold (a command, a caret, a percent
    /// sign, another mark's delimiter such as IEEE's <c>\textsuperscript{*}</c>) is its text, as before.
    /// </summary>
    private static string ScriptMark(string cmd, string arg)
    {
        var text = arg.Trim();
        if (text.Length == 0) return "";
        if (text.IndexOfAny(['\\', '^', '%', '{', '}', '$', '*', '_', '~', '=', '`']) >= 0) return arg;
        return cmd == "textsubscript"
            ? "%%" + text + "%%"
            : string.Join(" ", text.Split([' ', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries).Select(w => "^" + w + "^"));
    }

    // Commands that map to bold / italic markdown so the styling isn't lost.
    private static readonly Dictionary<string, (string Open, string Close)> MarkdownInlineWrappers = new(StringComparer.Ordinal)
    {
        ["textbf"] = ("**", "**"),
        ["textit"] = ("*", "*"),
        ["emph"]   = ("*", "*"),
        ["underline"] = ("__", "__"),
        // The editor's small-caps mark is ^^text^^ (LML); the exporter writes \textsc.
        ["textsc"] = ("^^", "^^"),
        // textrm / textsf — keep plain (no inline font-family mark).
    };

    /// <summary>
    /// Normalise LaTeX inline commands inside a paragraph so no raw \cmd leaks
    /// into the block text stored in the DB. Rules:
    ///   - Code-display commands (\texttt, \inlinecode, \lstinline, \verb|...|,
    ///     and other name-heuristic matches) → backtick-wrapped inline code.
    ///   - Bold/italic/underline wrappers → Markdown equivalents.
    ///   - Commands in PreservedInlineCommands (\cite, \ref, \href, …) stay
    ///     verbatim for downstream renderers.
    ///   - Any OTHER \cmd{arg} (unknown user macros) → just the arg.
    /// Runs iteratively so nested wrappers collapse (\textbf{\textit{X}} → ***X***).
    /// </summary>
    /// <param name="paragraph">
    /// Running text (a paragraph, list item, abstract or quotation), which the export writes through its paragraph pipeline:
    /// <c>\fbox</c> / <c>\framebox</c> stay as written and the spacing commands <c>\smallskip</c>, <c>\medskip</c>,
    /// <c>\bigskip</c>, <c>\quad</c> and <c>\qquad</c> stay (KeptInParagraphs). A heading, caption or title is one line of
    /// text: they go there, as before.
    /// </param>
    private string NormaliseInlineCommands(string text, bool paragraph = false)
    {
        if (string.IsNullOrEmpty(text)) return text;

        // Inline math is LaTeX the editor renders as math, not text to tidy:
        // the command flattener below turned $\mathbb{R}$ into $R$ and
        // $\operatorname{rank}(A)$ into $rank(A)$, and the typography pass
        // turned \, into a space. Set every $…$ / $$…$$ aside first and put
        // it back verbatim at the end. An escaped \$ is a dollar sign, not a
        // delimiter.
        // Placeholders carry a per-call id: the normaliser recurses into
        // preserved commands' arguments, and an inner call must never restore
        // (or index into) an outer call's spans.
        var mathSpans = new List<string>();
        var callId = Interlocked.Increment(ref _mathSpanCallId);
        text = InlineMathSpan.Replace(text, m =>
        {
            mathSpans.Add(m.Value);
            return $"\uE000{callId}:{mathSpans.Count - 1}\uE001";
        });
        text = SetAsideVerbatimCommands(text, written =>
        {
            mathSpans.Add(written);
            return $"\uE000{callId}:{mathSpans.Count - 1}\uE001";
        });
        if (paragraph)
            text = KeptInParagraphs(text, written =>
            {
                mathSpans.Add(written);
                return $"\uE000{callId}:{mathSpans.Count - 1}\uE001";
            });
        // Text accents and \char as their characters, before the flattener takes \r{a} for an unknown command ("Umea") and
        // the backticks of \char`\{ for a code span; one pdflatex can't print as a character (\d{o}) is set aside as written
        // (18 Nov 2026, launch-bot #169).
        text = TextAccents.Resolve(text, written =>
        {
            mathSpans.Add(written);
            return $"\uE000{callId}:{mathSpans.Count - 1}\uE001";
        });
        // \vspace{…} and \hspace{…} are layout, gone with their argument as the bare commands already were: the flattener
        // kept the argument as text, "0pt Each set is…" from the \vspace{0pt} topping a [t] minipage (18 Nov 2026,
        // launch-bot #168).
        text = SpacingCommand.Replace(text, " ");
        text = DeclarationGroups(text);
        text = NormaliseInlineCommandsOutsideMath(text);
        return mathSpans.Count == 0 ? text : RestoreSetAside(text, callId, mathSpans);
    }

    // The boxes and spacing a paragraph keeps (11 Dec 2026, the blog's \xRightarrow example): the flattener printed
    // \fbox{$x \xRightarrow{…} y$} as its maths, unframed, and \medskip and \qquad were dropped as layout, with no word in
    // the import's report. The editor shows \medskip as its spacing mark and the export writes all of them back as LaTeX.
    private static readonly HashSet<string> BoxesKeptInParagraphs = new(StringComparer.Ordinal) { "fbox", "framebox" };
    private static readonly Regex SpacingKeptInParagraphs = new(@"\\(?:smallskip|medskip|bigskip|qquad|quad)(?![A-Za-z@])(?:\{\})?", RegexOptions.Compiled);

    /// <summary>Each <c>\fbox{…}</c> / <c>\framebox[…]{…}</c> and each spacing command <see cref="SpacingKeptInParagraphs"/> set aside as written.</summary>
    private static string KeptInParagraphs(string text, Func<string, string> stash)
    {
        if (text.IndexOf('\\') < 0) return text;
        text = StashCommandsWithArguments(text, BoxesKeptInParagraphs.Contains, stash);
        return SpacingKeptInParagraphs.Replace(text, m => stash(m.Value));
    }

    /// <summary>
    /// Puts this call's set-aside spans back (4 Dec 2026). A span can hold another: maths is set aside first, so a
    /// command kept as written that holds maths (<c>\note{with $x$}</c>, <c>\SI{5 $\pm$ 1}{\gram}</c>) was stashed with
    /// the maths placeholder inside it, and one pass put it back with that placeholder still there: U+E000 reached two
    /// stored documents and stopped their compile. Restore until none of this call's placeholders is left (each pass
    /// replaces at least one, and spans only hold earlier ones, so it ends); anything left after that is dropped rather
    /// than stored, as a private-use character no TeX engine can print.
    /// </summary>
    private static string RestoreSetAside(string text, long callId, List<string> spans)
    {
        var placeholder = new Regex($"\uE000{callId}:(\\d+)\uE001");
        for (var pass = 0; pass <= spans.Count && placeholder.IsMatch(text); pass++)
            text = placeholder.Replace(text, m => spans[int.Parse(m.Groups[1].Value)]);
        return placeholder.Replace(text, "");
    }

    // launch-bot #168 (18 Nov 2026): \vspace{…} / \hspace{…} in running text. Launch-bot #237 (19 Nov 2026): a \rule,
    // \setstretch or \addtocontents inside text (a cell, a centred line) goes the same way rather than printing its arguments.
    private static readonly Regex SpacingCommand = new(
        @"\\[vh]space\*?\s*\{[^{}]*\}|\\rule\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}\s*\{[^{}]*\}|\\setstretch\s*\{[^{}]*\}"
        + @"|\\addtocontents\s*\{[^{}]*\}\s*\{(?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*\}", RegexOptions.Compiled);

    // An escaped brace inside is text: {\tt \{ann, bob\}@example.org} kept its \tt and braces (18 Nov 2026, launch-bot #169).
    private static readonly (Regex Rx, string Open, string Close)[] DeclarationGroupRules =
    [
        (new Regex(@"\{\\(?:bfseries|bf)\b\s*((?:[^{}\\]|\\[\s\S])*)\}", RegexOptions.Compiled), "**", "**"),
        (new Regex(@"\{\\(?:itshape|it|em|slshape|sl)\b\s*((?:[^{}\\]|\\[\s\S])*)\}", RegexOptions.Compiled), "*", "*"),
        (new Regex(@"\{\\(?:scshape|sc)\b\s*((?:[^{}\\]|\\[\s\S])*)\}", RegexOptions.Compiled), "^^", "^^"),
        (new Regex(@"\{\\(?:tiny|scriptsize|footnotesize|small|normalsize|large|Large|LARGE|huge|Huge|rmfamily|sffamily|ttfamily|rm|sf|tt|mdseries|upshape|normalfont)\b\s*((?:[^{}\\]|\\[\s\S])*)\}", RegexOptions.Compiled), "", ""),
    ];

    /// <summary>
    /// A group that starts with a declaration: {\bf x}, {\em x} and {\itshape x} become the editor's bold and italic marks,
    /// small caps its ^^…^^, and a size or font family (no inline mark for those) just its text. The declaration alone
    /// was stripped further on, and its braces stayed: {\small small text.} imported as "{ small text.}" (the document
    /// sweep, D-067, 16 Nov 2026). Runs from the innermost group out.
    /// </summary>
    internal static string DeclarationGroups(string text)
    {
        if (string.IsNullOrEmpty(text) || text.IndexOf('{') < 0) return text;
        for (var pass = 0; pass < 6; pass++)
        {
            var before = text;
            foreach (var (rx, open, close) in DeclarationGroupRules)
            {
                var current = text;
                text = rx.Replace(current, m =>
                {
                    var inner = m.Groups[1].Value.Trim();
                    var marked = inner.Length > 0 ? open + inner + close : "";
                    // A command's argument (\textbf{\Large x}, \section[a]{\small x}, \href{u}{\bf x}) keeps its braces:
                    // only the declaration inside goes. Removing them left "\textbfx" (the corpus tests).
                    var argument = m.Index > 0 && (char.IsLetter(current[m.Index - 1]) || current[m.Index - 1] is ']' or '}');
                    return argument ? "{" + marked + "}" : marked;
                });
            }
            if (text == before) break;
        }
        // A bare group with plain text in it ("\item {About work}", "{Certifying Institution}") is TeX grouping, not
        // content: its braces leaked into list items (the document sweep, D-013, 16 Nov 2026). Only when nothing marks it
        // as an argument or maths (no command name, ], }, \, ^ or _ right before it) and it holds no command.
        text = BareGroup.Replace(text, m => m.Groups[1].Value);
        return text;
    }

    private static readonly Regex BareGroup = new(@"(?<![A-Za-z\]}\\^_])\{([^{}\\]*)\}", RegexOptions.Compiled);

    private static long _mathSpanCallId;

    private static readonly Regex MinipageEnv = new(
        @"\\begin\{minipage\}(?:\s*(?:\[[^\]]*\]|\{(?:[^{}]|\{[^{}]*\})*\}))*([\s\S]*?)\\end\{minipage\}", RegexOptions.Compiled);

    private static readonly Regex CaptionOf = new(@"\\captionof\s*\{(figure|table)\}", RegexOptions.Compiled);
    private static readonly Regex CaptionOfFigure = new(@"\\captionof\s*\{figure\}", RegexOptions.Compiled);   // launch-bot #167

    /// <summary>How deep <paramref name="index"/> sits in groups and environments of <paramref name="text"/> (launch-bot #167).</summary>
    private static int NestingAt(string text, int index)
    {
        var depth = 0;
        for (var i = 0; i < index && i < text.Length; i++)
        {
            if (text[i] == '\\')
            {
                if (string.CompareOrdinal(text, i, @"\begin{", 0, 7) == 0) depth++;
                else if (string.CompareOrdinal(text, i, @"\end{", 0, 5) == 0) depth--;
                i++;
                continue;
            }
            if (text[i] == '{') depth++;
            else if (text[i] == '}') depth--;
        }
        return depth;
    }

    /// <summary>
    /// A minipage's content, spliced into the text: a figure or table made with capt-of's <c>\captionof{figure}{…}</c>
    /// becomes that float, so the caption and its <c>\label</c> are the figure's; and <c>\prevdepth=…</c>, which only
    /// means something at a minipage's end, is left out. The caption printed as "figure{A caption.}", the label named
    /// the section, and a loose \prevdepth stopped the PDF, "You can't use \prevdepth in horizontal mode" (launch-bot #140,
    /// 17 Nov 2026). Only a minipage with one \captionof and the picture, image or tabular it captions.
    /// </summary>
    internal static string MinipageBody(string body)
    {
        body = Regex.Replace(body, @"\\prevdepth\s*=?\s*(?:-?[\d.]+\s*[a-z]{2}|(?:\\(?:dp|ht|wd)\s*)?\\[A-Za-z@]+)", "");
        var captions = CaptionOf.Matches(body);
        if (captions.Count != 1) return body;
        var env = captions[0].Groups[1].Value;
        var holds = env == "figure"
            ? Regex.IsMatch(body, @"\\begin\{tikzpicture\}|\\includegraphics\b|" + TikzTokenPattern)
            : Regex.IsMatch(body, @"\\begin\{tabular[x*]?\}");
        if (!holds) return body;
        return $"\n\\begin{{{env}}}\n" + CaptionOf.Replace(body, @"\caption") + $"\n\\end{{{env}}}\n";
    }

    /// <summary>Not preceded by an odd run of backslashes: the next character is not escaped (launch-bot #144, 17 Nov 2026).</summary>
    private const string NotEscaped = @"(?<!(?<!\\)(?:\\\\)*\\)";

    private static readonly Regex UnknownEnvRx = new(
        @"\\begin\{([A-Za-z*]+)\}(?:\[[^\]]*\])?(?:\{[^}]*\})?([\s\S]*?)\\end\{\1\}", RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>Inline maths in running text: $…$ (not $$) and \(…\).</summary>
    /// <remarks>
    /// Each backslash is read one way only (\\. takes it with the next character), and \\( — a line break, then a bracket —
    /// opens nothing. The \(…\) branch had two ways to read a backslash, and every \shortstack{1.0\\(2…)} in a table row
    /// started an unclosed \( whose ways doubled with each cell: 6 cells took 1.2 s, 8 timed out the import after 124 s and
    /// left an empty document (launch-bot #176, 19 Nov 2026).
    /// </remarks>
    private static readonly Regex InlineMathRange = new(
        @"(?<![\\$])\$(?!\$)(?:\\.|[^$\\])+\$|(?<!\\)\\\((?:\\.|[^\\])*?\\\)", RegexOptions.Singleline | RegexOptions.Compiled);

    /// <summary>The first match of <paramref name="rx"/> that doesn't start inside inline maths.</summary>
    private static Match? FirstOutsideInlineMath(Regex rx, string text)
    {
        List<(int Start, int End)>? spans = null;
        foreach (Match m in rx.Matches(text))
        {
            spans ??= InlineMathRange.Matches(text).Select(s => (s.Index, s.Index + s.Length)).ToList();
            if (!spans.Any(s => m.Index > s.Start && m.Index < s.End)) return m;
        }
        return null;
    }

    // And \[…\], \(…\) and display environments, which stay in a list item's or a cell's text: their \frac, \sqrt and
    // \mbox were flattened, "x=a^22b, \quadas r" (launch-bot #248, 19 Nov 2026). Not \\[3pt], a line break with a skip.
    private static readonly Regex InlineMathSpan = new(
        @"(?<!\\)\$\$(?:\\.|[^$\\])+\$\$|(?<!\\)\$(?:\\.|[^$\\])+\$"
        + @"|(?<!\\)\\\[[\s\S]*?(?<!\\)\\\]|(?<!\\)\\\([\s\S]*?(?<!\\)\\\)"
        + @"|\\begin\{(?<menv>equation|align|gather|multline|eqnarray|flalign|alignat)(?<mstar>\*?)\}[\s\S]*?\\end\{\k<menv>\k<mstar>\}",
        RegexOptions.Compiled | RegexOptions.Singleline);

    private string NormaliseInlineCommandsOutsideMath(string text)
    {

        // biblatex's citations in the natbib form Lilia keeps (the export writes them back for biblatex):
        // \textcite became the bare key, the citation lost.
        // (\Textcite and \Parencite lose their capital: natbib's \Citet is not among the preserved commands.)
        text = Regex.Replace(text, @"\\(textcite|Textcite|parencite|Parencite|autocite|Autocite)(?![A-Za-z])", m =>
            m.Groups[1].Value is "textcite" or "Textcite" ? @"\citet" : @"\citep");

        // A control space ("Ph.D.\ in", after an abbreviation's full stop) is a space: it stayed as "\ " in the text
        // (the launch bot's #119, AltaCV's sample, 16 Nov 2026). \\ (a line break) is left alone.
        text = ControlSpaces(text);

        // Normalise escaped TeX marks first.
        // An empty {} pair only: \{?\}? took a lone } too, so "\part{Designing with \LaTeX}" lost its closing brace
        // (the document sweep's chunk 7, a TeX Stack Exchange answer, 16 Nov 2026).
        text = Regex.Replace(text, @"\\LaTeX(?:\{\})?", "LaTeX");
        text = Regex.Replace(text, @"\\TeX(?:\{\})?", "TeX");

        // \href{URL}{LABEL} and \url{URL} stay as written (PreservedInlineCommands):
        // the editor parses both into link nodes and the exporter writes both
        // back. They used to become a Markdown [LABEL](URL) — which neither
        // the editor nor the exporter reads, so it printed literally — and a
        // bare URL that was no longer a link.

        // Handle \verb<delim>...<delim> and \lstinline<delim>...<delim>
        // — the delimiter is a single non-letter char (typically | or +).
        // LaTeX-about-LaTeX docs rely heavily on this. \mintinline takes
        // a language arg first: \mintinline{lang}|code|.
        text = Regex.Replace(
            text,
            @"\\verb\*?([^a-zA-Z\s])(.*?)\1",
            m => "`" + m.Groups[2].Value + "`",
            RegexOptions.Singleline);
        text = Regex.Replace(
            text,
            @"\\lstinline(?:\[[^\]]*\])?([^a-zA-Z\s])(.*?)\1",
            m => "`" + m.Groups[2].Value + "`",
            RegexOptions.Singleline);
        text = Regex.Replace(
            text,
            @"\\mintinline\{[^{}]*\}([^a-zA-Z\s])(.*?)\1",
            m => "`" + m.Groups[2].Value + "`",
            RegexOptions.Singleline);

        // Single-char TeX specials (before the brace-arg processor
        // swallows them). \ldots/\dots → …
        // \textbackslash stays \textbackslash{} (set aside here, back at the end, so the brace-arg pass can't empty it). A
        // bare \ in the text is a command to the export: "\textbackslash\texttt{multicolumn}" became \multicolumn, and a
        // heading's \textbackslash\textbackslash became \\, which the line-break pass below took as a break and dropped
        // (launch-bot #252, #253, 19 Nov 2026). The spaces after a bare \textbackslash go with it, as in TeX.
        text = Regex.Replace(text, @"\\textbackslash(?![A-Za-z])(?:\s*\{\s*\}|\s*)", TextBackslashMark.ToString());
        text = Regex.Replace(text, @"\\(?:ldots|dots|cdots|ddots|vdots)\s*\{\s*\}", "…");
        text = Regex.Replace(text, @"\\(?:ldots|dots|cdots|ddots|vdots)\b", "…");
        // Named accents without an argument: \ss → ß, \ae → æ, etc.
        text = Regex.Replace(text, @"\\ss\b", "ß");
        text = Regex.Replace(text, @"\\SS\b", "ẞ");
        text = Regex.Replace(text, @"\\ae\b", "æ");
        text = Regex.Replace(text, @"\\AE\b", "Æ");
        text = Regex.Replace(text, @"\\oe\b", "œ");
        text = Regex.Replace(text, @"\\OE\b", "Œ");
        text = Regex.Replace(text, @"\\aa\b", "å");
        text = Regex.Replace(text, @"\\AA\b", "Å");
        text = Regex.Replace(text, @"\\o\b", "ø");
        text = Regex.Replace(text, @"\\O\b", "Ø");
        text = Regex.Replace(text, @"\\l\b", "ł");
        text = Regex.Replace(text, @"\\L\b", "Ł");

        // Iteratively process `\cmd{arg}` wrappers. Heuristic for "looks like
        // a code-display command" catches user macros we don't know by name
        // (e.g. \cmdref, \codeexample) — anything ending in "code" / "cmd" /
        // "name" with a short arg.
        // The brace-arg regex accepts one level of nested balanced braces
        // so cases like \textbf{word {with braces} inside} still match —
        // previously they fell through as leaks because the outer body
        // contained `{...}`.
        // A colour is not text: \textcolor{blue}{Name} printed "blueName" (the flattener below takes one argument), and a bare
        // \color{red} left "red" (2 Dec 2026). The coloured text stays.
        text = Regex.Replace(text, @"\\(textcolor|colorbox)\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}\s*(?=\{)", @"\$1");
        text = Regex.Replace(text, @"\\color\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}\s*", "");
        var pattern = new Regex(@"\\([a-zA-Z]+)(?:\[[^\]]*\])?\{((?:[^{}]|\{[^{}]*\})*)\}");
        string prev;
        var guard = 0;
        do
        {
            prev = text;
            text = pattern.Replace(text, m =>
            {
                var cmd = m.Groups[1].Value;
                var arg = m.Groups[2].Value;
                if (IsPreservedInlineCommand(cmd))
                {
                    // Normalise the argument so nested formatting
                    // (\footnote{\textbf{X}}) doesn't leak into block
                    // text. The command wrapper itself stays raw because
                    // downstream passes (bibliography, ref resolver,
                    // footnote pass) need the \cmd{arg} form.
                    var inner = NormaliseInlineCommands(arg);
                    return @"\" + cmd + "{" + inner + "}";
                }
                if (cmd is "textsuperscript" or "textsubscript")
                    return ScriptMark(cmd, arg.Contains('\\') ? NormaliseInlineCommands(arg) : arg);
                if (IsCodeDisplayInlineCommand(cmd) || LooksLikeCodeCommand(cmd))
                    return "`" + arg + "`";
                if (IsMarkdownInlineWrapper(cmd) && MarkdownInlineWrappers.TryGetValue(cmd, out var wrap))
                    return wrap.Open + arg + wrap.Close;
                return arg;
            });
            guard++;
        } while (prev != text && guard < 10);

        // 2026-04-25: strip bare layout macros — commands without {arg}
        // that just emit layout instructions the block model can't
        // express. Previously these leaked into block text as raw
        // "\noindent", "\hfill", "\\", "\\[-3pt]", etc.
        // Explicit allow-list keeps false positives low; unlisted bare
        // \cmd names still pass through in case the user relies on
        // them in a literal LaTeX passthrough block.
        text = Regex.Replace(
            text,
            @"\\(noindent|hfill|vfill|hspace\*?|vspace\*?|bigskip|medskip|smallskip|par|newline|linebreak|pagebreak|clearpage|newpage|quad|qquad"
            // \null (an empty box, for a blank page) and \cleardoublepage: layout too (2 Dec 2026).
            + @"|null|cleardoublepage"
            // Font sizes & series/shape switches (bare) — layout only.
            + @"|tiny|scriptsize|footnotesize|small|normalsize|large|Large|LARGE|huge|Huge"
            + @"|bfseries|mdseries|itshape|slshape|scshape|upshape|rmfamily|sffamily|ttfamily"
            + @"|em|it|bf|sl|sc|rm|sf|tt|normalfont"
            // Structural / layout directives that the parser already
            // emits as dedicated blocks (or ignores in block text).
            + @"|frontmatter|mainmatter|backmatter|appendix|maketitle|makeatletter|makeatother"
            + @"|tableofcontents|listoffigures|listoftables|printbibliography|printindex"
            + @"|centering|raggedright|raggedleft|flushleft|flushright"
            // Table rule macros — if they survive into cell text it
            // means the table parser leaked them; strip so the cell
            // text is clean regardless.
            + @"|hline|toprule|midrule|bottomrule|cline|cmidrule|hrule|vrule"
            // Date / misc markers rendered as text but with no block model.
            + @"|today"
            + @")\b",
            "");
        // FontAwesome icon commands (fontawesome, fontawesome5, academicons):
        // \faGithub, \faicon{linkedin}, \faIcon{env}, \ai{orcid}. These are
        // glyph-only — safe to drop from block text; the user's CV will
        // still read correctly without the icon.
        text = Regex.Replace(text, @"\\fa[A-Z][A-Za-z]*\b\s*\{?\s*\}?", "");
        text = Regex.Replace(text, @"\\faIcon\s*\{[^{}]*\}", "");
        text = Regex.Replace(text, @"\\faicon\s*\{[^{}]*\}", "");
        text = Regex.Replace(text, @"\\ai\s*\{[^{}]*\}", "");
        // Line-break \\ and \\[3pt] / \\[-3pt]. Drop the spacing — it's
        // layout-only. Keeps double backslashes inside math environments
        // safe since this runs on paragraph/list text, not math.
        // The \protect a heading puts before its \\ goes with it: left alone before the space, it swallowed that space in
        // the PDF, "First heading:The line" (launch-bot #253, 19 Nov 2026). Lilia's heading is one line of text, which the
        // editor, the outline, the HTML preview and the Word and Typst exports show as typed, so the break is a space.
        text = Regex.Replace(text, @"(?:\\protect\s*)?\\\\\s*(?:\[[^\]]*\])?", " ");
        // NOTE: we deliberately do NOT unwrap stray `{X}` pairs here.
        // That would break preserved commands like \cite{key} whose
        // braces are part of the reference syntax downstream
        // components depend on (citation harvest, ref extraction).

        // Common LaTeX typography artefacts. A tie between two characters stays a tie (Ties).
        text = Ties(text).Replace("\\,", " ").Replace("\\ ", " ");
        // Literal-character escapes: \&, \%, \#, \_, \$ render as the bare
        // char. Without this, imported text shows "R\&D" instead of "R&D".
        text = Regex.Replace(text, @"\\([&%#_$])", "$1");
        // After the escapes (\& is text). A group left once its commands are flattened ("{\large {Dec, 2026}}", "{\textbf{\Large Degree}\par}") is TeX
        // grouping: its braces printed, "{ Dec, 2026}" (a thesis title page, 2 Dec 2026). From the innermost out; a command's
        // argument (\cite{key}) keeps its braces (BareGroup). Bold of bold ("****Name****") is bold once.
        for (var pass = 0; pass < 4 && text.Contains('{'); pass++)
        {
            var grouped = BareGroup.Replace(text, m => m.Groups[1].Value);
            if (grouped == text) break;
            text = grouped;
        }
        text = Regex.Replace(text, @"\*\*\*\*([^*]+)\*\*\*\*", "**$1**");
        // Collapse double spaces introduced by the stripping.
        text = Regex.Replace(text, @"[ \t]{2,}", " ");
        return text.Trim().Replace(TextBackslashMark.ToString(), @"\textbackslash{}");
    }

    /// <summary>Where a \textbackslash stood while the normaliser runs (launch-bot #252, 19 Nov 2026).</summary>
    private const char TextBackslashMark = '';

    private static readonly Regex VerbInlineRx = new(
        @"\\verb\*?([^a-zA-Z\s])(.*?)\1",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex LstInlineRx = new(
        @"\\lstinline(?:\[[^\]]*\])?([^a-zA-Z\s])(.*?)\1",
        RegexOptions.Singleline | RegexOptions.Compiled);
    private static readonly Regex MintInlineRx = new(
        @"\\mintinline\{[^{}]*\}([^a-zA-Z\s])(.*?)\1",
        RegexOptions.Singleline | RegexOptions.Compiled);

    private static string CollapseVerbInlines(string text)
    {
        // Run each rx once in order — bodies can't overlap so a single
        // pass suffices. Inside verbatim envs these strings don't exist
        // (the env is matched as a whole by the structural dispatcher),
        // so there's no risk of trampling env bodies.
        text = VerbInlineRx.Replace(text, m => "`" + m.Groups[2].Value + "`");
        text = LstInlineRx.Replace(text, m => "`" + m.Groups[2].Value + "`");
        text = MintInlineRx.Replace(text, m => "`" + m.Groups[2].Value + "`");
        return text;
    }

    private static bool LooksLikeCodeCommand(string cmd)
    {
        // Heuristic: unknown macros whose name hints at code/command display.
        // Keeps false-positive risk low (only triggers when the user clearly
        // intended the macro to render monospace).
        return cmd.EndsWith("code", StringComparison.OrdinalIgnoreCase)
            || cmd.EndsWith("cmd", StringComparison.OrdinalIgnoreCase)
            || cmd.EndsWith("command", StringComparison.OrdinalIgnoreCase)
            || cmd.EndsWith("macro", StringComparison.OrdinalIgnoreCase)
            || cmd.Equals("lstinline", StringComparison.OrdinalIgnoreCase)
            || cmd.Equals("mintinline", StringComparison.OrdinalIgnoreCase);
    }

    private void ParseContent(string content, ImportDocument document, LatexImportOptions options, IReadOnlyList<string>? tikz = null)
    {
        var elementOrder = 0;
        var remaining = content;
        tikz ??= Array.Empty<string>();

        while (!string.IsNullOrWhiteSpace(remaining))
        {
            // Find the next structural element
            var matches = new List<(Match match, string type)>();

            // A TikZ picture outside a figure (its placeholder, see StashTikz), with
            // the display math or the \resizebox it sits in. Added first so it wins
            // a tie with the display-math matcher on \[ \begin{tikzcd} … \].
            if (tikz.Count > 0)
            {
                var bareTikz = BareTikzRx.Match(remaining);
                if (bareTikz.Success)
                    matches.Add((bareTikz, "tikz"));
            }

            // Sections — \chapter / \section / \subsection / \subsubsection / \paragraph / \subparagraph (P1-1).
            // Their levels depend on the class: in a report or book \chapter is level 1 (HeadingCommands).
            // Section title allows one level of nested braces so cases
            // like \section{The \texttt{deploy} command} capture the
            // full title instead of truncating at the first `}`.
            // amsart's \specialsection{…} (a section head in capitals) too: its braces were dropped and it ran into the next
            // paragraph, "Undefined control sequence" (launch-bot #243, 19 Nov 2026). A section heading here.
            var sectionMatch = Regex.Match(remaining, @"\\(chapter|section|subsection|subsubsection|paragraph|subparagraph|specialsection)\*?\s*\{((?:[^{}]|\{[^{}]*\})+)\}");
            if (sectionMatch.Success)
            {
                CheckRegexDispatchDrift(sectionMatch.Groups[1].Value, "section-regex");
                matches.Add((sectionMatch, "section"));
            }

            // \part has no heading level in Lilia (a chapter is level 1 in a book): kept as raw LaTeX, which the PDF prints
            // as the part page and its contents entry. It was a paragraph of its source, or lost (the sweep's chunk 7).
            var partMatch = Regex.Match(remaining, @"\\part\*?\s*(?:\[[^\]]*\])?\s*\{((?:[^{}]|\{[^{}]*\})+)\}");
            if (partMatch.Success)
                matches.Add((partMatch, "part"));
            var tocMatch = Regex.Match(remaining, @"\\tableofcontents\b");
            if (tocMatch.Success)
                matches.Add((tocMatch, "toc"));
            // \appendix starts the appendices (launch-bot #146, 18 Nov 2026): it was dropped, so their sections numbered on.
            var appendixMatch = Regex.Match(remaining, @"\\appendix(?![A-Za-z@])\s*");
            if (appendixMatch.Success)
                matches.Add((appendixMatch, "appendix"));
            // \addcontentsline is kept as raw LaTeX, like \part: it is how an unnumbered heading (a thesis's
            // \chapter*{Acknowledgements}) gets into the contents, and Lilia's heading has no such entry of its own. The
            // flattener printed "toc{chapter}{Acknowledgements}" and the contents lost the entry (launch-bot #183, 19 Nov 2026).
            var contentsLineMatch = Regex.Match(remaining, @"\\addcontentsline\s*\{[^{}]*\}\s*\{[^{}]*\}\s*\{(?:[^{}]|\{[^{}]*\})*\}");
            if (contentsLineMatch.Success)
                matches.Add((contentsLineMatch, "contentsline"));
            // \addtocontents{toc}{\vspace{1em}} likewise: it shapes the contents page, and printed "toc{ }" (launch-bot #237,
            // 19 Nov 2026). Kept as raw LaTeX, as \addcontentsline is.
            var addToContentsMatch = Regex.Match(remaining, @"\\addtocontents\s*\{[^{}]*\}\s*\{(?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*\}");
            if (addToContentsMatch.Success)
                matches.Add((addToContentsMatch, "contentsline"));
            // A \rule on its own (a thesis's "Signed:" line, a title page's horizontal line) is kept as raw LaTeX, so it still
            // draws: the flattener printed its sizes, "25em0.5pt" (launch-bot #237, 19 Nov 2026).
            // Only one that starts its own line: inside a group (\textbf{…}) a split would break it; the flattener drops that one.
            var ruleMatch = Regex.Match(remaining, @"(?m)^[ \t]*\\rule\s*(?:\[[^\]]*\])?\s*\{[^{}]*\}\s*\{[^{}]*\}");
            if (ruleMatch.Success)
                matches.Add((ruleMatch, "rule"));
            // An image on its own line, outside any figure (a title page's logo): a figure without a caption. Its file name
            // was a paragraph (2 Dec 2026). The line break after it may carry its space (\\[3\MySkip]: Calculus Made Easy's
            // publisher's mark, its \Graphic read as the picture it places, 4 Dec 2026, the third reader pass).
            var bareImageMatch = Regex.Match(remaining, @"(?m)^[ \t]*\\includegraphics\*?(?:\[([^\]]*)\])?\{([^{}]+)\}[ \t]*(?:\\\\\*?(?:[ \t]*\[[^\]\n]*\])?)?[ \t]*%?[ \t]*\r?$");
            if (bareImageMatch.Success && options.PreserveFigures)
                matches.Add((bareImageMatch, "image"));

            // Equation environments
            if (options.ConvertEquationEnvironments)
            {
                // The star is captured (group 3) rather than matched and thrown away. It
                // used to sit outside the group, so align* came back as "align" and
                // was re-wrapped unstarred — every unnumbered equation imported as a
                // numbered one. The backreference now requires the same star on
                // \end as on \begin, which is what LaTeX requires too.
                var eqEnvMatch = Regex.Match(remaining, @"\\begin\{(equation|align|gather|multline|eqnarray)(\*?)\}([\s\S]*?)\\end\{\1\2\}", RegexOptions.Singleline);
                if (eqEnvMatch.Success)
                    matches.Add((eqEnvMatch, "equation_env"));
            }

            // Display math $$...$$ and \[...\]
            if (options.ConvertDisplayMath)
            {
                // Neither $$ may be an escaped \$ and a $: in $\$$1000 … $\$$5 the two "\$$" were read as a display
                // formula, which swallowed everything between them (11,895 characters in one paper; launch-bot #144,
                // 17 Nov 2026). A $ is escaped when an odd run of backslashes precedes it (\\$$ is a line break, then $$).
                var displayMathMatch = Regex.Match(remaining, NotEscaped + @"\$\$([\s\S]*?)" + NotEscaped + @"\$\$", RegexOptions.Singleline);
                if (displayMathMatch.Success)
                    matches.Add((displayMathMatch, "displaymath_dollar"));

                // A line break with a skip, \\[2ex], is not display maths (3 Dec 2026: a book's title page,
                // "{\Large TITLE}\\[2ex] BY …", opened a formula that swallowed half the book up to the next \]).
                var bracketMathMatch = Regex.Match(remaining, NotEscaped + @"\\\[([\s\S]*?)" + NotEscaped + @"\\\]", RegexOptions.Singleline);
                if (bracketMathMatch.Success)
                    matches.Add((bracketMathMatch, "displaymath_bracket"));

                // \begin{displaymath}…\end{displaymath} — same shape as
                // the dollar form, just the env-named variant. Routes to
                // the same case branch.
                var displaymathEnvMatch = Regex.Match(remaining, @"\\begin\{displaymath\}([\s\S]*?)\\end\{displaymath\}", RegexOptions.Singleline);
                if (displaymathEnvMatch.Success)
                    matches.Add((displaymathEnvMatch, "displaymath_dollar"));

                // \begin{math}…\end{math} — env form of inline math.
                // Same handling as displaymath; we don't distinguish
                // inline-vs-display once it's a block.
                var mathEnvMatch = Regex.Match(remaining, @"\\begin\{math\}([\s\S]*?)\\end\{math\}", RegexOptions.Singleline);
                if (mathEnvMatch.Success)
                    matches.Add((mathEnvMatch, "displaymath_dollar"));
            }

            // Code environments — capture the optional [args] / {args} so language extraction works
            if (options.ConvertCodeEnvironments)
            {
                var codeMatch = Regex.Match(remaining, @"\\begin\{(lstlisting|verbatim|minted)\}(\[[^\]]*\])?(\{[^}]*\})?([\s\S]*?)\\end\{\1\}", RegexOptions.Singleline);
                if (codeMatch.Success)
                    matches.Add((codeMatch, "code"));
            }

            // Figure environments — match both \begin{figure} and \begin{figure*}.
            // The starred form spans both columns in a 2-col layout; we capture
            // that via the `span` attribute on the emitted figure block.
            if (options.PreserveFigures)
            {
                var figureMatch = Regex.Match(remaining, @"\\begin\{figure(\*?)\}(?:\[[^\]]*\])?([\s\S]*?)\\end\{figure\1\}", RegexOptions.Singleline);
                if (figureMatch.Success)
                    matches.Add((figureMatch, figureMatch.Groups[1].Value == "*" ? "figure*" : "figure"));

                // wrapfigure — \begin{wrapfigure}{l|r}{width}…\end{wrapfigure}.
                // Same downstream handling as figure (extract \includegraphics
                // + \caption); just a different opener. Without this we leak
                // the entire env body as raw LaTeX.
                var wrapFigureMatch = Regex.Match(
                    remaining,
                    @"\\begin\{wrapfigure\}(?:\[[^\]]*\])?\{[^}]*\}\{[^}]*\}([\s\S]*?)\\end\{wrapfigure\}",
                    RegexOptions.Singleline);
                if (wrapFigureMatch.Success)
                    matches.Add((wrapFigureMatch, "figure"));

                // Tufte-LaTeX margin floats — same shape as figure (one
                // optional offset arg, then body with \includegraphics +
                // \caption). marginlisting / margintable are similar; we
                // route them all through the figure handler so the body's
                // image + caption surface correctly.
                var marginFigureMatch = Regex.Match(
                    remaining,
                    @"\\begin\{marginfigure\}(?:\[[^\]]*\])?([\s\S]*?)\\end\{marginfigure\}",
                    RegexOptions.Singleline);
                if (marginFigureMatch.Success)
                    matches.Add((marginFigureMatch, "figure"));

                // acmart's teaser, the figure under the title: a figure marked as the teaser, its image kept. As an unknown
                // environment it was raw LaTeX after \maketitle, never printed, and its image was dropped (launch-bot #242).
                var teaserMatch = Regex.Match(remaining, @"\\begin\{teaserfigure\}([\s\S]*?)\\end\{teaserfigure\}", RegexOptions.Singleline);
                if (teaserMatch.Success)
                    matches.Add((teaserMatch, "teaser"));

                // Replace wrapfigure regex with a flexible opener — real
                // usage is `\begin{wrapfigure}[lines]{l|r}[overhang]{width}`
                // (4 args: [lines]{align}[overhang]{width}). The previous
                // regex only matched 2-arg form so 4-arg variants leaked.
                var wrapFigureFlexMatch = Regex.Match(
                    remaining,
                    @"\\begin\{wrapfigure\}(?:\s*(?:\[[^\]]*\]|\{[^}]*\}))*([\s\S]*?)\\end\{wrapfigure\}",
                    RegexOptions.Singleline);
                if (wrapFigureFlexMatch.Success)
                    matches.Add((wrapFigureFlexMatch, "figure"));

                var marginTableMatch = Regex.Match(
                    remaining,
                    @"\\begin\{margintable\}(?:\[[^\]]*\])?([\s\S]*?)\\end\{margintable\}",
                    RegexOptions.Singleline);
                if (marginTableMatch.Success)
                    matches.Add((marginTableMatch, "table"));

                var marginListingMatch = Regex.Match(
                    remaining,
                    @"\\begin\{marginlisting\}(?:\[[^\]]*\])?([\s\S]*?)\\end\{marginlisting\}",
                    RegexOptions.Singleline);
                if (marginListingMatch.Success)
                    matches.Add((marginListingMatch, "figure"));
            }

            // Table environments — same starred-variant handling as figures.
            if (options.ConvertTables)
            {
                var tableMatch = Regex.Match(remaining, @"\\begin\{table(\*?)\}(?:\[[^\]]*\])?([\s\S]*?)\\end\{table\1\}", RegexOptions.Singleline);
                if (tableMatch.Success)
                    matches.Add((tableMatch, tableMatch.Groups[1].Value == "*" ? "table*" : "table"));

                // longtable — \begin{longtable}{spec}body…\end{longtable}.
                // Same column-spec brace-balanced regex as bare tabular;
                // rows have \endfirsthead / \endhead / \endfoot directives
                // that we strip in ParseTabular. Emits as a `tabular` match
                // so it goes through the same case branch.
                var longtableMatch = Regex.Match(
                    remaining,
                    @"\\begin\{longtable\}(?:\[[^\]]*\])?\{((?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*)\}([\s\S]*?)\\end\{longtable\}",
                    RegexOptions.Singleline);
                if (longtableMatch.Success)
                    matches.Add((longtableMatch, "tabular"));

                // supertabular / sidewaystable / wraptable — table variants
                // with the same column-spec + body shape as tabular. All
                // route through the same case branch.
                var supertabularMatch = Regex.Match(
                    remaining,
                    @"\\begin\{supertabular\}(?:\[[^\]]*\])?\{((?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*)\}([\s\S]*?)\\end\{supertabular\}",
                    RegexOptions.Singleline);
                if (supertabularMatch.Success)
                    matches.Add((supertabularMatch, "tabular"));

                var sidewaysMatch = Regex.Match(
                    remaining,
                    @"\\begin\{sidewaystable\}(?:\[[^\]]*\])?([\s\S]*?)\\end\{sidewaystable\}",
                    RegexOptions.Singleline);
                if (sidewaysMatch.Success)
                    matches.Add((sidewaysMatch, "table"));

                var wrapTableMatch = Regex.Match(
                    remaining,
                    @"\\begin\{wraptable\}(?:\[[^\]]*\])?\{[^}]*\}\{[^}]*\}([\s\S]*?)\\end\{wraptable\}",
                    RegexOptions.Singleline);
                if (wrapTableMatch.Success)
                    matches.Add((wrapTableMatch, "table"));

                // Bare tabular — \begin{tabular}{spec}…\end{tabular} with no
                // surrounding \begin{table} float wrapper. Without this the
                // env falls into the unknown-env catch-all and the user sees
                // raw \begin{tabular} latex in the preview (SG-117). When a
                // table wraps it, the table regex matches earlier and wins
                // the OrderBy(Index).First() race so this never double-fires.
                // Column spec uses brace-balanced match up to 3 levels deep
                // so `>{\itshape}c` and `@{\hspace{3cm}}r@{}` parse cleanly.
                // Without this, `[^}]*` truncates at the first `}` and the
                // remaining spec leaks into the body as a phantom row.
                var bareTabularMatch = Regex.Match(
                    remaining,
                    @"\\begin\{tabular\}(?:\[[^\]]*\])?\{((?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*)\}([\s\S]*?)\\end\{tabular\}",
                    RegexOptions.Singleline);
                if (bareTabularMatch.Success)
                    matches.Add((bareTabularMatch, "tabular"));
            }

            // Lists — itemize / enumerate / description (P0-1)
            // Matched to its own \end, not the first one: a nested list's \end{itemize} ended the outer
            // list, and its items leaked into a paragraph as "\item … itemize" (26 Oct 2026).
            var listMatch = BalancedListMatch(remaining);
            if (listMatch.Success)
                matches.Add((listMatch, "list"));

            // Theorem-style environments (P0-6) — we accept any of the names in TheoremEnvironments
            // And those the source declares itself (launch-bot #230).
            var theoremPattern = @"\\begin\{(" + string.Join("|", TheoremEnvironments.Keys.Concat(document.Metadata.DeclaredTheorems.Keys)
                .Distinct(StringComparer.OrdinalIgnoreCase).Select(Regex.Escape)) + @")\}(\[[^\]]*\])?([\s\S]*?)\\end\{\1\}";
            var theoremMatch = Regex.Match(remaining, theoremPattern, RegexOptions.Singleline | RegexOptions.IgnoreCase);
            if (theoremMatch.Success)
                matches.Add((theoremMatch, "theorem"));

            // Algorithm float: \begin{algorithm}[H] \caption{..} \label{..}
            //   \begin{algorithmic}[1] ... \end{algorithmic} \end{algorithm}
            // Must be matched before the catch-all env and AFTER any theorem
            // match resolution so it doesn't collide.
            var algorithmMatch = Regex.Match(remaining, @"\\begin\{algorithm\}(?:\[[^\]]*\])?([\s\S]*?)\\end\{algorithm\}", RegexOptions.Singleline);
            if (algorithmMatch.Success)
                matches.Add((algorithmMatch, "algorithm"));

            // Abstract environment (P0-7)
            var abstractMatch = Regex.Match(remaining, @"\\begin\{abstract\}([\s\S]*?)\\end\{abstract\}", RegexOptions.Singleline);
            if (abstractMatch.Success)
                matches.Add((abstractMatch, "abstract"));

            // Bibliography environment (P0-9)
            var bibMatch = Regex.Match(remaining, @"\\begin\{thebibliography\}(?:\{[^}]*\})?([\s\S]*?)\\end\{thebibliography\}", RegexOptions.Singleline);
            if (bibMatch.Success)
                matches.Add((bibMatch, "bibliography"));

            // Blockquote environments. csquotes' displayquote too, with its optional [citation][punctuation]: Mathpix
            // writes it for a quoted passage, and without csquotes loaded it stopped the compile ("Environment
            // displayquote undefined", the launch bot's notebook G, 21 Nov 2026).
            var quoteMatch = Regex.Match(remaining, @"\\begin\{(quote|quotation|verse|displayquote)\}(?:\[[^\]]*\]){0,2}([\s\S]*?)\\end\{\1\}", RegexOptions.Singleline);
            if (quoteMatch.Success)
                matches.Add((quoteMatch, "blockquote"));

            // Pass-through environments (spacing, center, flushleft, size/weight).
            // They add styling only, no structure — drop the wrapper and splice
            // the body back into the stream so \section inside \begin{spacing}
            // still becomes a heading block instead of being slurped into embed.
            // Opener args can appear in any order — `\begin{minipage}[t]{0.48\textwidth}`
            // and `\begin{tcolorbox}{title}` both legal. Brace arg also
            // tolerates one level of nested braces (`{0.48\textwidth}`,
            // `{\dimexpr…}`). Pre-fix this regex required brace-then-
            // bracket and skipped the brace when bracket came first,
            // leaking the opener into the body as a phantom paragraph.
            var passThroughMatch = Regex.Match(
                remaining,
                @"\\begin\{([A-Za-z*]+)\}(?:\s*(?:\[[^\]]*\]|\{(?:[^{}]|\{[^{}]*\})*\}))*([\s\S]*?)\\end\{\1\}",
                RegexOptions.Singleline);
            // Not one the source declares as a theorem: "rem" is unwrapped here as a Spanish wrapper, and an amsart paper's
            // \newtheorem{rem}{Remark} lost its label, "Remark text." (launch-bot #230, 19 Nov 2026).
            if (passThroughMatch.Success && IsPassThroughEnvironment(passThroughMatch.Groups[1].Value)
                && !KeptBeamerBlock(document, passThroughMatch.Groups[1].Value)
                && !document.Metadata.DeclaredTheorems.ContainsKey(passThroughMatch.Groups[1].Value))
            {
                var before = remaining[..passThroughMatch.Index];
                var body = passThroughMatch.Groups[2].Value;
                if (passThroughMatch.Groups[1].Value == "minipage") body = MinipageBody(body);
                var after = remaining[(passThroughMatch.Index + passThroughMatch.Length)..];
                remaining = before + body + after;
                continue; // restart the match search against the rewritten stream
            }

            // Catch-all: any \begin{X}…\end{X} not handled above (P1-6).
            // Is*Environment helpers run the Stage-3 parallel check —
            // same behaviour, plus drift logging when the catalog's
            // handler_kind disagrees with the HashSet.
            // Not one inside inline maths: `$A = \begin{pmatrix}…\end{pmatrix}$` was cut into a paragraph ending in "$", a
            // raw block and a paragraph starting with "$", which LaTeX refused ("Missing $ inserted"; bot #51, 10 Nov).
            var unknownEnvMatch = FirstOutsideInlineMath(UnknownEnvRx, remaining);
            if (unknownEnvMatch is { Success: true }
                && (!IsKnownEnvironment(unknownEnvMatch.Groups[1].Value) || KeptBeamerBlock(document, unknownEnvMatch.Groups[1].Value))
                && !IsTheoremEnvironment(unknownEnvMatch.Groups[1].Value))
                matches.Add((unknownEnvMatch, "unknown_env"));

            // Find the first match
            if (matches.Count == 0)
            {
                // No more special elements - add remaining as paragraphs
                AddParagraphs(remaining, document, ref elementOrder);
                break;
            }

            var firstMatch = matches.OrderBy(m => m.match.Index).First();

            // Add text before the match as paragraphs
            if (firstMatch.match.Index > 0)
            {
                var textBefore = remaining[..firstMatch.match.Index];
                AddParagraphs(textBefore, document, ref elementOrder);
            }

            // Source consumed beyond the match itself (a heading's trailing \label).
            var consumedAfterMatch = 0;
            // Source put back in front of what is left, read next (a minipage figure taken out of a theorem).
            var readNext = "";

            // Handle the matched element
            switch (firstMatch.type)
            {
                case "section":
                    var sectionType = firstMatch.match.Groups[1].Value;
                    var sectionStarredCheckName = sectionType;
                    if (sectionType == "specialsection") sectionType = "section";
                    // \section*{…} — unnumbered, and out of the table of contents.
                    var sectionStarred = firstMatch.match.Value.StartsWith($"\\{sectionStarredCheckName}*", StringComparison.Ordinal);
                    // The \label that names the section follows its title. It used to
                    // be left in the stream, where the paragraph splitter saw a
                    // paragraph starting with \label and dropped the whole of it —
                    // the section's first paragraph vanished, and every \ref to the
                    // section dangled.
                    var afterSection = remaining[(firstMatch.match.Index + firstMatch.match.Length)..];
                    // After the title, a book's headings often set a mark or an index entry first
                    // (\chapter{Intro}\markboth{…}{…}\label{ch:intro}): the \label is still the heading's. A \label written
                    // inside the title is the heading's too (\chapter{Intro\label{ch:intro}}): it stayed in the title, raw,
                    // and \ref{ch:intro} printed as typed (the tester's book, 4 Dec 2026).
                    var sectionLabel = HeadingLabelAfter.Match(afterSection);
                    if (sectionLabel.Success) consumedAfterMatch = sectionLabel.Length;
                    var rawTitle = firstMatch.match.Groups[2].Value;
                    string? labelInTitle = null;
                    rawTitle = Regex.Replace(rawTitle, @"\s*\\label\{([^}]+)\}", m => { labelInTitle ??= m.Groups[1].Value.Trim(); return ""; });
                    var sectionTitle = NormaliseInlineCommands(rawTitle);
                    // A class Lilia doesn't know whose body has \chapter reads as a chapter class (ImportMetadata.UsesChapters).
                    var documentClass = !Lilia.Core.Models.HeadingCommands.HasChapters(document.Metadata.DocumentClass) && document.Metadata.UsesChapters
                        ? "report"
                        : document.Metadata.DocumentClass;
                    var level = Lilia.Core.Models.HeadingCommands.LevelOf(sectionType, documentClass);
                    // A chapter class has one more level (\chapter on top), so its deepest command
                    // (\subparagraph, level 6) still passes the article-sized limit.
                    var maxLevel = options.MaxHeadingLevelForSection
                        + (Lilia.Core.Models.HeadingCommands.HasChapters(documentClass) ? 1 : 0);

                    if (level >= options.MinHeadingLevelForSection && level <= maxLevel)
                    {
                        document.Elements.Add(new ImportHeading
                        {
                            Order = elementOrder++,
                            Level = level,
                            Text = sectionTitle,
                            Label = sectionLabel.Success ? sectionLabel.Groups["key"].Value.Trim() : labelInTitle,
                            Numbered = !sectionStarred,
                        });
                    }
                    else
                    {
                        document.Elements.Add(new ImportParagraph
                        {
                            Order = elementOrder++,
                            Text = sectionTitle,
                            Style = ParagraphStyle.Title,
                            Formatting = [new FormattingSpan { Start = 0, Length = sectionTitle.Length, Type = FormattingType.Bold }]
                        });
                    }
                    break;

                case "equation_env":
                    {
                        var envName = firstMatch.match.Groups[1].Value; // equation/align/gather/multline — never starred
                        var starred = firstMatch.match.Groups[2].Value == "*";
                        var rawLatex = firstMatch.match.Groups[3].Value.Trim();
                        // P1-4: lift \label{...} out of the equation body so the editor can store it as block metadata.
                        // Not when several lines each have one (align, gather): the block holds one label, and
                        // lifting the first dropped the others, so \eqref to them printed ??. They stay on their
                        // lines; the export keeps a body's own labels (EquationLatex).
                        var labelExtract = Regex.Match(rawLatex, @"\\label\{([^}]+)\}");
                        if (Regex.Matches(rawLatex, @"\\label\{").Count > 1) labelExtract = Match.Empty;
                        // A label on a later row of align or gather numbers that row: lifted to the block, it went to the
                        // top and \eqref printed the first row's number (the connector test, 17 Nov 2026). It stays on
                        // its row; only a first row's label (or a single equation's) is the block's.
                        if (labelExtract.Success && envName is not ("equation" or "multline")
                            && rawLatex[..labelExtract.Index].Contains(@"\\", StringComparison.Ordinal)) labelExtract = Match.Empty;
                        if (labelExtract.Success)
                        {
                            rawLatex = rawLatex.Replace(labelExtract.Value, "").Trim();
                        }
                        // P1-3: re-wrap align/gather/multline so KaTeX can render the alignment markers.
                        var wrappedLatex = envName == "equation"
                            ? rawLatex
                            : $"\\begin{{{envName}}}\n{rawLatex}\n\\end{{{envName}}}";
                        document.Elements.Add(new ImportEquation
                        {
                            Order = elementOrder++,
                            LatexContent = wrappedLatex,
                            ConversionSucceeded = true,
                            IsInline = false,
                            // The star, as numbering. The renderer puts it back.
                            Numbered = !starred,
                            Label = labelExtract.Success ? labelExtract.Groups[1].Value.Trim() : null,
                        });
                    }
                    break;

                case "displaymath_dollar":
                case "displaymath_bracket":
                    document.Elements.Add(new ImportEquation
                    {
                        Order = elementOrder++,
                        LatexContent = firstMatch.match.Groups[1].Value.Trim(),
                        ConversionSucceeded = true,
                        IsInline = false,
                        // \[…\], $$…$$ and displaymath are unnumbered display
                        // maths. Left at the default they imported as numbered and
                        // exported as \begin{equation}, printing an (n) the source
                        // never had and shifting every later number.
                        Numbered = false,
                    });
                    break;

                case "code":
                    {
                        // Groups: 1=env name, 2=optional [bracket arg], 3=optional {brace arg}, 4=body
                        var envName = firstMatch.match.Groups[1].Value;
                        var bracketArg = firstMatch.match.Groups[2].Success ? firstMatch.match.Groups[2].Value : "";
                        var braceArg = firstMatch.match.Groups[3].Success ? firstMatch.match.Groups[3].Value : "";
                        var body = firstMatch.match.Groups[4].Value.Trim();

                        // P0-5: extract language. lstlisting uses [language=X]; minted uses {lang}; verbatim has none.
                        string? lang = null;
                        string? listingCaption = null, listingLabel = null;
                        if (envName == "lstlisting" && bracketArg.Length > 0)
                        {
                            var langMatch = Regex.Match(bracketArg, @"language\s*=\s*([A-Za-z0-9+#\-]+)", RegexOptions.IgnoreCase);
                            if (langMatch.Success) lang = langMatch.Groups[1].Value.ToLowerInvariant();
                            // caption={…} and label={…}: a listing referred to as Listing~\ref{lst:x}.
                            listingCaption = ListingOption(bracketArg, "caption") is { } c ? NormaliseInlineCommands(c) : null;
                            listingLabel = ListingOption(bracketArg, "label");
                        }
                        else if (envName == "minted" && braceArg.Length > 0)
                        {
                            var inner = braceArg.Trim('{', '}').Trim();
                            if (inner.Length > 0) lang = inner.ToLowerInvariant();
                        }

                        document.Elements.Add(new ImportCodeBlock
                        {
                            Order = elementOrder++,
                            Text = body,
                            Language = lang,
                            Caption = listingCaption,
                            Label = listingLabel,
                            DetectionReason = CodeBlockDetectionReason.StyleName
                        });
                    }
                    break;

                case "part":
                    document.Elements.Add(new ImportLatexPassthrough
                    {
                        Order = elementOrder++,
                        LatexCode = firstMatch.match.Value.Trim(),
                        Description = "Part (raw LaTeX)",
                    });
                    break;

                case "contentsline":
                    document.Elements.Add(new ImportLatexPassthrough
                    {
                        Order = elementOrder++,
                        LatexCode = firstMatch.match.Value.Trim(),
                        Description = "Contents entry (raw LaTeX)",
                    });
                    break;

                case "rule":
                    document.Elements.Add(new ImportLatexPassthrough
                    {
                        Order = elementOrder++,
                        LatexCode = firstMatch.match.Value.Trim(),
                        Description = "Rule (raw LaTeX)",
                    });
                    break;

                case "toc":
                    document.Elements.Add(new ImportTableOfContents { Order = elementOrder++ });
                    break;

                case "image":
                    document.Elements.Add(new ImportImage
                    {
                        Order = elementOrder++,
                        Filename = firstMatch.match.Groups[2].Value.Trim(),
                        Width = WidthOf(firstMatch.match.Groups[1].Value),
                        Span = "column",
                        Data = [],
                    });
                    break;

                case "appendix":
                    document.Elements.Add(new ImportAppendixStart { Order = elementOrder++ });
                    break;

                case "tikz":
                    {
                        var raw = RestoreTikz(firstMatch.match.Value, tikz);
                        var source = Lilia.Core.Blocks.TikzFigure.Dedent(raw, IndentBefore(remaining, firstMatch.match.Index));
                        if (IsLoopWithoutPicture(source))
                        {
                            document.Elements.Add(new ImportLatexPassthrough
                            {
                                Order = elementOrder++,
                                LatexCode = source.Trim(),
                                Description = "Loop (raw LaTeX)",
                            });
                            break;
                        }
                        document.Elements.Add(new ImportTikzFigure
                        {
                            Order = elementOrder++,
                            Source = source,
                            Floating = false,
                            LatexCode = source,
                            Description = "TikZ picture",
                        });
                    }
                    break;

                case "figure":
                case "figure*":
                case "teaser":
                    {
                        // Extract includegraphics filename and caption (with balanced-brace caption walker).
                        // With starred/regular handling the content is now group 2; group 1 is the "*" flag.
                        // The wrapfigure / marginfigure matchers have only the body (group 1).
                        var figContent = firstMatch.match.Groups.Count > 2 ? firstMatch.match.Groups[2].Value : firstMatch.match.Groups[1].Value;
                        // In a figure, \captionof{figure}{…} is its \caption. It stayed in the picture's source, the block had
                        // no caption, and the export added an empty one that took the label: "Figure 1. A lune.", a bare
                        // "Figure 2", "See Figure 2" (18 Nov 2026, launch-bot #167). Only the figure's own, not one inside a
                        // minipage or group in it, where \caption would be outside a float once the block prints in place.
                        var withinFigure = figContent;
                        figContent = CaptionOfFigure.Replace(withinFigure, m => NestingAt(withinFigure, m.Index) == 0 ? @"\caption" : m.Value);
                        if (figContent.Contains(TikzOpen))
                        {
                            document.Elements.Add(TikzFigureFrom(firstMatch.match.Value, figContent, firstMatch.type == "figure*", tikz, elementOrder++));
                            break;
                        }
                        // An algorithm drawn in a figure (IEEE's template puts algorithmic in a figure):
                        // an algorithm block, not an empty image.
                        if (!figContent.Contains(@"\includegraphics", StringComparison.Ordinal)
                            && Regex.Match(figContent, @"\\begin\{algorithmic\}(\[[^\]]*\])?([\s\S]*?)\\end\{algorithmic\}") is { Success: true } inFigure)
                        {
                            var figCaption = MatchBalanced(figContent, "caption");
                            var figLabel = Regex.Match(figContent, @"\\label\{([^}]+)\}");
                            var algoCode = inFigure.Groups[2].Value.Trim();
                            document.Elements.Add(new ImportAlgorithm
                            {
                                Order = elementOrder++,
                                Caption = figCaption.HasValue ? CaptionText(figCaption.Value.Inner) : null,
                                Label = figLabel.Success ? figLabel.Groups[1].Value.Trim() : null,
                                Code = algoCode,
                                Lines = ParseAlgorithmicLines(algoCode),
                                LineNumbers = inFigure.Groups[1].Value.Contains("1", StringComparison.Ordinal),
                            });
                            break;
                        }
                        // A figure drawn in LaTeX itself, no image in it (\textcolor{gray!35}{\rule{0.6\textwidth}{4cm}}, a \fbox, a
                        // picture environment): a figure whose drawing is its source, as a TikZ figure's is, caption and label in
                        // their fields. It was an image figure with no image, the drawing dropped, and the check said nothing
                        // (11 Dec 2026).
                        if (IsDrawnFigure(figContent))
                        {
                            var drawn = TikzFigureFrom(firstMatch.match.Value, figContent, firstMatch.type is "figure*" or "teaser", tikz, elementOrder++);
                            drawn.Description = "Figure drawn in LaTeX";
                            document.Elements.Add(drawn);
                            break;
                        }
                        var figure = ReadImageFigure(figContent, firstMatch.type is "figure*" or "teaser", elementOrder++);
                        if (firstMatch.type == "teaser") figure.Span = "teaser";
                        document.Elements.Add(figure);
                    }
                    break;

                case "table":
                case "table*":
                    // The float's content is its last group: table and table* capture a placement first, sidewaystable
                    // and wraptable don't. Groups[2] read nothing for those two, and the table was lost (launch bot
                    // #105, 14 Nov 2026).
                    var tableContent = firstMatch.match.Groups[firstMatch.match.Groups.Count - 1].Value;
                    // Same brace-balanced col-spec regex as the bare-tabular
                    // matcher — `[^}]*` truncates on `>{\itshape}c` etc.
                    var tabularMatch = Regex.Match(tableContent, @"\\begin\{tabular\}(?:\[[^\]]*\])?\{((?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*)\}([\s\S]*?)\\end\{tabular\}", RegexOptions.Singleline);

                    if (tabularMatch.Success)
                    {
                        var table = ParseTabular(tabularMatch.Groups[2].Value);
                        table.Order = elementOrder++;
                        table.Span = firstMatch.type == "table*" ? "page" : "column";
                        // The float's caption and label sit outside the tabular.
                        var outside = tableContent.Remove(tabularMatch.Index, tabularMatch.Length);
                        var tableCaption = MatchBalanced(outside, "caption");
                        if (tableCaption.HasValue)
                            table.Caption = CaptionText(tableCaption.Value.Inner).Trim();
                        var tableLabel = Regex.Match(outside, @"\\label\{([^}]+)\}");
                        if (tableLabel.Success) table.Label = tableLabel.Groups[1].Value.Trim();
                        // A threeparttable's notes, under the tabular (tablenotes on its own too, [flushleft] or not).
                        var tableNotes = Regex.Match(outside, @"\\begin\{tablenotes\}(?:\[[^\]]*\])?([\s\S]*?)\\end\{tablenotes\}");
                        var unmarked = new List<string>();
                        if (tableNotes.Success) unmarked.AddRange(ReadTableNotes(tableNotes.Groups[1].Value, table));
                        document.Elements.Add(table);
                        // Text under the tabular in the float ("\smallskip \footnotesize Note: …", the EPUB comparison's paper,
                        // 3 Dec 2026) and a tablenotes item without a mark ("\item Source: …") have no cell to hang on: each is
                        // a paragraph right after the table. Both were dropped with the rest of the float (4 Dec 2026).
                        if (TextUnderTable(outside, tableNotes) is { } under) unmarked.Insert(0, under);
                        foreach (var note in unmarked)
                        {
                            var text = NormaliseInlineCommands(note);
                            if (string.IsNullOrWhiteSpace(text)) continue;
                            document.Elements.Add(new ImportParagraph
                            {
                                Order = elementOrder++,
                                Text = text,
                                Style = ParagraphStyle.Normal,
                                Formatting = ParseLatexFormatting(note),
                            });
                        }
                    }
                    else
                    {
                        // A table this parser can't read as rows (xltabular, tabularx, tblr …): the whole float as raw
                        // LaTeX, which the PDF prints as written. It was a paragraph of its source, which printed as
                        // text, or nothing (launch bot #105, 14 Nov 2026).
                        document.Elements.Add(new ImportLatexPassthrough
                        {
                            Order = elementOrder++,
                            LatexCode = firstMatch.match.Value.Trim(),
                            Description = "Table (raw LaTeX)",
                        });
                        document.Warnings.Add(new ImportWarning
                        {
                            Type = ImportWarningType.UnsupportedElement,
                            Message = "Could not parse table structure: kept as raw LaTeX"
                        });
                    }
                    break;

                case "tabular":
                    // Bare tabular — Groups[1] is the column spec, Groups[2]
                    // is the body (rows). Same downstream handling as a
                    // table-wrapped tabular but without a float float spec.
                    var bareTable = ParseTabular(firstMatch.match.Groups[2].Value);
                    bareTable.Order = elementOrder++;
                    bareTable.Span = "column";
                    document.Elements.Add(bareTable);
                    break;

                case "list":
                    {
                        var listKind = firstMatch.match.Groups[1].Value; // itemize | enumerate | description
                        var body = firstMatch.match.Groups[2].Value;
                        var listGroup = elementOrder;             // unique per list environment
                        // A numbered list's own start (enumitem's start=N, or \setcounter{enumi} read as one above).
                        int? startNumber = listKind == "enumerate"
                            && Regex.Match(body, @"^\s*\[[^\]]*\bstart\s*=\s*(\d+)") is { Success: true } startOpt
                            && int.Parse(startOpt.Groups[1].Value) is var n && n != 1 ? n : null;
                        foreach (var item in ReadListItems(body, listKind == "enumerate"))
                        {
                            item.StartNumber = startNumber;
                            // A description list keeps its \item[term] labels (launch-bot #227, 18 Nov 2026: the terms went).
                            item.IsDescription = listKind == "description";
                            item.Order = elementOrder++;
                            item.ListGroup = listGroup;
                            document.Elements.Add(item);
                        }
                    }
                    break;

                case "theorem":
                    {
                        var envName = firstMatch.match.Groups[1].Value;
                        var optTitle = firstMatch.match.Groups[2].Success
                            ? firstMatch.match.Groups[2].Value.Trim('[', ']')
                            : null;
                        var body = firstMatch.match.Groups[3].Value.Trim();
                        // Structure a theorem's text can't hold (a minipage of text, a list holding a display, a tabular):
                        // the theorem kept whole as raw LaTeX, which the PDF prints as written. Its minipage's list was
                        // moved out after it and its words before and after met, or its inner environments were left as raw
                        // text that compiled "with problems" (4 Dec 2026, the tester's stress batch: a remark holding a
                        // minipage holding an enumerate holding an align). A minipage figure or table is still its float.
                        if (NestedStructure(body) && !Regex.IsMatch(body, @"\\captionof|\\includegraphics|\\begin\{(?:figure|table|tikzpicture)"))
                        {
                            document.Elements.Add(new ImportLatexPassthrough
                            {
                                Order = elementOrder++,
                                LatexCode = RestoreTikz(firstMatch.match.Value.Trim(), tikz ?? []),
                                Description = $"{envName} with nested structure (raw LaTeX)",
                            });
                            var nestedNote = $"Kept a {envName} holding a minipage, a table or a list with displayed maths as raw LaTeX: Lilia's theorem block holds text and maths.";
                            if (!document.Warnings.Any(w => w.Message == nestedNote))
                                document.Warnings.Add(new ImportWarning { Type = ImportWarningType.UnsupportedElement, Message = nestedNote });
                            break;
                        }
                        // A minipage figure or table (\captionof) in a theorem or proof is its own float after it, with its
                        // caption and label: in the proof's text, its caption sat in a narrow column beside the proof and
                        // its \ref printed the wrong number (18 Nov 2026, launch-bot #140).
                        var floats = new System.Text.StringBuilder();
                        // A whole figure or table in a theorem is its own float after it, read as one: its minipages were
                        // taken out one by one below, so a figure's subfigures spilled after the example as text and
                        // "\linewidth" stopped the compile (launch-bot #202, 18 Nov 2026).
                        body = Regex.Replace(body, @"\\begin\{(figure\*?|table\*?)\}.*?\\end\{\1\}", fl =>
                        {
                            floats.Append('\n').Append(fl.Value).Append('\n');
                            return "";
                        }, RegexOptions.Singleline);
                        body = MinipageEnv.Replace(body, mp =>
                        {
                            var asFloat = MinipageBody(mp.Groups[1].Value);
                            if (!asFloat.StartsWith("\n\\begin{", StringComparison.Ordinal)) return mp.Value;
                            floats.Append(asFloat);
                            return "";
                        });
                        if (floats.Length > 0)
                        {
                            body = Regex.Replace(body, @"\\noindent\s*(?=\n|$)", "").Trim();
                            readNext = floats.ToString();
                        }
                        // The theorem's own label is one outside any environment in it: a \label in an equation or a
                        // minipage inside a proof was moved to the proof, leaving a whitespace-only line in the maths
                        // ("Missing $ inserted") and \eqref pointing at the proof (18 Nov 2026, launch-bot #162). Taken
                        // out with its line when it stands alone, so no blank line (a paragraph break) is left behind.
                        var labelExtract = Regex.Matches(body, @"\\label\{([^}]+)\}")
                            .FirstOrDefault(m => EnvironmentDepth(body, m.Index) == 0);
                        string? label = null;
                        if (labelExtract is not null)
                        {
                            label = labelExtract.Groups[1].Value;
                            var lineStart = body.LastIndexOf('\n', Math.Max(0, labelExtract.Index - 1)) + 1;
                            var lineEnd = body.IndexOf('\n', labelExtract.Index + labelExtract.Length);
                            var line = body[lineStart..(lineEnd < 0 ? body.Length : lineEnd)];
                            body = line.Trim() == labelExtract.Value
                                ? (body[..lineStart] + (lineEnd < 0 ? "" : body[(lineEnd + 1)..])).Trim()
                                : body.Remove(labelExtract.Index, labelExtract.Length).Trim();
                        }
                        document.Elements.Add(new ImportTheorem
                        {
                            Order = elementOrder++,
                            // The source's own declaration first: its printed name says the kind, and the name stays.
                            EnvironmentType = document.Metadata.DeclaredTheorems.TryGetValue(envName, out var declared) ? declared
                                : TheoremEnvironments.TryGetValue(envName, out var kindOf) ? kindOf : TheoremEnvironmentType.Theorem,
                            EnvironmentName = document.Metadata.DeclaredTheorems.ContainsKey(envName) ? envName : null,
                            Title = optTitle,
                            Label = label,
                            Text = body,
                            Formatting = ParseLatexFormatting(body),
                            DetectionReason = TheoremDetectionReason.StyleName,
                        });
                    }
                    break;

                case "abstract":
                    {
                        var abstractBody = firstMatch.match.Groups[1].Value.Trim();
                        document.Elements.Add(new ImportAbstract
                        {
                            Order = elementOrder++,
                            Text = NormaliseInlineCommands(abstractBody, paragraph: true),
                            Formatting = ParseLatexFormatting(abstractBody),
                        });
                    }
                    break;

                case "algorithm":
                    {
                        var algoBody = firstMatch.match.Groups[1].Value;
                        // The caption read with balanced braces: \caption{\textup{\textsc{PathTSP}}$(V,c,s,t)$} was cut at the
                        // first }, and the compile stopped (launch-bot #164, 18 Nov 2026).
                        var capBalanced = MatchBalanced(algoBody, "caption");
                        var lblMatch = Regex.Match(algoBody, @"\\label\{([^}]+)\}");
                        // Without algorithmic (algorithm2e's body) the code is the body: without its caption and label,
                        // which printed again as a step.
                        var bodyWithoutMeta = capBalanced is { } cb ? algoBody.Remove(cb.Start, cb.End - cb.Start) : algoBody;
                        bodyWithoutMeta = Regex.Replace(bodyWithoutMeta, @"\\label\{[^}]+\}", "");
                        var algorithmicMatch = Regex.Match(
                            algoBody,
                            @"\\begin\{algorithmic\}(\[[^\]]*\])?([\s\S]*?)\\end\{algorithmic\}",
                            RegexOptions.Singleline);
                        var code = algorithmicMatch.Success
                            ? algorithmicMatch.Groups[2].Value.Trim()
                            : bodyWithoutMeta.Trim();
                        var lineNumbers = algorithmicMatch.Success
                            && algorithmicMatch.Groups[1].Value.Contains("1", StringComparison.Ordinal);
                        // An algorithm2e body read as algorithm2e, into lines Lilia's algorithmic prints: read as algorithmic,
                        // \KwTo, \tcp, \nl and \; stayed and stopped the PDF (18 Nov 2026, launch-bot #138).
                        var a2e = !algorithmicMatch.Success && Algorithm2e.Is(code) ? Algorithm2e.Lines(code) : null;
                        if (a2e is not null) lineNumbers = Algorithm2e.NumbersLines(code);
                        document.Elements.Add(new ImportAlgorithm
                        {
                            Order = elementOrder++,
                            Caption = capBalanced.HasValue ? capBalanced.Value.Inner.Trim() : null,
                            Label = lblMatch.Success ? lblMatch.Groups[1].Value.Trim() : null,
                            Code = code,
                            Lines = a2e ?? ParseAlgorithmicLines(code),
                            LineNumbers = lineNumbers,
                        });
                    }
                    break;

                case "bibliography":
                    {
                        var bibBody = firstMatch.match.Groups[1].Value;
                        // Each entry: \bibitem{key} text...   (until next \bibitem or end)
                        var entries = Regex.Matches(bibBody, @"\\bibitem(?:\[[^\]]*\])?\{([^}]+)\}([\s\S]*?)(?=\\bibitem|\z)");
                        foreach (Match e in entries)
                        {
                            var key = e.Groups[1].Value.Trim();
                            var text = e.Groups[2].Value.Trim();
                            document.Elements.Add(new ImportBibliographyEntry
                            {
                                Order = elementOrder++,
                                ReferenceLabel = key,
                                Text = text,
                                Formatting = ParseLatexFormatting(text),
                                DetectionReason = BibliographyDetectionReason.SectionContext,
                            });
                        }
                    }
                    break;

                case "blockquote":
                    {
                        var quoteEnv = firstMatch.match.Groups[1].Value;
                        var quoteBody = firstMatch.match.Groups[2].Value.Trim();
                        // A quote holding structure (the tester's retest, 4 Dec 2026: quote > remark > minipage > enumerate >
                        // align) can't be a quote block, which holds text: its environments' names were left in the text
                        // ("remark minipage{0.85\linewidth} enumerate \item …"). Kept whole as raw LaTeX, which the editor draws
                        // and the PDF prints as written.
                        if (quoteEnv != "verse" && Regex.IsMatch(quoteBody, @"\\begin\s*\{|\\item\b|\\\[|\$\$"))
                        {
                            document.Elements.Add(new ImportLatexPassthrough
                            {
                                Order = elementOrder++,
                                LatexCode = firstMatch.match.Value.Trim(),
                                Description = $"Raw LaTeX environment: {quoteEnv} (holds environments)",
                            });
                            break;
                        }
                        // A verse keeps its lines: one per \\, which the block's
                        // verse variant stores as newlines and the exporter turns
                        // back into \\. Quote/quotation text is ordinary
                        // paragraph text, normalised the same way.
                        var quoteText = quoteEnv == "verse"
                            ? string.Join("\n", Regex.Split(quoteBody, @"\\\\(?:\[[^\]]*\])?")
                                .Select(l => NormaliseInlineCommands(l.Trim()))
                                .Where(l => l.Length > 0))
                            : NormaliseInlineCommands(quoteBody, paragraph: true);
                        document.Elements.Add(new ImportBlockquote
                        {
                            Order = elementOrder++,
                            Text = quoteText,
                            Variant = quoteEnv == "verse" ? "verse" : null,
                            Formatting = ParseLatexFormatting(quoteBody),
                            DetectionReason = BlockquoteDetectionReason.StyleName,
                        });
                    }
                    break;

                case "unknown_env":
                    {
                        // Preserve the entire \begin{X}...\end{X} as a raw LaTeX passthrough
                        // so users don't lose data on import. Editors render this through
                        // the embed block (which is just a verbatim LaTeX escape hatch).
                        var envName = firstMatch.match.Groups[1].Value;
                        var rawLatex = firstMatch.match.Value;
                        document.Elements.Add(new ImportLatexPassthrough
                        {
                            Order = elementOrder++,
                            LatexCode = rawLatex,
                            Description = $"Raw LaTeX environment: {envName}",
                        });
                        document.Warnings.Add(new ImportWarning
                        {
                            Type = ImportWarningType.UnsupportedElement,
                            Message = $"Preserved unsupported LaTeX environment '{envName}' as a raw passthrough block — content will round-trip on export but won't render in the editor preview.",
                        });
                        // FT-TELEMETRY-001: surface the silent fall-through so
                        // we can backfill handlers for the most-hit envs.
                        _telemetry.Record(new ImportTelemetryRecord
                        {
                            EventKind = "unknown_env",
                            Severity = "warn",
                            SourceFormat = "latex",
                            TokenOrEnv = envName,
                            BlockKindEmitted = "embed",
                            SampleText = rawLatex.Length > 200 ? rawLatex.Substring(0, 200) : rawLatex,
                        });
                    }
                    break;
            }

            // Continue with remaining content
            remaining = readNext + remaining[(firstMatch.match.Index + firstMatch.match.Length + consumedAfterMatch)..];
        }
    }

    private void AddParagraphs(string content, ImportDocument document, ref int elementOrder)
    {
        // Split by double newlines to get paragraphs
        var paragraphs = Regex.Split(content, @"\n\s*\n")
            .Select(p => p.Trim())
            .Where(p => !string.IsNullOrWhiteSpace(p));

        foreach (var source in paragraphs)
        {
            var para = source;
            // Skip a paragraph that is nothing but layout / anchor commands. This
            // used to skip any paragraph that merely *started* with one — a
            // paragraph opening with \label, \ref or \cite was dropped whole.
            if (Regex.IsMatch(para, @"^(?:\s*\\(?:label|ref|cite|newpage|clearpage|vspace\*?|hspace\*?|centering)\b(?:\{[^{}]*\})?)+\s*$"))
                continue;

            // Skip empty or comment-only content
            if (string.IsNullOrWhiteSpace(para) || para.StartsWith("%"))
                continue;

            // A file the upload doesn't have (\include{Biography} in a one-file upload; a project's files are inlined before
            // the parse, LatexProjectExtractor): a warning, not a paragraph of its name (2 Dec 2026).
            if (Regex.Match(para, @"^\\(input|include)\s*\{([^{}]+)\}$") is { Success: true } missing)
            {
                document.Warnings.Add(new ImportWarning
                {
                    Type = ImportWarningType.UnsupportedElement,
                    Message = $"The included file '{missing.Groups[2].Value.Trim()}' (\\{missing.Groups[1].Value}) is not in the upload: its content is missing. Upload the project as a .zip to bring it in.",
                    Details = MissingIncludedFile,
                });
                continue;
            }

            // A brace this paragraph doesn't close (or open) belongs to a group around several paragraphs, TeX grouping:
            // "{\addtocontents{toc}{} … }" around a thesis's approval page made paragraphs "{" and "}" (2 Dec 2026).
            para = WithoutUnmatchedBraces(para);
            if (string.IsNullOrWhiteSpace(para)) continue;

            // Detect inline formatting spans (offsets computed against raw LaTeX).
            var formatting = ParseLatexFormatting(para);
            // Then normalise the text itself — strip known formatting wrappers
            // AND unknown custom macros (\inlinecode{X} → X, \customMacro{X} → X).
            // Without this, user-defined \newcommand wrappers leak into the
            // block text as literal "\inlinecode{foo}" strings.
            var normalised = NormaliseInlineCommands(para, paragraph: true);
            // A line break inside a LaTeX paragraph is a space. Kept, it reached the block text,
            // and the export (where a newline is a new paragraph) split the paragraph in two
            // (LaTeX coverage text.comments and refs.section-ref, 15 Oct).
            normalised = Regex.Replace(Regex.Replace(normalised, @"[ \t]*\r?\n[ \t]*", " "), @"[ \t]{2,}", " ");
            // Nothing left once the layout commands are out (a \noindent before a minipage figure): no block. It was an
            // empty paragraph (launch-bot #140, 17 Nov 2026).
            if (string.IsNullOrWhiteSpace(normalised)) continue;

            // Nothing but commands left as written (\lipsum[2], a macro of the class that isn't uploaded): raw LaTeX, which
            // the PDF runs, not a paragraph showing its source (2 Dec 2026).
            if (OnlyControlWords.IsMatch(normalised))
            {
                var code = Regex.Replace(para, @"(?:\s*\\\\(?:\[[^\]]*\])?)+\s*$", "").Trim();
                document.Elements.Add(new ImportLatexPassthrough
                {
                    Order = elementOrder++,
                    LatexCode = code,
                    Description = "Command (raw LaTeX)",
                });
                // One note per command, not one per use (a template's sixty \lipsum[n]).
                var command = Regex.Match(code, @"^\\[A-Za-z@]+").Value;
                var note = $"Kept {command} as raw LaTeX where it stands alone in a paragraph: a command, not text.";
                if (!document.Warnings.Any(w => w.Message == note))
                    document.Warnings.Add(new ImportWarning { Type = ImportWarningType.UnknownStyle, Message = note });
                continue;
            }

            document.Elements.Add(new ImportParagraph
            {
                Order = elementOrder++,
                Text = normalised,
                Style = ParagraphStyle.Normal,
                // Span offsets were computed against the pre-normalised text; the
                // editor re-derives them from the normalised markdown-ish text so
                // we don't ship stale offsets. Leave the list in case downstream
                // detectors still use the span *types* for style hints.
                Formatting = formatting
            });
        }
    }

    /// <summary>The Details of a missing \input / \include warning (DiagnosticMapper: missing_asset).</summary>
    public const string MissingIncludedFile = "missing included file";

    /// <summary>
    /// Every <c>\iffalse … \fi</c> of the body dropped, the conditionals inside it counted (a <c>\ifthenelse</c> is not one),
    /// with a note saying how many.
    /// </summary>
    private static string DeadCode(string body, ImportDocument document)
    {
        if (!body.Contains(@"\iffalse", StringComparison.Ordinal)) return body;
        var sb = new System.Text.StringBuilder(body.Length);
        var at = 0;
        var dropped = 0;
        foreach (Match start in Regex.Matches(body, @"\\iffalse(?![A-Za-z@])"))
        {
            if (start.Index < at) continue;
            var depth = 0;
            var end = -1;
            foreach (Match t in Regex.Matches(body[start.Index..], @"\\(?:if(?!thenelse)[A-Za-z@]*|fi)(?![A-Za-z@])"))
            {
                depth += t.Value == @"\fi" ? -1 : 1;
                if (depth == 0) { end = start.Index + t.Index + t.Length; break; }
            }
            if (end < 0) break;
            sb.Append(body, at, start.Index - at);
            at = end;
            dropped++;
        }
        if (dropped == 0) return body;
        sb.Append(body, at, body.Length - at);
        document.Warnings.Add(new ImportWarning(ImportWarningType.FormattingLost,
            $"Left out {dropped} \\iffalse … \\fi part{(dropped == 1 ? "" : "s")}: LaTeX never prints them."));
        return sb.ToString();
    }

    /// <summary>
    /// A heading's <c>\label</c> after its title, past the marks a book's heading sets first: <c>\markboth{…}{…}</c>,
    /// <c>\markright</c>, <c>\index</c>, <c>\phantomsection</c>, <c>\addcontentsline{…}{…}{…}</c>, <c>\thispagestyle</c>.
    /// </summary>
    private static readonly Regex HeadingLabelAfter = new(
        @"^(?:\s*\\(?:markboth\{[^{}]*\}\{[^{}]*\}|markright\{[^{}]*\}|index\{[^{}]*\}|phantomsection\b|addcontentsline\{[^{}]*\}\{[^{}]*\}\{(?:[^{}]|\{[^{}]*\})*\}|thispagestyle\{[^{}]*\}))*\s*\\label\{(?<key>[^}]+)\}",
        RegexOptions.Compiled);

    private static readonly Regex OnlyControlWords = new(@"^(?:\\[A-Za-z@]+\*?(?:\[[^\]]*\])*\s*)+$", RegexOptions.Compiled);

    /// <summary><paramref name="text"/> without the braces it doesn't match (escaped ones are text).</summary>
    internal static string WithoutUnmatchedBraces(string text)
    {
        if (text.IndexOf('{') < 0 && text.IndexOf('}') < 0) return text;
        var drop = new HashSet<int>();
        var open = new Stack<int>();
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] == '\\') { i++; continue; }
            if (text[i] == '{') open.Push(i);
            else if (text[i] == '}' && !open.TryPop(out _)) drop.Add(i);
        }
        // Not a command's own brace (\textbf{unclosed in a malformed source): dropped, the command would take the next word.
        foreach (var i in open)
            if (i == 0 || !(char.IsAsciiLetter(text[i - 1]) || text[i - 1] is ']' or '}' or '@' or '*')) drop.Add(i);
        if (drop.Count == 0) return text;
        var sb = new System.Text.StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++) if (!drop.Contains(i)) sb.Append(text[i]);
        return sb.ToString().Trim();
    }

    private static List<FormattingSpan> ParseLatexFormatting(string text)
    {
        var spans = new List<FormattingSpan>();

        // \textbf{...}
        foreach (Match match in Regex.Matches(text, @"\\textbf\{([^}]+)\}"))
        {
            spans.Add(new FormattingSpan
            {
                Start = match.Index,
                Length = match.Length,
                Type = FormattingType.Bold
            });
        }

        // \textit{...} or \emph{...}
        foreach (Match match in Regex.Matches(text, @"\\(textit|emph)\{([^}]+)\}"))
        {
            spans.Add(new FormattingSpan
            {
                Start = match.Index,
                Length = match.Length,
                Type = FormattingType.Italic
            });
        }

        // \underline{...}
        foreach (Match match in Regex.Matches(text, @"\\underline\{([^}]+)\}"))
        {
            spans.Add(new FormattingSpan
            {
                Start = match.Index,
                Length = match.Length,
                Type = FormattingType.Underline
            });
        }

        // \texttt{...}
        foreach (Match match in Regex.Matches(text, @"\\texttt\{([^}]+)\}"))
        {
            spans.Add(new FormattingSpan
            {
                Start = match.Index,
                Length = match.Length,
                Type = FormattingType.FontFamily,
                Value = "monospace"
            });
        }

        return spans;
    }

    /// <summary>
    /// Pre-parse normalisation for Batch A + C coverage work. Rewrites
    /// well-known environment variants into their kernel equivalents so
    /// the main parser can handle them as standard environments. Each
    /// rewrite targets a catalog token whose coverage_level moves from
    /// partial/shimmed to full as a result.
    ///
    /// Current rewrites:
    ///   tabularx  → tabular  (column spec 'X' rewritten to 'l')
    ///   rSection  → section-like block (\begin{rSection}{Title}...
    ///                → \section*{Title} + body)
    ///   frame     → section-like block (beamer slide → heading + body)
    ///   frametitle → section* in-place
    ///   framesubtitle → bold paragraph
    ///   titlepage → \maketitle
    /// </summary>
    /// <summary>
    /// Unwrap moderncv / altacv / hipster-cv / twentysecondscv macros to
    /// markdown so they survive the import as readable content. Each
    /// `\cvX{a}{b}{c}{d}` becomes a paragraph like `**a** — *b* — c — d`
    /// that downstream parsing renders cleanly. Standalone separator
    /// commands (`\divider`, `\columnbreak`, `\switchcolumn`) are stripped
    /// — they're layout-only and have no content meaning in the editor.
    ///
    /// Why this is here instead of NormaliseInlineCommands: it runs once
    /// up-front on the whole content stream, not per-paragraph. The
    /// resulting markdown lands in regular block.text so every downstream
    /// surface (preview, export, round-trip) gets it for free.
    /// </summary>
    private static string NormaliseCvMacros(string content, bool cvLike = true)
    {
        // 4-arg CV macros: typically {date}{title}{org}{location-or-detail}.
        // Format as `**title** — *org* — date — detail` (title-first reads
        // better in a list-of-experiences style).
        content = ExpandCvMacro(content, "cvevent", 4,
            args => $"**{args[1].Trim()}** — *{args[2].Trim()}* — {args[0].Trim()} — {args[3].Trim()}");
        content = ExpandCvMacro(content, "cvdegree", 4,
            args => $"**{args[2].Trim()}** in **{args[1].Trim()}** — {args[0].Trim()} — {args[3].Trim()}");
        content = ExpandCvMacro(content, "cvitem", 4,
            args => $"**{args[1].Trim()}** — *{args[2].Trim()}* — {args[0].Trim()} — {args[3].Trim()}");

        // 3-arg variants.
        content = ExpandCvMacro(content, "cvitemwithcomment", 3,
            args => $"**{args[0].Trim()}** — {args[1].Trim()} — {args[2].Trim()}");
        content = ExpandCvMacro(content, "cvpubitem", 3,
            args => $"**{args[0].Trim()}** by *{args[1].Trim()}* — {args[2].Trim()}");
        content = ExpandCvMacro(content, "cvuniversity", 3,
            args => $"**{args[0].Trim()}** — {args[1].Trim()} — {args[2].Trim()}");

        // 2-arg variants.
        content = ExpandCvMacro(content, "cvitemshort", 2,
            args => $"**{args[0].Trim()}** — {args[1].Trim()}");
        content = ExpandCvMacro(content, "cvuniversity", 2,
            args => $"**{args[0].Trim()}** — {args[1].Trim()}");
        content = ExpandCvMacro(content, "cvlistitem", 2,
            args => $"- {args[0].Trim()}: {args[1].Trim()}");

        // Twentysecondscv: \twentyitem{date}{title}{location}{description}.
        content = ExpandCvMacro(content, "twentyitem", 4,
            args => $"**{args[1].Trim()}** — *{args[2].Trim()}* — {args[0].Trim()} — {args[3].Trim()}");

        // Standalone layout separators — strip with surrounding whitespace.
        content = Regex.Replace(content,
            cvLike
                ? @"\\(divider|switchcolumn|columnbreak|sepspace|smallskip|medskip|bigskip|hbadness)\s*(\d+)?\s*"
                : @"\\(divider|switchcolumn|columnbreak|sepspace|hbadness)\s*(\d+)?\s*",
            "\n", RegexOptions.IgnoreCase);

        return content;
    }

    /// <summary>
    /// Generic helper for the CV macro family: find every `\name{…}{…}…`
    /// (n brace args), pass the args to <paramref name="formatter"/>, and
    /// splice the result back in. Brace-balanced via ExtractBraceBody.
    /// </summary>
    private static string ExpandCvMacro(string content, string name, int argCount, Func<string[], string> formatter)
    {
        var pattern = @"\\" + Regex.Escape(name) + @"\b\s*\{";
        for (var guard = 0; guard < 256; guard++)
        {
            var m = Regex.Match(content, pattern);
            if (!m.Success) break;
            var pos = m.Index + m.Length - 1;
            var args = new string[argCount];
            var ok = true;
            int endExclusive = pos;
            for (int i = 0; i < argCount; i++)
            {
                if (pos >= content.Length || content[pos] != '{') { ok = false; break; }
                var body = ExtractBraceBody(content, pos);
                if (body == null) { ok = false; break; }
                args[i] = body.Value.Content;
                pos = body.Value.EndExclusive;
                endExclusive = pos;
            }
            if (!ok)
            {
                // Skip this occurrence — malformed input. Move forward
                // by 1 to avoid infinite loop on the same match.
                content = content.Substring(0, m.Index) + " " + content.Substring(m.Index + m.Length);
                continue;
            }
            var replacement = formatter(args);
            content = content.Substring(0, m.Index) + replacement + content.Substring(endExclusive);
        }
        return content;
    }

    private static string NormaliseCoverageEnvironments(string content)
    {
        // A longtable's notes (threeparttablex, as Lilia writes them): the TableNotes collected
        // before the longtable go into its body as \liliaTableNotes{…}, which ParseTabular reads,
        // and the ThreePartTable wrapper goes, so neither prints as a paragraph.
        content = Regex.Replace(
            content,
            @"\\begin\{ThreePartTable\}\s*\\begin\{TableNotes\}(?:\[[^\]]*\])?([\s\S]*?)\\end\{TableNotes\}\s*(\\begin\{longtable\}(?:\[[^\]]*\])?\{(?:[^{}]|\{(?:[^{}]|\{[^{}]*\})*\})*\})",
            m => m.Groups[2].Value + "\\liliaTableNotes{" + m.Groups[1].Value + "}");
        content = Regex.Replace(content, @"\\(?:begin|end)\{ThreePartTable\}", "");

        // tabularx — swap `\begin{tabularx}{<width>}{<colspec>}...\end{tabularx}`
        // to `\begin{tabular}{<cleaned-colspec>}...\end{tabular}`. `X`
        // columns are variable-width in tabularx; we degrade them to `l`
        // since the web view doesn't flex-size columns. Width specifier is
        // dropped (tabular doesn't take it).
        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\begin\{tabularx\}\s*\{[^}]*\}\s*\{([^}]*)\}",
            m => $"\\begin{{tabular}}{{{m.Groups[1].Value.Replace('X', 'l')}}}",
            System.Text.RegularExpressions.RegexOptions.Multiline);

        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\end\{tabularx\}",
            "\\end{tabular}");

        // rSection (resume class) — rewrite `\begin{rSection}{Title}body`
        // into `\section*{Title} body`. `\end{rSection}` becomes a marker
        // we can drop. Handles nested scopes because the section boundary
        // follows LaTeX's usual rules once rewritten.
        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\begin\{rSection\}\s*\{([^}]*)\}",
            m => $"\\section*{{{m.Groups[1].Value}}}",
            System.Text.RegularExpressions.RegexOptions.Multiline);

        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\end\{rSection\}",
            string.Empty);

        // Beamer frames — the Q2 plan's biggest single coverage win (41
        // hits in the last 7 days of prod imports). Three common forms
        // are handled here; the lossy-for-export trade-off is flagged in
        // the catalog notes.
        //
        //   \begin{frame}[options]{Title}body  →  \section*{Title} body
        //   \begin{frame}{Title}body           →  \section*{Title} body
        //   \begin{frame}\frametitle{T}body    →  (the \frametitle rewrite below handles this)
        //   \begin{frame}body (no title)       →  body (no heading — still navigable via surrounding structure)
        //
        // Optional [options] is discarded at this level — frame options
        // (label, allowframebreaks, fragile) aren't expressed in Lilia's
        // block model today. The exporter regenerates beamer frames from
        // document.latexDocumentClass metadata if needed.
        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\begin\{frame\}\s*(?:\[[^\]]*\])?\s*\{([^}]*)\}",
            m => FrameHeading(m.Groups[1].Value),
            System.Text.RegularExpressions.RegexOptions.Multiline);

        // Frames that don't supply a brace title (title comes later via
        // \frametitle, or no title at all). Just drop the \begin{frame}
        // marker; \frametitle below handles the title.
        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\begin\{frame\}\s*(?:\[[^\]]*\])?",
            string.Empty,
            System.Text.RegularExpressions.RegexOptions.Multiline);

        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\end\{frame\}",
            string.Empty);

        // \frametitle{title} anywhere inside a frame → \section*{title}
        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\frametitle\s*\{([^}]*)\}",
            m => FrameHeading(m.Groups[1].Value),
            System.Text.RegularExpressions.RegexOptions.Multiline);

        // \framesubtitle{subtitle} → bold paragraph (no kernel equivalent)
        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\framesubtitle\s*\{([^}]*)\}",
            m => $"\\textbf{{{m.Groups[1].Value}}}\\par",
            System.Text.RegularExpressions.RegexOptions.Multiline);

        // \titlepage → \maketitle (standard kernel). Preserves title +
        // author the user set in the preamble.
        content = System.Text.RegularExpressions.Regex.Replace(
            content,
            @"\\titlepage\b",
            "\\maketitle");

        return content;
    }

    /// <summary>
    /// Collapse \ifxetexorluatex ... \else ... \fi (and siblings: iftex's \ifPDFTeX, \iftutex, \ifXeTeX, \ifLuaTeX, and the
    /// lower-case \ifpdftex, \ifxetex, \ifluatex) to the branch the engine Lilia compiles with runs. In the preamble that is
    /// pdflatex's (shipping both branches loaded fontspec / unicode-math, which abort pdflatex). In the body, a document
    /// whose text holds Chinese, Japanese, Korean, Arabic, Hebrew, Cyrillic or another script pdflatex can't print is
    /// compiled with XeLaTeX (CJK) or LuaLaTeX (the others): the branch for that engine is kept, the other dropped. Both
    /// stayed raw TeX in the body before (4 Dec 2026, the tester's stress batch: CJK and Arabic in an \ifPDFTeX's \else).
    /// Handles nested siblings by running until stable.
    /// </summary>
    private static string StripXeLuaConditionals(string content)
    {
        var rx = new Regex(
            // Not one a comment names ("% iftex's \ifPDFTeX …"): read from there, it ran to the body's \else and \fi.
            @"(?<!(?<!\\)%[^\n]*)\\(ifxetexorluatex|ifxetex|ifluatex|ifpdftex|iftutex)(?![A-Za-z@])([\s\S]*?)(?:(?<!(?<!\\)%[^\n]*)\\else([\s\S]*?))?(?<!(?<!\\)%[^\n]*)\\fi(?![A-Za-z@])",
            RegexOptions.Singleline | RegexOptions.IgnoreCase);
        var bodyAt = content.IndexOf(@"\begin{document}", StringComparison.Ordinal);
        var body = bodyAt < 0 ? "" : content[bodyAt..];
        var cjk = CjkScript.IsMatch(body);
        var unicode = cjk || OtherScript.IsMatch(body);
        string prev;
        do
        {
            prev = content;
            content = rx.Replace(content, m =>
            {
                var kind = m.Groups[1].Value.ToLowerInvariant();
                var thenBranch = m.Groups[2].Value;
                var elseBranch = m.Groups[3].Success ? m.Groups[3].Value : "";
                // The preamble, or a document pdflatex compiles: pdflatex's branch.
                var xe = cjk && bodyAt >= 0 && m.Index > bodyAt;
                var lua = !cjk && unicode && bodyAt >= 0 && m.Index > bodyAt;
                var isTrue = kind switch
                {
                    "ifpdftex" => !xe && !lua,
                    "ifxetex" => xe,
                    "ifluatex" => lua,
                    _ => xe || lua, // \ifxetexorluatex, \iftutex
                };
                return isTrue ? thenBranch : elseBranch;
            });
        } while (prev != content);
        return content;
    }

    private const string LanguageNames =
        "english|american|british|arabic|hebrew|persian|farsi|urdu|french|german|ngerman|spanish|italian|portuguese|dutch|"
        + "russian|ukrainian|greek|polish|czech|turkish|swedish|danish|norwegian|finnish|catalan|latin|chinese|japanese|korean|hindi";

    private static readonly Regex LanguageEnvironment = new(
        @"\\(?:begin\{(?:otherlanguage\*?\}\s*(?:\[[^\]]*\])?\s*\{[A-Za-z]+\}|(?:" + LanguageNames + @")\}(?:\[[^\]]*\])?)|end\{(?:otherlanguage\*?|" + LanguageNames + @")\})",
        RegexOptions.Compiled);

    /// <summary>
    /// babel's and polyglossia's language switches unwrapped to their text: <c>\begin{english}…\end{english}</c>,
    /// <c>\begin{otherlanguage}{english}</c>, <c>\textenglish{…}</c>, <c>\foreignlanguage{arabic}{…}</c>; <c>\selectlanguage</c>
    /// goes.
    /// </summary>
    internal static string LanguageSwitches(string body, bool mark = false)
    {
        if (body.IndexOf("language", StringComparison.Ordinal) < 0 && !Regex.IsMatch(body, @"\\(?:begin\{|text)(?:" + LanguageNames + ")")) return body;
        // Marked (4 Dec 2026, the third reader pass): the text keeps where each switch began and ended, so the paragraph or the
        // phrase it holds is stored with its language (ApplyLanguageMarks) and the EPUB writes lang for it.
        string Open(string name) => mark && LanguageCode(name) is { } code ? $"{LangOpen}{code}{LangMid}" : "";
        string Close() => mark ? LangClose.ToString() : "";
        body = LanguageEnvironment.Replace(body, m =>
        {
            if (m.Value.StartsWith(@"\end", StringComparison.Ordinal)) return Close();
            var name = Regex.Match(m.Value, @"^\\begin\{otherlanguage\*?\}\s*(?:\[[^\]]*\])?\s*\{([A-Za-z]+)\}") is { Success: true } other
                ? other.Groups[1].Value : Regex.Match(m.Value, @"^\\begin\{([A-Za-z]+)\}").Groups[1].Value;
            // Every begin writes a close at its end: one with no known code opens an empty mark, closed and dropped as one.
            return mark ? (LanguageCode(name) is { } code ? $"{LangOpen}{code}{LangMid}" : $"{LangOpen}{LangMid}") : "";
        });
        body = Regex.Replace(body, @"\\selectlanguage\s*\{[A-Za-z]+\}\s*", "");
        // One level of braces inside the text, as everywhere a command's argument is read here.
        body = Regex.Replace(body, @"\\foreignlanguage\s*(?:\[[^\]]*\])?\s*\{([A-Za-z]+)\}\s*\{((?:[^{}]|\{[^{}]*\})*)\}",
            m => Open(m.Groups[1].Value) is { Length: > 0 } o ? o + m.Groups[2].Value + Close() : m.Groups[2].Value);
        body = Regex.Replace(body, @"\\text(" + LanguageNames + @")(?![A-Za-z@])\s*(?:\[[^\]]*\])?\s*\{((?:[^{}]|\{[^{}]*\})*)\}",
            m => Open(m.Groups[1].Value) is { Length: > 0 } o ? o + m.Groups[2].Value + Close() : m.Groups[2].Value);
        return body;
    }

    // The language marks in the text between LanguageSwitches and ApplyLanguageMarks (private-use characters, never in a source).
    internal const char LangOpen = '\uE0E0', LangMid = '\uE0E1', LangClose = '\uE0E2';

    /// <summary>The BCP 47 code of a babel or polyglossia language name; null when not known.</summary>
    internal static string? LanguageCode(string name) => name.ToLowerInvariant() switch
    {
        "english" => "en", "american" => "en-US", "british" => "en-GB", "arabic" => "ar", "hebrew" => "he", "persian" or "farsi" => "fa",
        "urdu" => "ur", "french" => "fr", "german" or "ngerman" => "de", "spanish" => "es", "italian" => "it", "portuguese" => "pt",
        "dutch" => "nl", "russian" => "ru", "ukrainian" => "uk", "greek" => "el", "polish" => "pl", "czech" => "cs", "turkish" => "tr",
        "swedish" => "sv", "danish" => "da", "norwegian" => "nb", "finnish" => "fi", "catalan" => "ca", "latin" => "la",
        "chinese" => "zh", "japanese" => "ja", "korean" => "ko", "hindi" => "hi", _ => null,
    };

    /// <summary>
    /// The language marks LanguageSwitches left, read into the elements (4 Dec 2026, the third reader pass): a paragraph or a
    /// heading wholly inside one switch (<c>\begin{english}…\end{english}</c>) takes its <see cref="ImportElement.Language"/>; a
    /// phrase inside one (<c>\textenglish{…}</c>) gives the element its <see cref="ImportElement.SpanLanguage"/> (the first, when
    /// the phrases differ). A switch over several paragraphs gives each its language. Every mark then goes, in every element.
    /// </summary>
    internal static void ApplyLanguageMarks(ImportDocument document)
    {
        var open = new Stack<string>();
        foreach (var element in document.Elements)
        {
            var text = element switch
            {
                ImportParagraph p => p.Text, ImportHeading h => h.Text, ImportListItem li => li.Text, ImportBlockquote bq => bq.Text,
                _ => null,
            };
            if (text is not null && text.IndexOfAny(new[] { LangOpen, LangClose }) >= 0 || text is not null && open.Count > 0)
            {
                var (whole, phrase) = LanguagesOf(text!, open);
                element.Language = whole;
                element.SpanLanguage = phrase;
            }
            else if (text is null) TrackMarks(element, open);
            StripLanguageMarks(element);
        }
    }

    /// <summary>The language the whole text is in, and the first phrase's, reading the marks from the switches open before it.</summary>
    private static (string? Whole, string? Phrase) LanguagesOf(string text, Stack<string> open)
    {
        var inherited = open.Count > 0 && open.Peek().Length > 0 ? open.Peek() : null;
        string? whole = null, phrase = null;
        var wholeSoFar = true;
        var sawText = false;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == LangOpen)
            {
                var mid = text.IndexOf(LangMid, i + 1);
                var code = mid < 0 ? "" : text[(i + 1)..mid];
                open.Push(code);
                if (mid > 0) i = mid;
                continue;
            }
            if (c == LangClose)
            {
                if (open.Count > 0) open.Pop();
                continue;
            }
            if (char.IsWhiteSpace(c)) continue;
            var current = open.Count > 0 && open.Peek().Length > 0 ? open.Peek() : null;
            if (!sawText) { whole = current; sawText = true; }
            else if (current != whole) wholeSoFar = false;
            if (current is not null && current != inherited && phrase is null) phrase = current;
        }
        if (!sawText || !wholeSoFar) whole = null;
        return (whole, whole is not null ? null : phrase);
    }

    private static void TrackMarks(object element, Stack<string> open)
    {
        foreach (var prop in element.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            if (prop.PropertyType == typeof(string) && prop.CanRead && prop.GetIndexParameters().Length == 0 && prop.GetValue(element) is string v
                && v.IndexOfAny(new[] { LangOpen, LangClose }) >= 0)
                LanguagesOf(v, open);
    }

    private static readonly Regex LanguageMark = new("\uE0E0[^\uE0E1]*\uE0E1|\uE0E2", RegexOptions.Compiled);

    private static void StripLanguageMarks(ImportElement element)
    {
        static void Strip(object target)
        {
            foreach (var prop in target.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (prop.PropertyType != typeof(string) || !prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0) continue;
                if (prop.GetValue(target) is string v && v.IndexOfAny(new[] { LangOpen, LangMid, LangClose }) >= 0)
                    prop.SetValue(target, LanguageMark.Replace(v, ""));
            }
        }
        Strip(element);
        if (element is ImportTable table)
            foreach (var row in table.Rows)
                foreach (var cell in row)
                    Strip(cell);
        if (element is ImportAlgorithm algorithm)
            foreach (var line in algorithm.Lines)
                Strip(line);
        if (element is ImportListItem item && item.Children is { } children)
            foreach (var child in children) Strip(child);
    }

    /// <summary>Whether a theorem's body holds structure its text can't: a tabular, a minipage holding an environment, or a list holding a display.</summary>
    private static bool NestedStructure(string body) =>
        Regex.IsMatch(body, @"\\begin\{(?:tabular\*?|tabularx|longtable)\}")
        // A minipage of text stays in the theorem's text; one holding an environment (a list, an alignment) can't.
        || Regex.Matches(body, @"\\begin\{minipage\}([\s\S]*?)\\end\{minipage\}").Any(m => m.Groups[1].Value.Contains(@"\begin{", StringComparison.Ordinal))
        || Regex.Matches(body, @"\\begin\{(itemize|enumerate|description)\}([\s\S]*?)\\end\{\1\}")
            .Any(m => Regex.IsMatch(m.Groups[2].Value, @"\\begin\{(?:align|equation|gather|multline|flalign|alignat)\*?\}|\\\[|\$\$"));

    // Scripts Lilia compiles with XeLaTeX (Chinese, Japanese, Korean) or LuaLaTeX (Arabic, Hebrew, Cyrillic, Greek, Indic,
    // Thai…; Latin with marks pdflatex can't print is decided later by the export) rather than pdflatex.
    private static readonly Regex CjkScript = new(@"[\u1100-\u11FF\u3040-\u30FF\u3400-\u4DBF\u4E00-\u9FFF\uAC00-\uD7AF]", RegexOptions.Compiled);
    private static readonly Regex OtherScript = new(@"[\u0400-\u052F\u0590-\u08FF\u0900-\u0DFF\u0E00-\u0E7F\uFB1D-\uFDFF\uFE70-\uFEFF]", RegexOptions.Compiled);

    /// <summary>
    /// Pull CV-style personal-info macros out of the preamble and put them on
    /// the ImportDocument.Metadata so a later personalInfo block (or export
    /// re-emission of \name/\email/\phone) can draw on them.
    /// </summary>
    private static void ExtractCvPreambleMetadata(string content, ImportDocument document)
    {
        var nameMatch = Regex.Match(content, @"\\name\{([^}]+)\}\{([^}]+)\}");
        if (nameMatch.Success)
        {
            document.Metadata.PersonName = $"{nameMatch.Groups[1].Value.Trim()} {nameMatch.Groups[2].Value.Trim()}";
        }
        var emailMatch = Regex.Match(content, @"\\email\{([^}]+)\}");
        if (emailMatch.Success) document.Metadata.Email = emailMatch.Groups[1].Value.Trim();

        foreach (Match pm in Regex.Matches(content, @"\\phone(?:\[([^\]]+)\])?\{([^}]+)\}"))
        {
            var kind = pm.Groups[1].Success ? pm.Groups[1].Value.Trim() : "mobile";
            document.Metadata.Phones.Add((kind, pm.Groups[2].Value.Trim()));
        }

        var homeMatch = Regex.Match(content, @"\\homepage\{([^}]+)\}");
        if (homeMatch.Success) document.Metadata.Homepage = homeMatch.Groups[1].Value.Trim();

        var photoMatch = Regex.Match(content, @"\\photo(?:\[[^\]]*\])?(?:\[[^\]]*\])?\{([^}]+)\}");
        if (photoMatch.Success) document.Metadata.PhotoFilename = photoMatch.Groups[1].Value.Trim();

        foreach (Match sm in Regex.Matches(content, @"\\social(?:\[([^\]]+)\])?\{([^}]+)\}"))
        {
            var network = sm.Groups[1].Success ? sm.Groups[1].Value.Trim() : "web";
            document.Metadata.Socials.Add((network, sm.Groups[2].Value.Trim()));
        }

        var addressMatch = Regex.Match(content, @"\\address\{([^}]*)\}(?:\{([^}]*)\})?(?:\{([^}]*)\})?");
        if (addressMatch.Success)
        {
            var parts = new[] { addressMatch.Groups[1].Value, addressMatch.Groups[2].Value, addressMatch.Groups[3].Value }
                .Select(p => p.Trim()).Where(p => p.Length > 0).ToArray();
            if (parts.Length > 0) document.Metadata.Location = string.Join(", ", parts);
        }

        var extraMatch = Regex.Match(content, @"\\extrainfo\{([^}]+)\}");
        if (extraMatch.Success) document.Metadata.ExtraInfo = extraMatch.Groups[1].Value.Trim();
    }

    /// <summary>
    /// Parse a flat list of `algorithmic` lines. Each \STATE, \REQUIRE, \IF,
    /// \FOR, etc. becomes one typed line entry. End markers (\ENDIF, \ENDFOR)
    /// are preserved as their own kind so the exporter can re-emit them and
    /// the UI can render a matching end marker. Condition / decl text for
    /// control-flow openers (\IF{...}, \FOR{...}) is captured in the `Text`
    /// field.
    /// </summary>
    private static List<ImportAlgorithmLine> ParseAlgorithmicLines(string body)
    {
        var lines = new List<ImportAlgorithmLine>();
        // Tokenise: each algorithmic command opens a line that ends at the
        // next command or end-of-body.
        // Pattern captures the command word and whatever follows until the next
        // \COMMAND or end.
        var cmdRegex = new Regex(
            @"\\(REQUIRE|ENSURE|STATE|RETURN|PRINT|COMMENT|IF|ELSIF|ELSEIF|ELSE|ENDIF|FOR|FORALL|ENDFOR|WHILE|ENDWHILE|REPEAT|UNTIL|LOOP|ENDLOOP)\b",
            RegexOptions.IgnoreCase);
        var matches = cmdRegex.Matches(body);
        for (int i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var cmd = m.Groups[1].Value.ToLowerInvariant();
            // Map aliases to canonical kinds.
            var kind = cmd switch
            {
                "state" => "statement",
                "elseif" => "elsif",
                "forall" => "for",
                _ => cmd,
            };
            var startOfArg = m.Index + m.Length;
            var endOfArg = i + 1 < matches.Count ? matches[i + 1].Index : body.Length;
            var rawArg = body.Substring(startOfArg, endOfArg - startOfArg).Trim();
            // Some openers take their argument inside {braces}: \IF{...}, \FOR{...},
            // \WHILE{...}, \UNTIL{...}, \ELSIF{...}, \COMMENT{...}. Strip one
            // pair of outer braces if present so the condition reads cleanly.
            if (rawArg.StartsWith('{') && rawArg.EndsWith('}'))
            {
                rawArg = rawArg.Substring(1, rawArg.Length - 2).Trim();
            }
            // \State x \Comment{why} is one line with its comment, as algorithmicx prints it; it
            // became a second, numbered line (MCP-121 retest, 14 Nov). A \Comment alone on its
            // source line stays a line of its own.
            var sameLine = lines.Count > 0
                && !body.AsSpan(matches[i - 1].Index, m.Index - matches[i - 1].Index).Contains('\n');
            // \State \Return x is one line, "return x": the empty \State gives way.
            if (sameLine && lines[^1] is { Kind: "statement", Text: "", Comment: "" })
            {
                lines.RemoveAt(lines.Count - 1);
                sameLine = false;
            }
            if (kind == "comment" && sameLine && lines[^1].Comment.Length == 0)
            {
                lines[^1].Comment = rawArg;
                continue;
            }
            lines.Add(new ImportAlgorithmLine
            {
                Kind = kind,
                Text = rawArg,
            });
        }
        // If no commands matched, fall back to a single statement so the
        // block still holds the user's text.
        if (lines.Count == 0 && !string.IsNullOrWhiteSpace(body))
        {
            lines.Add(new ImportAlgorithmLine { Kind = "statement", Text = body.Trim() });
        }
        return lines;
    }

    /// <summary>
    /// Strip pure-presentation LaTeX markup from a tabular cell so the
    /// preview / export pipeline doesn't surface raw `\itshape`,
    /// `\hspace`, `\textbf`, `\multicolumn` etc. as user-visible text.
    /// Order matters: standalone commands first (so they don't end up
    /// inside an unwrapped `\textbf{…}` body), then unwrap content
    /// commands, then the multi-arg specials.
    /// </summary>
    private static string CleanCellText(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return raw;
        // The paper's own macros stay as written, arguments and all, as in a paragraph (SetAsideVerbatimCommands): the
        // cleaning below rewrote their arguments (\textbf to **…**), and the export then printed the whole use as text
        // (TeX SE 770375, 5 Dec 2026: "\colvalue[query=qux]{two}" in a cell). The export lets them through (LatexText.EscapeCell).
        var own = OwnMacros.Value;
        var kept = new List<string>();
        if (own is { Count: > 0 })
            raw = StashCommandsWithArguments(raw, own.Contains, written => { kept.Add(written); return $"\uE0E5{kept.Count - 1}\uE0E6"; });
        var cleaned = CleanCellTextCore(raw);
        return kept.Count == 0 ? cleaned : Regex.Replace(cleaned, "\uE0E5(\\d+)\uE0E6", m => kept[int.Parse(m.Groups[1].Value)]);
    }

    private static string CleanCellTextCore(string raw)
    {
        var s = CrossReference.Replace(raw, "$1");

        // 0. Lilia's own table markup, so a table it wrote reads back as its cells: the header
        //    hooks a document theme restyles (\liliaHeadRow, \liliaTableHead{…}), the braces an
        //    siunitx S column needs around its text cells, and a percent braced after a number.
        s = Regex.Replace(s, @"\\liliaHeadRow\b\s*", "").Trim();
        if (s.StartsWith('{') && ExtractBraceBody(s, 0) is { } whole && whole.EndExclusive == s.Length)
            s = whole.Content.Trim();
        var liliaHead = s.Contains(@"\liliaTableHead", StringComparison.Ordinal);
        s = UnwrapBraceArgCommand(s, "liliaTableHead");
        // Lilia's header style is \liliaTableHead{\textbf{…}}: its bold is the header's, not the author's (#218 keeps the
        // author's bold as **…** below).
        if (liliaHead && Regex.Match(s.Trim(), @"^\\textbf\s*\{") is { Success: true } && ExtractBraceBody(s.Trim(), s.Trim().IndexOf('{')) is { } headBold
            && headBold.EndExclusive == s.Trim().Length)
            s = headBold.Content.Trim();
        s = s.Replace(@"{\%}", @"\%");

        // 1. Standalone font shape/series/family commands — apply to
        //    following text in LaTeX, no semantic value in plain cell text.
        s = Regex.Replace(s, @"\\(itshape|bfseries|rmfamily|sffamily|ttfamily|upshape|slshape|scshape|mdseries|normalfont)\b\s*", "");

        // 2. Standalone font-size commands.
        s = Regex.Replace(s, @"\\(LARGE|Large|large|normalsize|small|footnotesize|scriptsize|tiny|huge|Huge)\b\s*", "");
        // Vertical spacing in a cell (NormaliseCvMacros keeps it outside CVs, 11 Dec 2026): none in a cell's text.
        s = Regex.Replace(s, @"\\(?:smallskip|medskip|bigskip)(?![A-Za-z@])\s*", "");

        // 3. Spacing commands with brace arg: \hspace{X} / \vspace{X}.
        foreach (var name in new[] { "hspace*", "hspace", "vspace*", "vspace", "hphantom", "vphantom", "phantom" })
        {
            s = StripBraceArgCommand(s, name);
        }

        // 4. Spacing tokens without arg.
        s = Regex.Replace(s, @"\\(quad|qquad)\b", " ");
        s = Regex.Replace(s, @"\\[,;:!]", " ");

        // 4b. A cell's own lines (makecell's \makecell[l]{Type\\of site} and \thead, \shortstack): their text, one line. The
        //     cell has no line breaks (2 Dec 2026: the \\ inside was a new row).
        s = Regex.Replace(s, @"\\(?:makecell|thead|makehead|shortstack)\s*(?:\[[^\]]*\])*\s*(?=\{)", @"\liliacellbox");
        while (s.IndexOf(@"\liliacellbox{", StringComparison.Ordinal) is var box and >= 0 && ExtractBraceBody(s, box + 13) is { } boxBody)
            s = s[..box] + Regex.Replace(boxBody.Content, @"\s*\\\\\s*(?:\[[^\]]*\])?\s*", " ") + s[boxBody.EndExclusive..];
        s = s.Replace(@"\liliacellbox", "");

        // 5. Multicolumn / multirow — keep just the content arg, drop the
        //    span / spec metadata.
        s = UnwrapNAryCommand(s, "multicolumn", argCount: 3, keepArg: 3);
        s = UnwrapNAryCommand(s, "multirow*", argCount: 3, keepArg: 3);
        s = UnwrapNAryCommand(s, "multirow", argCount: 3, keepArg: 3);

        // 6. Bold, italics and underline as Lilia's marks (**…**, *…*, __…__): unwrapped, a table's best results lost their
        //    bold (launch-bot #218, 18 Nov 2026). The other content-bearing wrappers unwrap to their inner body.
        foreach (var (name, mark) in new[] { ("textbf", "**"), ("textit", "*"), ("emph", "*"), ("underline", "__") })
            s = MarkBraceArgCommand(s, name, mark);
        foreach (var name in new[] { "texttt", "textsf", "textrm", "textsc", "textmd", "textnormal" })
        {
            s = UnwrapBraceArgCommand(s, name);
        }

        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    /// <summary>Find a brace-balanced group starting at the given index
    /// (which must point to '{'). Returns the inner content (without the
    /// braces) and the position just past the closing brace.</summary>
    private static (string Content, int EndExclusive)? ExtractBraceBody(string text, int openBraceIndex)
    {
        if (openBraceIndex < 0 || openBraceIndex >= text.Length || text[openBraceIndex] != '{') return null;
        int depth = 0;
        for (int i = openBraceIndex; i < text.Length; i++)
        {
            if (text[i] == '{') depth++;
            else if (text[i] == '}')
            {
                depth--;
                if (depth == 0) return (text.Substring(openBraceIndex + 1, i - openBraceIndex - 1), i + 1);
            }
        }
        return null;
    }

    private static readonly Regex VerbatimRegion = new(
        @"\\begin\{(verbatim\*?|Verbatim\*?|lstlisting|minted|comment|alltt)\}[\s\S]*?\\end\{\1\}", RegexOptions.Compiled);
    private static readonly Regex VerbCommand = new(@"\\verb\*?([^a-zA-Z\s*])(.*?)\1", RegexOptions.Compiled);

    private const char VerbOpen = '\uE0F2';
    private const char VerbClose = '\uE0F3';
    private static readonly Regex VerbToken = new("\uE0F2(\\d+)\uE0F3", RegexOptions.Compiled);
    private const char BodyOpen = '\uE0F4';
    private const char BodyClose = '\uE0F5';
    private static readonly Regex BodyToken = new("\uE0F4(\\d+)\uE0F5", RegexOptions.Compiled);
    private static readonly Regex VerbatimHead = new(@"^\\begin\{(verbatim\*?|Verbatim\*?|lstlisting|minted)\}(?:\[[^\]\n]*\])?", RegexOptions.Compiled);

    /// <summary>Every \verb|…| outside verbatim environments swapped for a placeholder (the stash holds its code span), and
    /// every verbatim or listing body (the stash holds its lines).</summary>
    internal static string StashVerb(string content, List<string> stash)
    {
        if (content.IndexOf(@"\verb", StringComparison.Ordinal) < 0 && !VerbatimRegion.IsMatch(content)) return content;
        var sb = new System.Text.StringBuilder(content.Length);
        var last = 0;
        foreach (Match region in VerbatimRegion.Matches(content))
        {
            sb.Append(Stash(content[last..region.Index]));
            sb.Append(Body(region.Value));
            last = region.Index + region.Length;
        }
        sb.Append(Stash(content[last..]));
        return sb.ToString();

        // One mark each side, never two: two backticks are TeX's opening quote, and ``\verb|x|'' paired the wrong marks. A
        // backtick inside the code is printed as a left quote, which the code span can hold (launch-bot #222, 19 Nov 2026).
        string Stash(string text) => VerbCommand.Replace(text, m =>
        {
            var code = m.Groups[2].Value.Replace('`', '\u2018');
            if (code.Length == 0) return "";
            stash.Add("`" + code + "`");
            return $"{VerbOpen}{stash.Count - 1}{VerbClose}";
        });

        // A verbatim or listing body is set aside too, its lines as typed: what reads the preamble and strips \documentclass,
        // \title, \author, \renewcommand and \bibliographystyle from the body emptied six of ACM's eleven verbatim blocks
        // (launch-bot #222, 19 Nov 2026). The \begin line and the line breaks around the body stay for the parser.
        string Body(string region)
        {
            var head = VerbatimHead.Match(region);
            if (!head.Success) return region;
            var start = head.Length;
            if (head.Groups[1].Value == "minted" && Regex.Match(region[start..], @"^\{[^}\n]*\}") is { Success: true } language)
                start += language.Length;
            var end = region.LastIndexOf(@"\end{", StringComparison.Ordinal);
            var firstBreak = region.IndexOf('\n', start);
            if (firstBreak < 0 || firstBreak >= end || region[start..firstBreak].Trim().Length > 0) return region;
            var lastBreak = region.LastIndexOf('\n', end - 1);
            if (lastBreak <= firstBreak || region[(lastBreak + 1)..end].Trim().Length > 0) return region;
            var body = region[(firstBreak + 1)..lastBreak].TrimEnd('\r');
            if (body.Trim().Length == 0) return region;
            stash.Add(body);
            return region[..(firstBreak + 1)] + $"{BodyOpen}{stash.Count - 1}{BodyClose}" + region[lastBreak..];
        }
    }

    private static readonly Regex PrintedEscape = new(
        @"\\char\s*(?:'(?<oct>[0-7]+)|""(?<hex>[0-9A-Fa-f]+)|`\\?(?<chr>\S)|(?<dec>\d+))\s?"
        + @"|\\(?<word>ldots|dots|textbackslash|textasciitilde|textasciicircum|textunderscore|textbar|textless|textgreater)\b(?:\{\})?\s?"
        + @"|\\(?<sym>[{}$%&#_ ,;:!~^])(?:\{\})?",
        RegexOptions.Compiled);

    /// <summary>Each local group of the body (<see cref="LatexDefinitions.LocalGroups"/>) as a placeholder; the group, as written, in <paramref name="stash"/>.</summary>
    internal static string StashLocalGroups(string content, List<string> stash)
    {
        var groups = LatexDefinitions.LocalGroups(content);
        if (groups.Count == 0) return content;
        var sb = new System.Text.StringBuilder(content.Length);
        var last = 0;
        foreach (var (start, length) in groups)
        {
            sb.Append(content, last, start - last);
            stash.Add(content.Substring(start, length));
            sb.Append(BodyOpen).Append(stash.Count - 1).Append(BodyClose);
            last = start + length;
        }
        sb.Append(content, last, content.Length - last);
        return sb.ToString();
    }

    /// <summary>
    /// Every <c>\texttt{…}</c> whose argument is only text and printable escapes (\char codes, \ldots, \textbackslash,
    /// \{, \$, \, …) swapped for a placeholder whose code span holds what it prints: <c>\texttt{{\char'134}begin}</c>
    /// is <c>`\begin`</c>. One with any other command (\textbf, \url, maths) is left to the usual reading.
    /// </summary>
    internal static string StashPrintedTexttt(string content, List<string> stash)
    {
        const string key = @"\texttt{";
        if (content.IndexOf(key, StringComparison.Ordinal) < 0) return content;
        var sb = new System.Text.StringBuilder(content.Length);
        var last = 0;
        for (var at = content.IndexOf(key, StringComparison.Ordinal); at >= 0; at = content.IndexOf(key, last, StringComparison.Ordinal))
        {
            var open = at + key.Length - 1;
            var close = Closing(content, open);
            if (close < 0) break;
            var arg = content[(open + 1)..close];
            if (Printed(arg) is { } code)
            {
                sb.Append(content, last, at - last);
                stash.Add("`" + code.Replace('`', '\u2018') + "`");
                sb.Append(VerbOpen).Append(stash.Count - 1).Append(VerbClose);
            }
            else sb.Append(content, last, close + 1 - last);
            last = close + 1;
        }
        sb.Append(content, last, content.Length - last);
        return sb.ToString();

        static int Closing(string s, int open)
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

        // What the argument prints, or null when it holds anything else than text, groups and printable escapes, or
        // nothing to resolve at all (plain text reads fine the usual way).
        static string? Printed(string arg)
        {
            if (arg.IndexOf('\\') < 0 || arg.Contains('\n') || arg.Contains('$') && !arg.Contains(@"\$")) return null;
            var text = PrintedEscape.Replace(arg, m =>
            {
                if (m.Groups["word"].Success)
                    return m.Groups["word"].Value switch
                    {
                        "ldots" or "dots" => "\u2026", "textbackslash" => "\uE0F6", "textasciitilde" => "~", "textasciicircum" => "^",
                        "textunderscore" => "_", "textbar" => "|", "textless" => "<", _ => ">",
                    };
                if (m.Groups["sym"].Success)
                    return m.Groups["sym"].Value[0] switch
                    {
                        ',' or ';' or ':' or ' ' => " ", '!' => "", '{' => "\uE0F7", '}' => "\uE0F8", var c => c.ToString(),
                    };
                int code;
                if (m.Groups["chr"].Success) code = m.Groups["chr"].Value[0];
                else if (m.Groups["hex"].Success) code = Convert.ToInt32(m.Groups["hex"].Value, 16);
                else if (m.Groups["oct"].Success) code = Convert.ToInt32(m.Groups["oct"].Value, 8);
                else code = int.Parse(m.Groups["dec"].Value);
                return code is >= 32 and <= 126 ? (code switch { '\\' => "\uE0F6", '{' => "\uE0F7", '}' => "\uE0F8", _ => ((char)code).ToString() }) : m.Value;
            });
            // Anything still a command is not plain printed text.
            if (text.IndexOf('\\') >= 0) return null;
            // Grouping braces print nothing; the escaped ones come back as characters.
            return text.Replace("{", "").Replace("}", "").Replace('\uE0F6', '\\').Replace('\uE0F7', '{').Replace('\uE0F8', '}');
        }
    }

    /// <summary>Every \verb placeholder back in the text it sat in, as its code span.</summary>
    private static void RestoreVerbInElements(ImportDocument document, IReadOnlyList<string> stash)
    {
        string Restore(string v)
        {
            // TeX's opening quote right before a code span is a typographic one, so the span's mark stays single.
            v = v.Replace("``" + VerbOpen, "\u201C" + VerbOpen);
            v = Regex.Replace(v, "(?<!`)`(?=\uE0F2)", "\u2018");
            v = VerbToken.Replace(v, m => int.TryParse(m.Groups[1].Value, out var n) && n < stash.Count ? stash[n] : m.Value);
            return BodyToken.Replace(v, m => int.TryParse(m.Groups[1].Value, out var n) && n < stash.Count ? stash[n] : m.Value);
        }
        void Fix(object target)
        {
            foreach (var prop in target.GetType().GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
            {
                if (prop.PropertyType != typeof(string) || !prop.CanRead || !prop.CanWrite || prop.GetIndexParameters().Length > 0) continue;
                if (prop.GetValue(target) is string v && (v.IndexOf(VerbOpen) >= 0 || v.IndexOf(BodyOpen) >= 0)) prop.SetValue(target, Restore(v));
            }
        }
        foreach (var element in document.Elements)
        {
            Fix(element);
            if (element is ImportTable table) foreach (var row in table.Rows) foreach (var cell in row) Fix(cell);
            if (element is ImportListItem item) foreach (var child in item.Children) Fix(child);
        }
    }

    /// <summary>Every \verb|…| outside verbatim environments as \texttt{…}, its LaTeX characters escaped.</summary>
    internal static string VerbAsTexttt(string content)
    {
        if (content.IndexOf(@"\verb", StringComparison.Ordinal) < 0) return content;
        var sb = new System.Text.StringBuilder(content.Length);
        var last = 0;
        foreach (Match region in VerbatimRegion.Matches(content))
        {
            sb.Append(VerbIn(content[last..region.Index]));
            sb.Append(region.Value);
            last = region.Index + region.Length;
        }
        sb.Append(VerbIn(content[last..]));
        return sb.ToString();

        static string VerbIn(string text) => VerbCommand.Replace(text, m => @"\texttt{" + EscapeVerb(m.Groups[2].Value) + "}");
    }

    private static string EscapeVerb(string raw)
    {
        var sb = new System.Text.StringBuilder(raw.Length + 8);
        foreach (var c in raw)
            sb.Append(c switch
            {
                '\\' => @"\textbackslash{}",
                '{' => @"\{",
                '}' => @"\}",
                '$' => @"\$",
                '&' => @"\&",
                '#' => @"\#",
                '%' => @"\%",
                '_' => @"\_",
                '^' => @"\textasciicircum{}",
                '~' => @"\textasciitilde{}",
                _ => c.ToString(),
            });
        return sb.ToString();
    }

    /// <summary>Removes todonotes' \todo[opts]{text}, \missingfigure[opts]{text} and \listoftodos (brace-balanced).</summary>
    internal static string StripReviewNotes(string text)
    {
        // A paper that defines \todo itself keeps it: its own macro, as written (OverleafImportFidelityTests).
        if (Regex.IsMatch(text, @"\\(?:re|provide)?(?:new)?command\*?\s*\{?\s*\\todo\b|\\def\s*\\todo\b")) return text;
        text = Regex.Replace(text, @"\\listoftodos\b(\[[^\]]*\])?", "");
        foreach (var name in new[] { "todo", "missingfigure" })
        {
            var pattern = new Regex(@"\\" + name + @"\b\s*(\[[^\]]*\])?\s*\{");
            for (var guard = 0; guard < 256; guard++)
            {
                var m = pattern.Match(text);
                if (!m.Success) break;
                var body = ExtractBraceBody(text, m.Index + m.Length - 1);
                if (body == null) break;
                text = text[..m.Index] + text[body.Value.EndExclusive..];
            }
        }
        return text;
    }

    /// <summary>Remove every occurrence of <c>\name{…}</c> (including the
    /// brace arg) from the text. Brace-balanced.</summary>
    private static string StripBraceArgCommand(string text, string name)
    {
        var pattern = @"\\" + Regex.Escape(name) + @"\s*\{";
        while (true)
        {
            var m = Regex.Match(text, pattern);
            if (!m.Success) break;
            var openIdx = m.Index + m.Length - 1;
            var body = ExtractBraceBody(text, openIdx);
            if (body == null) break;
            text = text.Substring(0, m.Index) + text.Substring(body.Value.EndExclusive);
        }
        return text;
    }

    /// <summary>A group header's label without the bold that is the group header's style ("**Scores**" → "Scores").</summary>
    private static string WithoutWholeBold(string label) =>
        label.Length > 4 && label.StartsWith("**", StringComparison.Ordinal) && label.EndsWith("**", StringComparison.Ordinal)
        && label.IndexOf("**", 2, StringComparison.Ordinal) == label.Length - 2 ? label[2..^2] : label;

    /// <summary>Every <c>\name{X}</c> as <c>{mark}X{mark}</c> (X trimmed; an empty X goes). Brace-balanced.</summary>
    private static string MarkBraceArgCommand(string text, string name, string mark)
    {
        var pattern = new Regex(@"\\" + Regex.Escape(name) + @"\s*\{");
        for (var guard = 0; guard < 64; guard++)
        {
            var m = pattern.Match(text);
            if (!m.Success) break;
            var body = ExtractBraceBody(text, m.Index + m.Length - 1);
            if (body == null) break;
            var inner = body.Value.Content.Trim();
            text = text[..m.Index] + (inner.Length == 0 ? "" : mark + inner + mark) + text[body.Value.EndExclusive..];
        }
        return text;
    }

    /// <summary>Replace every occurrence of <c>\name{X}</c> with <c>X</c>
    /// (unwraps the brace arg). Brace-balanced; handles nested commands.</summary>
    private static string UnwrapBraceArgCommand(string text, string name)
    {
        var pattern = @"\\" + Regex.Escape(name) + @"\s*\{";
        // Iterate until no more matches; each replacement may expose more.
        for (var guard = 0; guard < 64; guard++)
        {
            var m = Regex.Match(text, pattern);
            if (!m.Success) break;
            var openIdx = m.Index + m.Length - 1;
            var body = ExtractBraceBody(text, openIdx);
            if (body == null) break;
            text = text.Substring(0, m.Index) + body.Value.Content + text.Substring(body.Value.EndExclusive);
        }
        return text;
    }

    /// <summary>Replace every occurrence of <c>\name{a}{b}…{n}</c> with
    /// just the <paramref name="keepArg"/>-th brace arg (1-indexed).
    /// Brace-balanced; bails on malformed input.</summary>
    private static string UnwrapNAryCommand(string text, string name, int argCount, int keepArg)
    {
        if (keepArg < 1 || keepArg > argCount) return text;
        var pattern = @"\\" + Regex.Escape(name) + @"\s*\{";
        for (var guard = 0; guard < 64; guard++)
        {
            var m = Regex.Match(text, pattern);
            if (!m.Success) break;
            var pos = m.Index + m.Length - 1;
            var args = new List<(string Content, int EndExclusive)>(argCount);
            var ok = true;
            for (var a = 0; a < argCount; a++)
            {
                if (pos >= text.Length || text[pos] != '{') { ok = false; break; }
                var body = ExtractBraceBody(text, pos);
                if (body == null) { ok = false; break; }
                args.Add(body.Value);
                pos = body.Value.EndExclusive;
            }
            if (!ok) break;
            text = text.Substring(0, m.Index) + args[keepArg - 1].Content + text.Substring(args[^1].EndExclusive);
        }
        return text;
    }

    private static ImportTable ParseTabular(string tabularContent)
    {
        var table = new ImportTable();

        // Lilia's own long-table and 2g markup, so a table it wrote reads back as itself: the
        // notes a ThreePartTable carried in (see NormaliseCoverageEnvironments), the head a
        // longtable repeats on later pages (a copy of the first), the caption row, and the
        // last foot's \insertTableNotes.
        var carried = Regex.Match(tabularContent, @"^\s*\\liliaTableNotes\{");
        if (carried.Success && ExtractBraceBody(tabularContent, carried.Index + carried.Length - 1) is { } notesBody)
        {
            ReadTableNotes(notesBody.Content, table);
            tabularContent = tabularContent[notesBody.EndExclusive..];
        }
        tabularContent = Regex.Replace(tabularContent, @"\\endfirsthead[\s\S]*?\\endhead\b", "");
        tabularContent = Regex.Replace(tabularContent, @"\\insertTableNotes\b", "");

        var rows = SplitRows(tabularContent);

        // Track \hline positions between data rows so we can guess the header row
        // (the row immediately before the second \hline boundary, when present).
        var hlineCountSoFar = 0;
        var hlineBeforeFirstData = 0;
        // The header's rule (the first \midrule after a row), how many rows stood above it,
        // and the rows a later \midrule (or \addlinespace) starts a group at.
        var headRuleSeen = false;
        var headRows = 0;
        var groupStarts = new List<int>();
        List<string>? firstRowRaw = null;

        foreach (var rowStr in rows)
        {
            // P0-2: don't drop the entire row when it merely *starts* with \hline.
            // Strip \hline / \cline directives anywhere in the row, then keep what remains.
            var trimmedRow = rowStr.Trim();
            if (string.IsNullOrEmpty(trimmedRow))
                continue;

            // A longtable's caption row: the caption and label, not cells.
            var captionRow = Regex.Match(trimmedRow, @"^(?:\\(?:hline|toprule)\b\s*)*\\caption\b");
            if (captionRow.Success)
            {
                var cap = MatchBalanced(trimmedRow, "caption");
                if (cap.HasValue && string.IsNullOrEmpty(table.Caption))
                    table.Caption = CaptionText(cap.Value.Inner).Trim();
                var lbl = Regex.Match(trimmedRow, @"\\label\{([^}]+)\}");
                if (lbl.Success && string.IsNullOrEmpty(table.Label)) table.Label = lbl.Groups[1].Value.Trim();
                continue;
            }
            if (Regex.IsMatch(trimmedRow, @"^\\label\{[^}]+\}$"))
            {
                if (string.IsNullOrEmpty(table.Label)) table.Label = Regex.Match(trimmedRow, @"\{([^}]+)\}").Groups[1].Value.Trim();
                continue;
            }

            var rule = Regex.IsMatch(trimmedRow, @"\\midrule\b");
            // A table without rules marks a row group with space (Lilia's Copy LaTeX), never its header.
            var space = Regex.IsMatch(trimmedRow, @"\\addlinespace\b");

            // Count and strip leading horizontal-rule directives.
            // longtable directives (\endfirsthead, \endhead, \endfoot,
            // \endlastfoot, \caption{…}\\) live in the body too — they
            // mark header/footer row boundaries that don't belong in cells.
            var stripped = Regex.Replace(trimmedRow,
                @"\\hline\b|\\cline\{[^}]*\}|\\toprule\b|\\midrule\b|\\bottomrule\b|\\endfirsthead\b|\\endhead\b|\\endfoot\b|\\endlastfoot\b|\\kill\b",
                m =>
                {
                    hlineCountSoFar++;
                    return string.Empty;
                }).Trim();
            // \cmidrule(lr){2-3} and \addlinespace[…] are rules too; left in, they became the
            // first cell's text.
            stripped = Regex.Replace(stripped, @"\\cmidrule\s*(?:\([a-z]*\))?\s*\{[^}]*\}|\\addlinespace\b(?:\[[^\]]*\])?", "").Trim();

            if (rule && !headRuleSeen && table.Rows.Count > 0) { headRuleSeen = true; headRows = table.Rows.Count; }
            else if ((rule && headRuleSeen || space) && table.Rows.Count > 0 && !string.IsNullOrEmpty(stripped)) groupStarts.Add(table.Rows.Count);

            if (string.IsNullOrEmpty(stripped))
                continue;

            // On the row's own & only: \& is an ampersand, and one inside braces belongs to a command (R\&D was two
            // cells, "R" and "D": launch-bot #152, 18 Nov 2026).
            var cells = SplitCells(stripped);
            var row = new List<ImportTableCell>();

            foreach (var cell in cells)
            {
                // A note's mark: the cell keeps its text and remembers the mark. In an S column
                // the mark is braced after the number.
                string? mark = null;
                var raw = Regex.Replace(cell, @"\{\\tnote\{([^}]*)\}\}|\\tnote\{([^}]*)\}", m =>
                {
                    mark ??= (m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).Trim();
                    return "";
                });
                // \tablefootnote{…} (the tablefootnote package): the cell's note, under the table as a \tnote's is. It was
                // left in the cell's text (4 Dec 2026). Its key only ties the note to the cell; the export letters the marks.
                while (MatchBalanced(raw, "tablefootnote") is { } footnote)
                {
                    raw = raw.Remove(footnote.Start, footnote.End - footnote.Start);
                    var noteText = Regex.Replace(footnote.Inner, @"\s+", " ").Trim();
                    if (mark is not null || noteText.Length == 0) continue;
                    mark = $"tablefootnote-{table.Notes.Count + 1}";
                    table.Notes.TryAdd(mark, noteText);
                }
                // Clean the cell BEFORE computing formatting spans so the
                // raw `\textbf` / `\itshape` / `\multicolumn` markup doesn't
                // leak into block text or downstream rendering. We lose the
                // FormattingSpan signal for these (the export round-trip no
                // longer re-applies bold inside cells), but keeping the raw
                // markup in the text caused worse downstream behaviour:
                // `EscapeLatex` turned `\textbf{X}` into visible escaped
                // junk, and the no-leak invariant flagged every cell as a
                // leak.
                var cellText = CleanCellText(raw.Trim());
                row.Add(new ImportTableCell
                {
                    Text = cellText,
                    Formatting = ParseLatexFormatting(cellText),
                    NoteMark = string.IsNullOrEmpty(mark) ? null : mark,
                });
            }

            if (row.Count > 0)
            {
                if (table.Rows.Count == 0)
                {
                    hlineBeforeFirstData = hlineCountSoFar;
                    firstRowRaw = cells.Select(c => c.Trim()).ToList();
                }
                table.Rows.Add(row);
            }
        }

        // A group header row: the first of two or more rows above the header's rule, holding
        // \multicolumn labels and empty cells. Its groups are kept and the row is not a cell row.
        if (headRuleSeen && headRows >= 2 && firstRowRaw is not null
            && firstRowRaw.Any(c => Regex.IsMatch(c, @"\\multicolumn\s*\{"))
            && firstRowRaw.All(c => Regex.Replace(c, @"^\\liliaHeadRow\b\s*", "").Trim() is var t && (t.Length == 0 || Regex.IsMatch(t, @"^\\multicolumn\s*\{"))))
        {
            var col = 0;
            foreach (var c in firstRowRaw)
            {
                var m = Regex.Match(Regex.Replace(c, @"^\\liliaHeadRow\b\s*", ""), @"^\\multicolumn\s*\{\s*(\d+)\s*\}");
                var span = m.Success ? Math.Max(1, int.Parse(m.Groups[1].Value)) : 1;
                if (m.Success)
                    table.HeaderGroups.Add((col, span, WithoutWholeBold(CleanCellText(c))));
                col += span;
            }
            table.Rows.RemoveAt(0);
            groupStarts = groupStarts.Select(i => i - 1).ToList();
            headRows--;
        }
        // Body rows are numbered from the first row under the header (one row when no rule marked it).
        if (!headRuleSeen) headRows = table.Rows.Count > 1 ? 1 : 0;
        table.RowGroupStarts = groupStarts.Select(i => i - headRows).Where(i => i > 0).Distinct().ToList();

        // Header heuristic: if a horizontal rule appeared before the first data row
        // AND the first row has the same column count as the rest, treat it as a header.
        // Falls back to "any table with >1 row has a header" (the prior behavior).
        table.HasHeaderRow = table.Rows.Count > 1
            && (hlineBeforeFirstData > 0 || table.Rows.Count > 1);

        return table;
    }

    /// <summary>
    /// <c>\item[a] text</c> entries of a <c>tablenotes</c> / <c>TableNotes</c> body into
    /// <see cref="ImportTable.Notes"/>, by mark.
    /// </summary>
    /// <returns>The items without a mark (<c>\item Source: …</c>), which no cell points to (4 Dec 2026).</returns>
    private static List<string> ReadTableNotes(string body, ImportTable table)
    {
        var unmarked = new List<string>();
        foreach (Match m in Regex.Matches(body, @"\\item\b\s*(?:\[([^\]]*)\])?\s*([\s\S]*?)(?=\\item\b|\\end\{|$)"))
        {
            var mark = m.Groups[1].Value.Trim();
            var text = Regex.Replace(m.Groups[2].Value, @"\\(?:footnotesize|small|scriptsize|tiny)\b", "");
            text = Regex.Replace(text, @"\s+", " ").Trim();
            if (text.Length == 0) continue;
            if (mark.Length > 0) table.Notes.TryAdd(mark, text);
            else unmarked.Add(text);
        }
        return unmarked;
    }

    /// <summary>A command that is only layout in a table float: spacing, size, alignment, wrappers, settings.</summary>
    private static readonly Regex FloatLayoutCommand = new(
        @"\\(?:centering|raggedright|raggedleft|smallskip|medskip|bigskip|par|noindent|hfill|vfill|footnotesize|small|scriptsize|tiny|normalsize)(?![A-Za-z@])\*?"
        + @"|\\(?:begin|end)\{(?:threeparttable|center|flushleft|minipage|adjustbox|small|footnotesize)\}(?:\[[^\]]*\])?(?:\{[^{}]*\})?"
        + @"|\\(?:vspace|hspace)\*?\{[^{}]*\}|\\(?:vskip|kern)\s*-?[\d.]+\s*[a-z]{2}"
        + @"|\\(?:resizebox|scalebox|adjustbox)\*?(?:\{(?:[^{}]|\{[^{}]*\})*\}){1,2}(?:\[[^\]]*\])?\{\s*\}"
        + @"|\\(?:captionsetup|setlength|renewcommand|rowcolors|arrayrulecolor|setcellgapes|makegapedcells)\*?(?:\[[^\]]*\])?(?:\{(?:[^{}]|\{[^{}]*\})*\})*",
        RegexOptions.Compiled);

    /// <summary>
    /// The text a table float holds besides its tabular, caption, label and notes: a note written as text under the
    /// tabular ("\smallskip \footnotesize Note: …"), or null when only layout commands are left (4 Dec 2026).
    /// </summary>
    private static string? TextUnderTable(string outside, Match notes)
    {
        var rest = outside;
        if (notes.Success) rest = rest.Remove(notes.Index, notes.Length);
        if (MatchBalanced(rest, "caption") is { } cap) rest = rest.Remove(cap.Start, cap.End - cap.Start);
        rest = Regex.Replace(rest, @"(?<!\\)%.*$", "", RegexOptions.Multiline);
        rest = Regex.Replace(rest, @"\\label\{[^}]*\}", "");
        rest = FloatLayoutCommand.Replace(rest, " ");
        rest = Regex.Replace(rest, @"\s+", " ").Trim();
        // A group around the note ({\footnotesize Note: …}) keeps its text.
        while (rest.Length >= 2 && rest[0] == '{' && rest[^1] == '}') rest = rest[1..^1].Trim();
        rest = Regex.Replace(rest, @"\{\s*\}", "").Trim();
        // Words, not leftovers of commands: a letter run outside any command name.
        return Regex.IsMatch(Regex.Replace(rest, @"\\[A-Za-z@]+", ""), @"[A-Za-z]{2,}") ? rest : null;
    }
}
