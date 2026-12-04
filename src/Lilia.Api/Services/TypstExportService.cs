using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.Blocks;
using Lilia.Core.Entities;
using Lilia.Import.Services;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Lilia.Engines;

namespace Lilia.Api.Services;

/// <summary>
/// Block model → Typst source. Mirrors <see cref="LaTeXExportService"/>'s
/// RenderBlock switch but emits Typst syntax instead of LaTeX commands.
///
/// Strategic role: live preview engine. Typst compiles in &lt;500ms vs
/// pdflatex's 8–30s, so this is what the editor calls when the user
/// wants a fresh preview while typing. pdflatex stays on the export
/// path for publication-grade output (full CTAN coverage, journal
/// submission compatibility).
///
/// User-facing UI never says "Typst" — engine selection happens
/// inside the API based on what the document needs (PreviewService
/// routes to Typst first, falls back to pdflatex on unsupported
/// features). Per the pre-launch plan: "relieves user from choosing
/// typst vs latex".
///
/// Tier-3 telemetry: every block type that hits the default-case
/// fallback writes a `silent_fallback` event with `source_format='typst'`
/// so we see real-world coverage gaps as users hit them.
/// </summary>
public class TypstExportService : ITypstExportService
{
    private readonly ILogger<TypstExportService> _logger;

    /// <summary>
    /// Whether this document has references to point the directive at. Set
    /// per build; the bibliography block renderer is static and cannot see
    /// the document, which is how the directive came to be unconditional.
    /// </summary>
    [ThreadStatic]
    private static bool HasBibliographyEntries;

    /// <summary>
    /// Staged image paths for the build in progress. Static for the same
    /// reason as the flag above — the block renderers take only their own
    /// content — and per-thread so concurrent exports cannot see each
    /// other's files.
    /// </summary>
    [ThreadStatic]
    private static IReadOnlyDictionary<string, string>? LocalImagePaths;

    /// <summary>The TikZ figures drawn for this build, by source (see <see cref="TypstExportOptions.TikzFigures"/>).</summary>
    [ThreadStatic]
    private static IReadOnlyDictionary<string, TikzStaged>? TikzFigures;

    // The accessible PDF's build (PDF/UA-1, launch-bot #259, 19 Nov 2026): every figure gets alt text, its number
    // counted here for a figure with no description, and any maths is noted (the accessible PDF then goes to LaTeX,
    // which tags maths as MathML). Per build and per thread, like the state above.
    [ThreadStatic]
    private static bool Accessible;
    [ThreadStatic]
    private static int FigureCount;
    [ThreadStatic]
    private static string? FigureWord;
    [ThreadStatic]
    private static bool EmittedMath;
    // The document's own maths macros (4 Dec 2026, the tester's retest: \DeclareMathOperator\rad{rad} printed "r a d", the
    // letters of an unknown command). Expanded before a formula is written, an operator as \operatorname, which Typst
    // writes op("rad"). Per build and per thread, like the state above.
    [ThreadStatic]
    private static IReadOnlyDictionary<string, Lilia.Core.Capabilities.MacroDefinition>? DocumentMacros;
    private readonly IImportTelemetrySink _telemetry;

    public TypstExportService(
        ILogger<TypstExportService>? logger = null,
        IImportTelemetrySink? telemetry = null)
    {
        _logger = logger ?? NullLogger<TypstExportService>.Instance;
        _telemetry = telemetry ?? new NoopImportTelemetrySink();
    }

    /// <summary>
    /// Build a complete Typst document from in-memory blocks. Mirrors
    /// LaTeXExportService.BuildSingleFileLatex — same shape, different
    /// output language.
    ///
    /// Column handling (LILIA-136): per-block "effective column count"
    /// is derived from layout-dimension groups (see <see cref="BlockGroup"/>).
    /// Blocks NOT in any layout group fall back to <c>doc.Columns</c>
    /// (the doc-level default we shipped in LILIA-135). Contiguous
    /// blocks with the same effective count are batched into a single
    /// <c>#columns(N)[ ... ]</c> wrapper; runs of 1 column are emitted
    /// inline. This composes naturally — a 2-col doc with a 1-col
    /// layout group around the abstract gets a single-column abstract
    /// followed by a `#columns(2)[...]` body, matching the standard
    /// academic-paper shape.
    /// </summary>
    public string BuildTypstDocument(
        Document doc,
        List<Block> blocks,
        IReadOnlyList<BlockGroup>? layoutGroups = null,
        TypstExportOptions? options = null) =>
        Build(doc, blocks, layoutGroups, options ?? new TypstExportOptions(), out _);

    /// <summary>
    /// The document as a PDF/UA-1 source (launch-bot #259, 19 Nov 2026): the same Typst as
    /// <see cref="BuildTypstDocument"/>, plus what PDF/UA-1 requires that the normal build leaves out: a title that
    /// is never empty, the document's language (<c>set text(lang:)</c>) and alt text on every figure (its description,
    /// else its caption, else "Figure N"). <see cref="TypstAccessibleSource.HasMaths"/> says whether the document has
    /// maths, which PDF/UA-1 wants alt text for: the caller sends such a document to LaTeX, which tags maths as MathML.
    /// </summary>
    public TypstAccessibleSource BuildAccessibleTypstDocument(
        Document doc,
        List<Block> blocks,
        IReadOnlyList<BlockGroup>? layoutGroups,
        TypstExportOptions options)
    {
        options.Accessible = true;
        var source = Build(doc, blocks, layoutGroups, options, out var hasMaths);
        return new TypstAccessibleSource(source, hasMaths);
    }

    private string Build(
        Document doc,
        List<Block> blocks,
        IReadOnlyList<BlockGroup>? layoutGroups,
        TypstExportOptions options,
        out bool hasMaths)
    {
        // The bibliography block renderer is static and cannot see the
        // document, so tell it here whether there is anything to cite.
        HasBibliographyEntries = options.HasBibliography ?? doc.BibliographyEntries?.Count > 0;
        LocalImagePaths = options.LocalImagePaths;
        TikzFigures = options.TikzFigures;
        Accessible = options.Accessible;
        FigureCount = 0;
        EmittedMath = false;
        DocumentMacros = MathMacrosOf(doc.CustomPreamble);
        FigureWord = options.Accessible ? FigureName(options.Language) : null;
        try
        {
            var source = BuildTypstDocumentCore(doc, blocks, layoutGroups, options);
            hasMaths = EmittedMath;
            return source;
        }
        finally
        {
            // The state is the build's, not the thread's: pool threads are
            // reused, and what a build left here leaked into the next render
            // on the same thread (a lone bibliography block got a directive
            // pointing at a .bib that does not exist).
            ClearBuildState();
        }
    }

    private static void ClearBuildState()
    {
        HasBibliographyEntries = false;
        LocalImagePaths = null;
        TikzFigures = null;
        Accessible = false;
        FigureCount = 0;
        FigureWord = null;
        EmittedMath = false;
        DocumentMacros = null;
    }

    /// <summary>The preamble's macros as the maths reads them: an operator (\DeclareMathOperator) is its \operatorname.</summary>
    internal static IReadOnlyDictionary<string, Lilia.Core.Capabilities.MacroDefinition>? MathMacrosOf(string? customPreamble)
    {
        if (string.IsNullOrWhiteSpace(customPreamble)) return null;
        var collected = Lilia.Core.Capabilities.PreambleMacroCollector.Collect(customPreamble);
        if (collected.Count == 0) return null;
        return collected.ToDictionary(kv => kv.Key, kv => kv.Value.Form switch
        {
            "DeclareMathOperator" => kv.Value with { Body = $@"\operatorname{{{kv.Value.Body}}}" },
            "DeclareMathOperator*" => kv.Value with { Body = $@"\operatorname*{{{kv.Value.Body}}}" },
            _ => kv.Value,
        }, StringComparer.Ordinal);
    }

    /// <summary>"Figure", in the document's language, for a figure's alt text when it has no description or caption.</summary>
    private static string FigureName(string? language) =>
        DocumentLanguage.Names(language is not null && DocumentLanguage.Specs.TryGetValue(language, out var spec) ? spec : null).Figure;

    /// <summary>
    /// <c>set text(lang:, region:)</c> for a BCP 47 code ("fr", "en-GB"); English when the code isn't one Typst reads.
    /// PDF/UA-1 does not refuse a PDF without it, but a screen reader picks its voice from it (launch-bot #259).
    /// </summary>
    internal static string TypstLanguageRule(string? language)
    {
        var m = Regex.Match(language ?? "", @"^(?<lang>[a-z]{2,3})(?:-(?<region>[A-Z]{2}))?$");
        if (!m.Success) return "#set text(lang: \"en\")";
        return m.Groups["region"].Success
            ? $"#set text(lang: \"{m.Groups["lang"].Value}\", region: \"{m.Groups["region"].Value}\")"
            : $"#set text(lang: \"{m.Groups["lang"].Value}\")";
    }

    /// <summary>
    /// A figure's alt text for PDF/UA-1 (launch-bot #259, 19 Nov 2026): its description, else its caption (as plain
    /// text, the way TaggedPdf chooses for the LaTeX accessible PDF), else "Figure N" in the document's language.
    /// </summary>
    internal static string FigureAlt(JsonElement content, int number, string figureWord)
    {
        var described = TaggedPdf.AltOf(content);
        var plain = described is null ? "" : ProseLatex.PlainForWord(described);
        // The editor's own marks (**bold**, *italic*, ==highlight==, ~~strike~~, `code`), which PlainForWord leaves.
        plain = Regex.Replace(plain, @"\*\*|==|~~|`", "");
        plain = Regex.Replace(plain, @"(?<![\w*])[*_](?=\S)([^*_]+?)(?<=\S)[*_](?![\w*])", "$1");
        plain = Regex.Replace(plain, @"\s+", " ").Trim();
        return plain.Length > 0 ? plain : $"{figureWord} {number}";
    }

    /// <summary>The figure's alt text as a Typst argument (<c>, alt: "…"</c>); empty outside the accessible build.</summary>
    private static string AltArgument(JsonElement content, bool numbered)
    {
        if (!Accessible) return "";
        var number = numbered ? ++FigureCount : FigureCount;
        return $", alt: {QuoteTypst(FigureAlt(content, number, FigureWord ?? "Figure"))}";
    }

    private string BuildTypstDocumentCore(
        Document doc,
        List<Block> blocks,
        IReadOnlyList<BlockGroup>? layoutGroups,
        TypstExportOptions options)
    {

        var sb = new StringBuilder();

        // Resolve title/author/date from a Title block when present —
        // same single-source-of-truth as LaTeX (RenderService.ResolveTitleMeta /
        // LaTeXExportService.AppendTitleMeta). Live preview is Typst-first, so
        // without this author/date tokens never appear in the PDF.
        var (titleText, authorText, dateText) = ResolveTitleMeta(doc, blocks);

        // Document preamble — Typst calls these "set" rules for global
        // styles. Body content follows directly; no \documentclass
        // ceremony like LaTeX needs.
        sb.AppendLine($"// {EscapeTypstComment(titleText)}");
        // PDF/UA-1 refuses a PDF with no title (launch-bot #259, 19 Nov 2026). Only the file's title: the page prints
        // what it always printed.
        var metaTitle = titleText;
        if (options.Accessible && string.IsNullOrWhiteSpace(metaTitle)) metaTitle = "Untitled document";
        var gridAuthors = TypstTitleAuthors.ParseForGrid(authorText);
        if (gridAuthors.Count > 0)
        {
            sb.AppendLine(
                $"#set document(title: {QuoteTypst(metaTitle)}, author: ({TypstTitleAuthors.NameArray(gridAuthors, QuoteTypst)}))");
        }
        else if (!string.IsNullOrWhiteSpace(authorText))
        {
            sb.AppendLine(
                $"#set document(title: {QuoteTypst(metaTitle)}, author: ({QuoteTypst(PlainTitleMetaForTypst(authorText))}))");
        }
        else
        {
            sb.AppendLine($"#set document(title: {QuoteTypst(metaTitle)})");
        }
        sb.AppendLine($"#set page(paper: {QuoteTypst(MapPaper(doc.PaperSize))})");
        // Font fallback list — Typst tries each in order, and the list always
        // ends at a family bundled with the typst binary so it resolves without
        // consulting the host.
        //
        // The previous comment here claimed production had "Linux Libertine
        // installed via the Dockerfile". It does not: the Dockerfile installs
        // fonts-liberation, an unrelated family. See MapFontList.
        // The document's own size (the default is 12pt). This was 11pt for every document, so the
        // preview and the LaTeX PDF of the same document set text at different sizes (5 Oct review).
        sb.AppendLine($"#set text(font: ({MapFontList(doc.FontFamily)}), size: {TypstFontSize(doc.FontSize)}pt)");
        // The accessible PDF says which language it is in (launch-bot #259, 19 Nov 2026); the normal one is unchanged.
        if (options.Accessible) sb.AppendLine(TypstLanguageRule(options.Language));
        sb.AppendLine($"#set par(justify: true)");
        // Number what the PDF numbers, so a reference has a number to print:
        // sections and display equations, as pdflatex does. Tables carry their
        // caption above, as the LaTeX export writes it.
        sb.AppendLine("#set heading(numbering: \"1.1\")");
        sb.AppendLine("#set math.equation(numbering: \"(1)\")");
        sb.AppendLine("#show figure.where(kind: table): set figure.caption(position: top)");
        sb.AppendLine();

        // Visible title block (maketitle analogue). Imported docs often
        // promote \title{X} into a top-level heading — skip that duplicate.
        var titleDuplicateBlockId = FindTitleDuplicateBlockId(titleText, blocks);
        AppendTypstTitleBlock(sb, titleText, authorText, dateText);

        var defaultCols = Math.Clamp(doc.Columns, 1, 3);
        var blockToCols = BuildBlockColumnMap(layoutGroups, defaultCols);

        // Emit blocks in run-batches of equal effective column count.
        // Switching column count flushes the current run wrapper and
        // opens a new one. Single-column runs are emitted inline (no
        // wrapper) since `#columns(1)[...]` is a no-op that just adds
        // visual noise to the source.
        // Title blocks are preamble metadata (handled above) — skip body emit.
        var orderedBlocks = blocks
            .Where(b =>
                (!titleDuplicateBlockId.HasValue || b.Id != titleDuplicateBlockId.Value) &&
                !string.Equals(b.Type, BlockTypes.Title, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(b.Type, "title", StringComparison.OrdinalIgnoreCase))
            .OrderBy(b => b.SortOrder)
            .ToList();

        // Every key the document defines, by the rule the LaTeX export and the
        // editor's index use — so all three agree on what "tab:results" is.
        var defined = ReferenceIndex.Build(blocks).Targets
            .GroupBy(t => t.Key, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        // The subset Typst can number, because the label was attached here.
        var attached = new Dictionary<string, ReferenceTarget>(StringComparer.Ordinal);

        int? currentRunCols = null;
        foreach (var block in orderedBlocks)
        {
            var rendered = RenderBlock(block);
            if (string.IsNullOrWhiteSpace(rendered)) continue;

            var key = AttachableLabel(block, rendered);
            if (key is not null && defined.TryGetValue(key, out var target) && !attached.ContainsKey(key))
            {
                // Right after the element it names: at the block's label slot when it has one
                // (a table with notes under it, or a long one in its own scope), else at the end.
                rendered = rendered.Contains(LabelSlot, StringComparison.Ordinal)
                    ? rendered.Replace(LabelSlot, $" <{key}>", StringComparison.Ordinal)
                    : $"{rendered} <{key}>";
                attached[key] = target;
            }
            rendered = rendered.Replace(LabelSlot, "", StringComparison.Ordinal);

            var blockCols = blockToCols.TryGetValue(block.Id, out var n) ? n : defaultCols;

            if (blockCols != currentRunCols)
            {
                if (currentRunCols is > 1) sb.AppendLine("]");
                if (blockCols > 1) sb.AppendLine($"#columns({blockCols})[");
                currentRunCols = blockCols;
            }

            sb.AppendLine(rendered);
            sb.AppendLine();
        }

        if (currentRunCols is > 1) sb.AppendLine("]");

        if (attached.Count > 0) sb.Append(LabelNumbersProbe(attached.Values));

        return ResolveReferences(sb.ToString(), defined, attached);
    }

    /// <summary>The label on the probe element; see <see cref="LabelNumbersEval"/>.</summary>
    internal const string LabelNumbersTag = "lilia-label-numbers";

    /// <summary>
    /// What to <c>typst eval</c> after a preview compile to read back the number
    /// and page Typst gave each label — so the editor can show them without a
    /// PDF compile. JSON: <c>[["tab:results","1",2], …]</c>.
    /// </summary>
    public const string LabelNumbersEval = "query(<" + LabelNumbersTag + ">).first().value";

    /// <summary>
    /// An invisible element listing, for each attached label, what \ref would
    /// print and the page — computed by Typst from the same counters that
    /// numbered the PDF, never counted here.
    /// </summary>
    private static string LabelNumbersProbe(IEnumerable<ReferenceTarget> targets)
    {
        var sb = new StringBuilder();
        sb.AppendLine("#context [#metadata((");
        foreach (var t in targets)
        {
            var (counter, pattern) = t.Kind switch
            {
                ReferenceKind.Section => ("counter(heading)", "1.1"),
                ReferenceKind.Equation => ("counter(math.equation)", "1"),
                ReferenceKind.Table => ("counter(figure.where(kind: table))", "1"),
                _ => ("counter(figure.where(kind: image))", "1"),
            };
            sb.AppendLine(
                $"  (\"{t.Key}\", numbering(\"{pattern}\", ..{counter}.at(<{t.Key}>)), counter(page).at(<{t.Key}>).first()),");
        }
        sb.AppendLine($")) <{LabelNumbersTag}>]");
        return sb.ToString();
    }

    // ────────── cross-references ──────────

    // Markers FormatInline leaves where a reference was, resolved once the whole
    // document is known. Control characters: nothing in escaping touches them.
    private const char RefOpen = '\u0001', RefSep = '\u0002', RefClose = '\u0003';
    private static readonly Regex RefMarker = new("\u0001([A-Za-z]+)\u0002([^\u0003]*)\u0003", RegexOptions.Compiled);

    /// <summary>A key Typst's <c>&lt;label&gt;</c> and <c>@ref</c> syntax both accept.</summary>
    private static readonly Regex TypstLabelSafe = new(@"^[A-Za-z0-9_](?:[A-Za-z0-9_:.\-]*[A-Za-z0-9_])?$", RegexOptions.Compiled);

    /// <summary>
    /// The key to attach after this block's Typst, or null. Only elements Typst
    /// numbers the way pdflatex does: a numbered heading, a numbered display
    /// equation, a figure, a captioned table. Anything else — a theorem, which
    /// is a plain block here; an equation* — is left unlabelled, and a
    /// reference to it prints the pending slot rather than a wrong number.
    /// </summary>
    /// <summary>
    /// Where a block's label goes when it is not the end of the block's Typst: a table's notes
    /// follow its figure, and a long table's figure sits in a scope of its own. Removed when
    /// there is no label.
    /// </summary>
    internal const string LabelSlot = "\u0002label\u0002";

    private static string? AttachableLabel(Block block, string rendered)
    {
        if (rendered.StartsWith("//", StringComparison.Ordinal)) return null;   // a placeholder comment
        var content = block.Content?.RootElement ?? default;
        if (content.ValueKind != JsonValueKind.Object) return null;
        if (!content.TryGetProperty("label", out var l) || l.ValueKind != JsonValueKind.String) return null;

        var numbered = !(content.TryGetProperty("numbered", out var n) && n.ValueKind == JsonValueKind.False);
        var eligible = block.Type switch
        {
            "heading" => numbered,
            "equation" => numbered && rendered.StartsWith("$ ", StringComparison.Ordinal),
            "figure" => rendered.StartsWith("#figure(", StringComparison.Ordinal),
            "table" => rendered.StartsWith("#figure(", StringComparison.Ordinal) || rendered.Contains(LabelSlot, StringComparison.Ordinal),
            _ => false,
        };
        if (!eligible) return null;

        var key = LabelKey.Effective(block.Type, l.GetString());
        return key.Length > 0 && TypstLabelSafe.IsMatch(key) ? key : null;
    }

    /// <summary>
    /// Replace each reference marker with what pdflatex would print, measured
    /// command by command (25 Sep): <c>\ref</c> 1, <c>\eqref</c> (1), <c>\cref</c>
    /// table 1 · eq. (1) · fig. 1 · section 1, <c>\Cref</c> Table 1 · Equation (1),
    /// <c>\autoref</c> Table 1 · Equation 1, a missing label ??. Typst prints the
    /// number itself through <c>@key[]</c>; the word is written here, because
    /// Typst's own words ("Equation 1") are not cleveref's.
    /// </summary>
    internal static string ResolveReferences(
        string typst,
        IReadOnlyDictionary<string, ReferenceTarget> defined,
        IReadOnlyDictionary<string, ReferenceTarget> attached)
    {
        return RefMarker.Replace(typst, m =>
        {
            var form = m.Groups[1].Value;
            var keys = m.Groups[2].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            return string.Join(", ", keys.Select(k => TypstReference(form, k, defined, attached)));
        });
    }

    private static string TypstReference(
        string form, string key,
        IReadOnlyDictionary<string, ReferenceTarget> defined,
        IReadOnlyDictionary<string, ReferenceTarget> attached)
    {
        // Nothing carries the label: what the PDF prints, so the preview does
        // not compile a document the PDF would show broken as if it were fine.
        if (!defined.TryGetValue(key, out var target))
            return form == "eqref" ? "(??)" : "??";

        // Defined, but not something the preview numbers: the slot the editor
        // uses for "no number yet", never a question mark.
        var number = attached.ContainsKey(key) ? $"@{key}[]" : PendingSlot;

        switch (form)
        {
            case "eqref":
                return $"({number})";
            case "pageref":
                return attached.ContainsKey(key) ? $"#(context counter(page).at(<{key}>).first())" : PendingSlot;
            case "nameref":
                return !string.IsNullOrWhiteSpace(target.Caption) ? EscapeTypstInline(target.Caption) : number;
            case "cref":
            case "Cref":
            case "autoref":
                var word = ReferenceWord(form, target.Kind);
                if (word is null) return number;
                // cleveref writes an equation's number in its parentheses; autoref does not.
                return target.Kind == ReferenceKind.Equation && form != "autoref"
                    ? $"{word} ({number})"
                    : $"{word} {number}";
            default:
                return number;
        }
    }

    internal const string PendingSlot = "▯";

    /// <summary>The words pdflatex printed, per command and kind. Kinds that
    /// were not measured get no word rather than a guessed one.</summary>
    private static string? ReferenceWord(string form, ReferenceKind kind) => (form, kind) switch
    {
        ("cref", ReferenceKind.Table) => "table",
        ("cref", ReferenceKind.Equation) => "eq.",
        ("cref", ReferenceKind.Section) => "section",
        ("cref", ReferenceKind.Figure) => "fig.",
        ("cref", ReferenceKind.Theorem) => "theorem",
        ("Cref", ReferenceKind.Table) => "Table",
        ("Cref", ReferenceKind.Equation) => "Equation",
        ("Cref", ReferenceKind.Section) => "Section",
        ("Cref", ReferenceKind.Figure) => "Figure",
        ("Cref", ReferenceKind.Theorem) => "Theorem",
        ("autoref", ReferenceKind.Table) => "Table",
        ("autoref", ReferenceKind.Equation) => "Equation",
        ("autoref", ReferenceKind.Section) => "section",
        ("autoref", ReferenceKind.Figure) => "Figure",
        ("autoref", ReferenceKind.Theorem) => "Theorem",
        _ => null,
    };

    /// <summary>
    /// Map each block id to its effective column count. Layout-dimension
    /// groups override the document-level default. Blocks not in any
    /// layout group are absent from the map (callers fall back to default).
    /// </summary>
    private static Dictionary<Guid, int> BuildBlockColumnMap(
        IReadOnlyList<BlockGroup>? layoutGroups,
        int defaultCols)
    {
        var map = new Dictionary<Guid, int>();
        if (layoutGroups == null) return map;

        foreach (var group in layoutGroups)
        {
            if (group.Dimension != BlockGroupDimensions.Layout) continue;

            int cols = defaultCols;
            if (group.Attributes.RootElement.TryGetProperty("columns", out var colsProp)
                && colsProp.ValueKind == JsonValueKind.Number
                && colsProp.TryGetInt32(out var raw))
            {
                cols = Math.Clamp(raw, 1, 3);
            }

            foreach (var membership in group.Memberships)
            {
                map[membership.BlockId] = cols;
            }
        }

        return map;
    }

    /// <summary>Public test entry — render a single block to its
    /// Typst representation. Used by TypstExportFixtureTests.</summary>
    /// <summary>A block rendered on its own, outside any document build.</summary>
    public string RenderBlockForTest(Block block)
    {
        ClearBuildState();
        return RenderBlock(block);
    }

    private string RenderBlock(Block block)
    {
        try
        {
            var content = block.Content.RootElement;
            return block.Type switch
            {
                "paragraph" => RenderParagraph(content),
                // Its text as a Typst footnote (10 Nov 2026: unknown here, it was dropped with a comment). Automatic
                // PDFs of a document with one go through LaTeX, which places it after the paragraph before it.
                "footnote" => $"#footnote[{RenderParagraph(content)}]",
                "heading" => RenderHeading(content),
                "equation" => RenderEquation(content),
                "figure" => RenderFigure(content),
                "table" => RenderTable(content),
                "code" => RenderCode(content),
                "list" => RenderList(content),
                "blockquote" => RenderBlockquote(content),
                "theorem" => RenderTheorem(content),
                "abstract" => RenderAbstract(content),
                "bibliography" => RenderBibliography(content),
                // Match both the canonical camelCase (BlockTypes constants)
                // and the all-lowercase forms that legacy / imported data
                // stores. Same casing tolerance the LaTeX path applies.
                "tableOfContents" or "tableofcontents" or "toc" => TocTitle.Custom(content) is { } tocTitle ? $"#outline(title: [{FormatInline(tocTitle)}])" : "#outline()",
                "pageBreak" or "pagebreak" or "page_break" => "#pagebreak()",
                "columnBreak" or "columnbreak" or "column_break" => "#colbreak()",
                "embed" => RenderEmbed(content),
                // Typst has no CV layout: these were dropped without a word, so a CV's Typst PDF lost them (#114).
                // Automatic sends a document with CV blocks to LaTeX (ContentRouting); this is Typst asked for by name.
                "personalInfo" or "photo" or "cvSection" or "cvEntry" => LatexOnlyNote(CvBlockNote),
                "callout" => RenderCallout(content),
                "header" => RenderHeading(content),    // alias
                "image" => RenderFigure(content),       // alias
                "quote" => RenderBlockquote(content),   // alias
                "divider" => "#line(length: 100%)",     // alias
                // Title is preamble metadata (BuildTypstDocument emits
                // title/author/date at the top); body contributes nothing.
                "title" => "",
                _ => RenderUnknownBlock(block),
            };
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to render block {BlockId} to Typst", block.Id);
            return $"// Error rendering block: {block.Id}";
        }
    }

    private string RenderUnknownBlock(Block block)
    {
        // Tier 3: every default-case hit becomes a silent_fallback event
        // so we see what real-world content needs the next handler.
        _telemetry.Record(new ImportTelemetryRecord
        {
            EventKind = "silent_fallback",
            Severity = "warn",
            SourceFormat = "typst",
            TokenOrEnv = block.Type,
            BlockKindEmitted = "comment",
            SampleText = $"block.id={block.Id}",
        });
        return $"// [Unsupported block type for Typst export: {block.Type}]";
    }

    // ────────── per-block renderers ──────────

    private static string RenderParagraph(JsonElement content)
    {
        var text = GetText(content);
        return FormatInline(text);
    }

    private static string RenderHeading(JsonElement content)
    {
        var text = GetText(content);
        var level = content.TryGetProperty("level", out var l) && l.ValueKind == JsonValueKind.Number ? l.GetInt32() : 1;
        // Typst heading: '= L1', '== L2', '=== L3', etc. Capped at 6
        // (matches HTML/markdown convention).
        var prefix = new string('=', Math.Clamp(level, 1, 6));
        // Strip baked-in numbering prefix ("1. ", "1.1 ", "I. ", "A. ")
        // — legacy imports stored the section number inside the heading
        // text. With Typst auto-numbering on (and TOC entries deriving
        // from heading text), leaving the prefix in shows the number
        // twice in the rendered PDF.
        var body = FormatInline(StripBakedNumberingPrefix(text));
        // numbered:false is \section* in the LaTeX export: no number there,
        // so none here, now that headings are numbered by default.
        if (content.TryGetProperty("numbered", out var n) && n.ValueKind == JsonValueKind.False)
            return $"#heading(level: {Math.Clamp(level, 1, 6)}, numbering: none)[{body}]";
        return $"{prefix} {body}";
    }

    /// <summary>
    /// Mirror of <c>SectionKeywordRegistry.StripNumberingPrefix</c> from
    /// the import path. Catches "1. ", "1.1 ", "1.1.1 ", "I. ", "II. ",
    /// "A. " — leaves anything not numeric/roman/alpha-prefix alone.
    /// </summary>
    private static string StripBakedNumberingPrefix(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var match = Regex.Match(text, @"^(?:\d+(?:\.\d+)*\.?\s+|[IVXLC]+\.\s+|[A-Z]\.\s+)(.+)$");
        return match.Success ? match.Groups[1].Value : text;
    }

    private static string RenderEquation(JsonElement content)
    {
        // "source" is the current key and "latex" the legacy one — the same
        // order DocxExportService and RenderService coalesce in. This read
        // "latex" only, so an equation saved by today's editor arrived empty
        // and rendered as "$  $": a blank space where the equation belongs,
        // in a document that compiles perfectly (2026-09-10). Typst is the
        // default PDF path, so that was the PDF most documents got.
        // ReadMathSource (6 Nov 2026): the same order, and a matrix or cases stored as the mode keeps its
        // environment instead of printing as bare rows.
        var latex = EquationContent.ReadMathSource(content);
        if (string.IsNullOrEmpty(latex))
            latex = content.TryGetProperty("text", out var t) ? t.GetString() ?? "" : "";

        // The mode the editor saved, read the way the LaTeX export reads it.
        var (mode, numbered) = EquationContent.ReadMode(content);
        // Typst math syntax: '$...$' for inline, '$ ... $' (with spaces)
        // for display. We convert basic LaTeX math to Typst-compatible
        // form here. KaTeX-compatible LaTeX is mostly Typst-compatible
        // for common operators.
        var typstMath = LatexMathToTypst(latex);
        if (mode == "inline") return $"${typstMath}$";
        // Unnumbered (a starred mode, or numbered:false) is equation* / \[ \]
        // in the LaTeX export, so it must not take a number from the
        // document-wide rule.
        if (!numbered)
            return $"#[#set math.equation(numbering: none)\n$ {typstMath} $\n]";
        return $"$ {typstMath} $";
    }

    private static string RenderFigure(JsonElement content)
    {
        var src = content.TryGetProperty("src", out var s) ? s.GetString() ?? "" : "";
        var caption = content.TryGetProperty("caption", out var c) ? c.GetString() ?? "" : "";
        var captionPart = string.IsNullOrEmpty(caption) ? "" : $", caption: [{FormatInline(caption)}]";

        if (TikzFigure.IsTikz(content))
            return RenderTikzFigure(content, captionPart);

        // The accessible build gives each figure its alt text (PDF/UA-1, launch-bot #259): on the image, or on the
        // figure when its body is a drawn box. Empty otherwise, so the normal PDF is unchanged.
        var alt = AltArgument(content, numbered: true);

        // Subfigures are LaTeX's to lay out (Automatic sends them there): with Typst forced, a note in their place,
        // under the figure's own caption. Before, the figure had no src of its own and was dropped whole, caption and
        // all, while Automatic chose Typst for it (the document sweep, A-033, 15 Nov 2026).
        if (HasSubfigures(content))
            return $"#figure([{LatexOnlyNote(SubfiguresNote)}]{alt}{captionPart})";

        // A figure with no image yet keeps its caption, in a placeholder box, as the LaTeX PDF keeps it; it used to
        // become a comment, and the caption was lost (the document sweep, A-035, 15 Nov 2026).
        if (string.IsNullOrEmpty(src))
            return $"#figure({ImagePlaceholder}{alt}{captionPart})";

        // Figures with external / placeholder URLs can't be resolved
        // inside Typst's sandboxed file system at compile time. Render
        // a drawn placeholder rect instead so the rest of the document
        // still compiles via the fast preview path. The LaTeX export
        // path resolves the real asset on the export path.
        // A staged local copy wins: it is the only thing Typst can actually
        // open, and the caller has already checked it belongs to this document.
        if (LocalImagePaths is not null && LocalImagePaths.TryGetValue(src, out var localPath))
        {
            return $"#figure(image({QuoteTypst(localPath)}{alt}){captionPart})";
        }

        if (IsUnresolvableFigureSrc(src))
        {
            // Typst rect with fill+stroke; placed inside #figure so
            // captions still render via the standard caption slot.
            return $"#figure({ImagePlaceholder}{alt}{captionPart})";
        }

        return $"#figure(image({QuoteTypst(src)}{alt}){captionPart})";
    }

    /// <summary>
    /// A TikZ figure: the SVG the server drew for it (staged by the caller), as a figure with its
    /// caption, or the bare drawing for a picture that had no figure. One that does not draw is a
    /// visible box saying why, so the rest of the document still previews.
    /// </summary>
    private static string RenderTikzFigure(JsonElement content, string captionPart)
    {
        var source = TikzFigure.Source(content);
        var floating = TikzFigure.IsFloating(content);
        TikzStaged? staged = null;
        TikzFigures?.TryGetValue(source, out staged);
        // Alt text in the accessible build (#259); a picture outside a figure takes no figure number.
        var alt = AltArgument(content, numbered: floating);

        string drawing;
        if (staged?.Path is { } path)
        {
            drawing = $"image({QuoteTypst(path)}{alt})";
            if (!floating) return $"#{drawing}";
        }
        else
        {
            var message = staged?.Error is { } err
                ? "This TikZ figure doesn't compile: " + err
                : "TikZ figure (drawn in the LaTeX PDF)";
            drawing = "rect(width: 80%, inset: 1em, fill: rgb(\"#fef2f2\"), stroke: rgb(\"#fca5a5\"), radius: 4pt)"
                + $"[#text(size: 0.85em, fill: rgb(\"#991b1b\"))[#{QuoteTypst(message)}]]";
            if (!floating) return $"#align(center)[#{drawing}]";
            // A drawn box as the figure's body: the alt text goes on the figure.
            return $"#figure({drawing}{alt}{captionPart})";
        }
        return $"#figure({drawing}{captionPart})";
    }

    private static string RenderTable(JsonElement content)
    {
        if (!content.TryGetProperty("rows", out var rowsEl) || rowsEl.ValueKind != JsonValueKind.Array)
            return "// [Empty table]";

        var rows = rowsEl.EnumerateArray().ToList();
        if (rows.Count == 0) return "// [Empty table]";

        // The editor stores a header row separately, in `headers`; the LaTeX
        // export draws it as the bold first row and takes the column count
        // from it. This path used to ignore it, so the preview lost the header.
        var headers = content.TryGetProperty("headers", out var h) && h.ValueKind == JsonValueKind.Array
            ? h.EnumerateArray().ToList()
            : [];
        int colCount = headers.Count > 0
            ? headers.Count
            : rows[0].ValueKind == JsonValueKind.Array ? Math.Max(1, rows[0].GetArrayLength()) : 1;

        // Span origins and the cells they absorb, as LaTeXExportService builds
        // them for \multicolumn / \multirow. The editor keeps full-width rows,
        // so an absorbed cell is still in the grid; Typst places a spanned cell
        // itself and must not be handed the absorbed ones too.
        var covered = new HashSet<(int, int)>();
        for (int r = 0; r < rows.Count; r++)
        {
            if (rows[r].ValueKind != JsonValueKind.Array) continue;
            var cells = rows[r].EnumerateArray().ToList();
            for (int c = 0; c < cells.Count; c++)
            {
                var (cs, rs) = TableCellSpan(cells[c]);
                for (int rr = r; rr < r + rs; rr++)
                    for (int cc = c; cc < c + cs; cc++)
                        if (rr != r || cc != c) covered.Add((rr, cc));
            }
        }

        // The table's own meaning (2g), as the LaTeX exporters read it: the unit in the header,
        // the best value in bold, and a decimal column right-aligned — Typst has no siunitx, so
        // right alignment is the nearest it gets to lining up the decimal points.
        var plan = TableColumnFormat.Plan(content, colCount, headers.Count > 0);
        // The rest of 2g (TableLayout): a group header row, note marks with the notes under the
        // table, a rule before each row group, and a long table that breaks across pages.
        var layout = TableLayout.Read(content, colCount, headers.Count > 0);
        string Note(int r, int c) => layout.MarkAt(r, c) is { } m ? $"#super[{m}]" : "";

        var sb = new StringBuilder();
        sb.AppendLine($"#table(");
        sb.AppendLine($"  columns: {colCount},");
        // Always written (launch-bot #71, 13 Nov 2026): a captioned table sits in a figure, and Typst centres
        // a figure's body, so cells with no alignment of their own came out centred, Left or not. Auto and
        // Left are left, as the LaTeX export's l columns are.
        sb.AppendLine($"  align: ({string.Join(", ", Enumerable.Range(0, colCount).Select(c => TypstAlign(content, plan, c)))}),");

        if (headers.Count > 0)
        {
            var headerCells = headers.Select((x, i) => (Text: plan.HeaderText(i, TableCellText(x)), Note: Note(-1, i)))
                .Select(x => x.Text.Length == 0 ? "[]" : $"[#strong[{FormatInline(x.Text)}]{x.Note}]");
            // A group header: a row of spanning cells above the header, a short rule under each.
            var groupRow = "";
            if (layout.Groups.Count > 0)
            {
                var g = new List<string>();
                var col = 0;
                foreach (var grp in layout.Groups)
                {
                    for (; col < grp.Start; col++) g.Add("[]");
                    g.Add($"table.cell(colspan: {grp.Span})[#strong[{FormatInline(grp.Label)}]]");
                    col += grp.Span;
                }
                for (; col < colCount; col++) g.Add("[]");
                var rules = layout.Groups.Select(grp => $"table.hline(start: {grp.Start}, end: {grp.Start + grp.Span}, stroke: 0.5pt)");
                groupRow = string.Join(", ", g) + ", " + string.Join(", ", rules) + ", ";
            }
            sb.AppendLine($"  table.header({groupRow}{string.Join(", ", headerCells)}),");
        }

        // Imported tables mark their first row as the header instead (hasHeader),
        // with no `headers` array; that first row keeps its old treatment.
        var firstRowIsHeader = headers.Count == 0
            && content.TryGetProperty("hasHeader", out var hh) && hh.ValueKind == JsonValueKind.True;

        var bodyIndex = 0;
        for (int r = 0; r < rows.Count; r++)
        {
            if (rows[r].ValueKind != JsonValueKind.Array) continue;
            var bi = bodyIndex++;
            // A row group starts here: a rule above it.
            if (layout.StartsGroup(bi)) sb.AppendLine("  table.hline(stroke: 0.5pt),");
            var cells = rows[r].EnumerateArray().ToList();
            var toks = new List<string>();
            // Every grid column once, as LaTeX does: a short row is padded, or
            // Typst would pull the next row's cells up into it.
            for (int c = 0; c < colCount; c++)
            {
                if (covered.Contains((r, c))) continue;
                var cell = c < cells.Count ? cells[c] : default;
                var text = plan.BodyText(c, cell.ValueKind == JsonValueKind.Undefined ? "" : TableCellText(cell));
                var (cs, rs) = cell.ValueKind == JsonValueKind.Undefined ? (1, 1) : TableCellSpan(cell);
                var body = plan.IsBest(c, text) ? $"[#strong[{FormatInline(text)}]{Note(bi, c)}]" : $"[{FormatInline(text)}{Note(bi, c)}]";
                toks.Add(cs > 1 || rs > 1
                    ? $"table.cell({SpanArgs(Math.Min(cs, colCount - c), Math.Min(rs, rows.Count - r))}){body}"
                    : body);
            }
            var line = string.Join(", ", toks);
            sb.AppendLine(firstRowIsHeader && r == 0 ? $"  table.header({line})," : $"  {line},");
        }
        sb.Append(")");

        // Notes print under the table, smaller, each after its mark.
        var notes = layout.HasNotes
            ? "\n#block(above: 0.6em)[#set text(size: 0.85em)\n"
              + string.Join(" \\\n", layout.Notes.Select(n => $"#super[{n.Mark}] {FormatInline(n.Text)}")) + "]"
            : "";
        // A long table breaks across pages; its header repeats (table.header does by default).
        // A figure does not break unless told to.
        string Long(string table) => layout.IsLong
            ? $"#[\n#show figure: set block(breakable: true)\n{table}\n]"
            : table;
        // The label follows the figure itself, wherever the notes and the scope put it.
        var slot = layout.HasNotes || layout.IsLong ? LabelSlot : "";

        // A captioned table is a numbered float in the LaTeX export
        // (\begin{table} … \caption), so here it is a figure: numbered
        // "Table 1", caption on top, and something a reference can point at.
        // Uncaptioned tables are not numbered by LaTeX, and are not here.
        var caption = content.TryGetProperty("caption", out var cap) && cap.ValueKind == JsonValueKind.String
            ? cap.GetString() ?? "" : "";
        if (!string.IsNullOrWhiteSpace(caption))
            // Inside figure( … ) Typst is in code mode, where the table is
            // written without its leading '#'.
            return Long($"#figure(\n{sb.ToString().TrimStart('#')},\n  caption: [{FormatInline(caption)}],\n){slot}") + notes;
        return sb.ToString() + notes;
    }

    /// <summary>A column's Typst alignment: decimal columns right, the rest as stored.</summary>
    private static string TypstAlign(JsonElement content, TableColumnFormat.TablePlan plan, int c)
    {
        if (plan.IsDecimal(c)) return "right";
        var raw = content.TryGetProperty("columnAlign", out var a) && a.ValueKind == JsonValueKind.Array
            && c < a.GetArrayLength() && a[c].ValueKind == JsonValueKind.String
            ? (a[c].GetString() ?? "").Trim().ToLowerInvariant()
            : "";
        return raw switch { "c" or "center" => "center", "r" or "right" => "right", _ => "left" };
    }

    private static string SpanArgs(int colspan, int rowspan) =>
        string.Join(", ", new[]
        {
            colspan > 1 ? $"colspan: {colspan}" : null,
            rowspan > 1 ? $"rowspan: {rowspan}" : null,
        }.Where(a => a is not null));

    /// <summary>
    /// A table cell is a plain string or an object <c>{content|text, colspan,
    /// rowspan}</c> — read exactly as <c>LaTeXExportService.TableCellText</c>
    /// reads it. The object used to be printed whole, as JSON, in the preview.
    /// </summary>
    internal static string TableCellText(JsonElement cell)
    {
        if (cell.ValueKind == JsonValueKind.String) return cell.GetString() ?? "";
        if (cell.ValueKind == JsonValueKind.Object)
        {
            if (cell.TryGetProperty("content", out var ct) && ct.ValueKind == JsonValueKind.String) return ct.GetString() ?? "";
            if (cell.TryGetProperty("text", out var tx) && tx.ValueKind == JsonValueKind.String) return tx.GetString() ?? "";
        }
        return "";
    }

    private static (int Colspan, int Rowspan) TableCellSpan(JsonElement cell)
    {
        if (cell.ValueKind != JsonValueKind.Object) return (1, 1);
        int cs = cell.TryGetProperty("colspan", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : 1;
        int rs = cell.TryGetProperty("rowspan", out var r) && r.ValueKind == JsonValueKind.Number ? r.GetInt32() : 1;
        return (Math.Max(1, cs), Math.Max(1, rs));
    }

    private static string RenderCode(JsonElement content)
    {
        var code = content.TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";
        var lang = content.TryGetProperty("language", out var l) ? l.GetString() ?? "" : "";
        // Typst raw block: ```lang\ncode\n```
        var fence = "```";
        return $"{fence}{lang}\n{code}\n{fence}";
    }

    private static string RenderList(JsonElement content)
    {
        if (!content.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
            return "// [Empty list]";

        // Spacing applies to every list kind. Typst's tight: true on
        // list/enum/terms removes inter-item paragraph spacing — closest
        // analog to enumitem's noitemsep/nosep.
        var tight = ResolveTight(content);

        // `kind` (Phase 2) takes precedence; description lists use
        // Typst's native term-list syntax `/ term: description`.
        var kind = ResolveKind(content);
        if (kind == "description")
        {
            var dsb = new StringBuilder();
            if (tight)
            {
                dsb.AppendLine("#[");
                dsb.AppendLine("  #set terms(tight: true)");
                AppendDescriptionItems(items, depth: 1, dsb);
                dsb.AppendLine("]");
            }
            else
            {
                AppendDescriptionItems(items, depth: 0, dsb);
            }
            return dsb.ToString().TrimEnd();
        }

        var ordered = ResolveOrdered(content);
        var sb = new StringBuilder();

        // labelFormat + start are ordered-only. Map to Typst's
        // `#set enum(numbering: "...", start: N)`. We scope the rule
        // inside a content block `#[ ... ]` so it only affects this
        // list, mirroring how the LaTeX path scopes via enumitem options.
        var numberingPattern = ordered ? MapLabelFormatToTypstNumbering(content) : null;
        var startNum = ordered ? ResolveStart(content) : 1;
        var needsWrap = numberingPattern != null || startNum != 1 || tight;

        if (needsWrap)
        {
            sb.AppendLine("#[");
            var setArgs = new List<string>();
            if (numberingPattern != null) setArgs.Add($"numbering: \"{numberingPattern}\"");
            if (startNum != 1) setArgs.Add($"start: {startNum}");
            if (tight) setArgs.Add("tight: true");
            // For unordered lists we configure `list`; for ordered we
            // configure `enum`. Both rules are scoped inside the `#[ ]`.
            var setTarget = ordered ? "enum" : "list";
            sb.AppendLine($"  #set {setTarget}({string.Join(", ", setArgs)})");
            AppendListItems(items, ordered, depth: 1, sb);
            sb.AppendLine("]");
        }
        else
        {
            AppendListItems(items, ordered, depth: 0, sb);
        }

        return sb.ToString().TrimEnd();
    }

    private static bool ResolveTight(JsonElement content)
    {
        if (!content.TryGetProperty("spacing", out var sp) || sp.ValueKind != JsonValueKind.String) return false;
        var v = sp.GetString();
        return v == "tight" || v == "compact";
    }

    private static string? ResolveKind(JsonElement content)
    {
        if (content.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String)
            return k.GetString();
        return null;
    }

    /// <summary>
    /// Description-list (term-list) emitter. Each item becomes a
    /// `/ term: description` line, which is Typst's native syntax for
    /// a definition list. Nested children inherit description kind.
    /// </summary>
    private static void AppendDescriptionItems(JsonElement items, int depth, StringBuilder sb)
    {
        if (items.ValueKind != JsonValueKind.Array) return;
        var indent = new string(' ', depth * 2);
        foreach (var item in items.EnumerateArray())
        {
            string term = "";
            string description = "";
            JsonElement? children = null;
            if (item.ValueKind == JsonValueKind.String)
            {
                term = item.GetString() ?? "";
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                if (item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                    term = t.GetString() ?? "";
                if (item.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String)
                    description = d.GetString() ?? "";
                if (item.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0)
                    children = ch;
            }
            sb.AppendLine($"{indent}/ {FormatInline(term)}: {FormatInline(description)}");
            if (children.HasValue)
                AppendDescriptionItems(children.Value, depth + 1, sb);
        }
    }

    private static string? MapLabelFormatToTypstNumbering(JsonElement content)
    {
        if (!content.TryGetProperty("labelFormat", out var lf) || lf.ValueKind != JsonValueKind.String)
            return null;
        // Match the LaTeX path's `(\alph*)` style so the same doc looks
        // the same in PDF (LaTeX) and Typst.
        return lf.GetString() switch
        {
            "alpha" => "(a)",
            "Alpha" => "(A)",
            "roman" => "(i)",
            "Roman" => "(I)",
            _ => null, // "number" → Typst default ("1.")
        };
    }

    private static int ResolveStart(JsonElement content)
    {
        if (content.TryGetProperty("start", out var s) && s.TryGetInt32(out var n) && n >= 1)
            return n;
        return 1;
    }

    /// <summary>
    /// Walks the items array recursively. Each level adds two spaces of
    /// indentation — Typst's native syntax for nested lists. Item shape
    /// matches what the editor's RenderService.RenderListItemToHtml
    /// already accepts: string OR { text|richText, children?: [...] }.
    /// </summary>
    private static void AppendListItems(JsonElement items, bool ordered, int depth, StringBuilder sb)
    {
        if (items.ValueKind != JsonValueKind.Array) return;
        var marker = ordered ? "+" : "-";
        var indent = new string(' ', depth * 2);
        foreach (var item in items.EnumerateArray())
        {
            string text;
            JsonElement? children = null;
            if (item.ValueKind == JsonValueKind.String)
            {
                text = item.GetString() ?? "";
            }
            else if (item.ValueKind == JsonValueKind.Object)
            {
                if (item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                {
                    text = t.GetString() ?? "";
                }
                else if (item.TryGetProperty("richText", out var rt) && rt.ValueKind == JsonValueKind.Array)
                {
                    var rsb = new StringBuilder();
                    foreach (var span in rt.EnumerateArray())
                    {
                        if (span.TryGetProperty("text", out var st) && st.ValueKind == JsonValueKind.String)
                            rsb.Append(st.GetString());
                    }
                    text = rsb.ToString();
                }
                else
                {
                    text = "";
                }
                if (item.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0)
                    children = ch;
            }
            else
            {
                text = item.ToString();
            }

            sb.AppendLine($"{indent}{marker} {FormatInline(text)}");
            if (children.HasValue)
            {
                // Nested list inherits parent's ordered/unordered. The
                // editor model doesn't currently let users mix ordered
                // and unordered within the same tree, mirroring the
                // HTML renderer's inheritance.
                AppendListItems(children.Value, ordered, depth + 1, sb);
            }
        }
    }

    private static bool ResolveOrdered(JsonElement content)
    {
        if (content.TryGetProperty("listType", out var lt) && lt.ValueKind == JsonValueKind.String)
            return lt.GetString() == "ordered";
        if (content.TryGetProperty("ordered", out var o) && o.ValueKind == JsonValueKind.True)
            return true;
        return false;
    }

    private static string RenderCallout(JsonElement content)
    {
        // Mirror of the LaTeX RenderCalloutToLatex tcolorbox output —
        // Typst's #block(fill: ..., stroke: ...) is the closest visual
        // equivalent. Free-form `color` attr overrides the variant
        // default. We tint with `.lighten(85%)` for the background and
        // use the raw color for the left stroke.
        var variant = content.TryGetProperty("variant", out var v) ? v.GetString() ?? "note" : "note";
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var text = GetText(content);
        var rawColor = content.TryGetProperty("color", out var c) ? c.GetString() ?? "" : "";
        // Color resolution: free-form name → Typst rgb hex; empty falls
        // back to the variant's default (note=blue, tip=green, …).
        var typstColor = !string.IsNullOrEmpty(rawColor)
            ? MapColorToTypst(rawColor)
            : variant switch
            {
                "tip" => "rgb(\"#16a34a\")",
                "warning" => "rgb(\"#d97706\")",
                "important" => "rgb(\"#dc2626\")",
                "example" => "rgb(\"#9333ea\")",
                _ => "rgb(\"#2563eb\")",
            };
        var displayTitle = !string.IsNullOrEmpty(title) ? title : char.ToUpper(variant[0]) + variant[1..];
        var titleQ = QuoteTypst(displayTitle);
        var body = FormatInline(text);
        return $"#block(stroke: (left: 3pt + {typstColor}), inset: (left: 12pt, y: 8pt), spacing: 0.8em)[*{titleQ}* \\\n{body}]";
    }

    private static string RenderBlockquote(JsonElement content)
    {
        var text = GetText(content);
        var variant = content.TryGetProperty("variant", out var v) ? v.GetString() ?? "simple" : "simple";
        var attribution = content.TryGetProperty("attribution", out var a) ? a.GetString() ?? "" : "";

        // Typst's #quote() takes an optional `attribution` parameter that
        // shows beneath the block — perfect mirror for the LaTeX
        // `\epigraph{text}{source}` form. Verse keeps the line-break
        // semantics via `#linebreak()` between lines.
        switch (variant)
        {
            case "epigraph":
            {
                var escapedAttr = QuoteTypst(attribution);
                return $"#quote(block: true, attribution: {escapedAttr})[{FormatInline(text)}]";
            }
            case "verse":
            {
                var lines = (text ?? "").Split('\n');
                var body = string.Join(" #linebreak() ", lines.Select(FormatInline));
                return $"#block(spacing: 0.6em)[{body}]";
            }
            default:
                return $"#quote(block: true)[{FormatInline(text)}]";
        }
    }

    private static string RenderTheorem(JsonElement content)
    {
        var kind = content.TryGetProperty("kind", out var k) ? k.GetString() ?? "theorem" : "theorem";
        var title = content.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
        var text = GetText(content);
        var titlePart = string.IsNullOrEmpty(title) ? "" : $" ({EscapeTypstInline(title)})";
        // Typst doesn't have a built-in theorem env; we emit a styled
        // block with the kind as a label. Users can re-skin via #show.
        return $"#block(stroke: 1pt, inset: 8pt, radius: 4pt)[*{Capitalize(kind)}{titlePart}.* {FormatInline(text)}]";
    }

    private static string RenderAbstract(JsonElement content)
    {
        var text = GetText(content);
        // Abstract is rendered as a styled block before main body.
        return $"#block(width: 80%, inset: (x: 1em))[*Abstract.* #emph[{FormatInline(text)}]]";
    }

    private static string RenderBibliography(JsonElement content)
    {
        // Typst-native bibliography expects a .bib file path. The
        // export wrapper resolves entries to references.bib at the
        // document level, mirroring how LaTeX export does it.
        // Only when there is a file to point at. This was emitted
        // unconditionally, so a document holding a bibliography block but no
        // entries — a section the author added and has not filled yet —
        // compiled to "file not found (searched at …/references.bib)" and
        // fell back to pdflatex (2026-09-10). An empty References section is
        // an ordinary state and must not cost the document its fast path.
        return HasBibliographyEntries
            ? "#bibliography(\"references.bib\")"
            : "";
    }

    private static string RenderEmbed(JsonElement content)
    {
        // Embed blocks are escape-hatch raw content. For Typst output
        // we wrap in a comment-flagged raw block so it's visible but
        // doesn't break the parse.
        // The fields the LaTeX export reads ("code", then "latex") first: this read only "source" and "text",
        // so an embed written in the editor or by an app printed as an empty box (14 Nov 2026). Automatic PDFs
        // of a document with raw LaTeX go through LaTeX (ContentRouting); this is Typst asked for by name.
        var raw = "";
        foreach (var key in new[] { "code", "latex", "source", "text" })
            if (content.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrEmpty(v.GetString()))
            {
                raw = v.GetString()!;
                break;
            }
        // Typst can't print LaTeX: the raw source printed as text in a Typst preview (the launch bot's #113, 15 Nov
        // 2026). Raw LaTeX becomes a short note in its place; an embed that says it's Typst is written as is.
        if (content.TryGetProperty("engine", out var engine) && engine.ValueKind == JsonValueKind.String
            && string.Equals(engine.GetString(), "typst", StringComparison.OrdinalIgnoreCase))
            return raw;
        return string.IsNullOrWhiteSpace(raw) ? "" : LatexOnlyNote(RawLatexNote);
    }

    /// <summary>The note a raw-LaTeX block prints as in a Typst PDF (#113).</summary>
    internal const string RawLatexNote = "This block is raw LaTeX: it prints when the PDF is made with LaTeX.";

    /// <summary>The note a CV block prints as in a Typst PDF: Typst has no CV layout (#114).</summary>
    internal const string CvBlockNote = "This CV block prints when the PDF is made with LaTeX.";

    /// <summary>The note subfigures print as in a Typst PDF: the Typst writer has no subfigure layout.</summary>
    internal const string SubfiguresNote = "These subfigures print when the PDF is made with LaTeX.";

    /// <summary>The grey box a figure prints as when Typst has no image for it (none chosen, or one it can't open).</summary>
    internal const string ImagePlaceholder =
        "rect(width: 80%, height: 4cm, fill: rgb(\"#f3f4f6\"), stroke: rgb(\"#d1d5db\"), inset: 1em, radius: 4pt)[#align(center + horizon)[#text(fill: rgb(\"#9ca3af\"))[Image placeholder]]]";

    /// <summary>True when a figure block holds subfigures (a non-empty "subfigures" array).</summary>
    internal static bool HasSubfigures(JsonElement content) =>
        content.ValueKind == JsonValueKind.Object && content.TryGetProperty("subfigures", out var s)
        && s.ValueKind == JsonValueKind.Array && s.GetArrayLength() > 0;

    /// <summary>A small grey box saying a block prints only with LaTeX.</summary>
    internal static string LatexOnlyNote(string note) =>
        "#block(width: 100%, inset: 8pt, radius: 3pt, stroke: 0.5pt + luma(180), fill: luma(246))" +
        $"[#text(size: 9pt, fill: luma(80))[{note.Replace("\\", "\\\\").Replace("[", "\\[").Replace("]", "\\]").Replace("#", "\\#")}]]";

    // ────────── helpers ──────────

    private static string GetText(JsonElement content)
    {
        if (content.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
            return t.GetString() ?? "";
        if (content.TryGetProperty("html", out var h) && h.ValueKind == JsonValueKind.String)
            return StripHtmlTags(h.GetString() ?? "");
        return "";
    }

    /// <summary>
    /// Markdown-style inline formatting → Typst inline syntax.
    /// Uses placeholder pattern (same as LaTeXExportService) so emitted
    /// Typst syntax can't be re-matched by later regex passes — e.g.
    /// without placeholders, bold `**X**` → `*X*` would then be matched
    /// by the italic regex `\*([^*]+)\*` and become `_X_`.
    /// </summary>
    private static string FormatInline(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";

        var placeholders = new List<string>();
        string Ph(string typst)
        {
            var idx = placeholders.Count;
            placeholders.Add(typst);
            return $" PH{idx} ";
        }

        var s = text;

        // References become markers, resolved once the whole document is
        // rendered (ResolveReferences): whether \cref{tab:x} can print
        // "table 1" depends on a table this paragraph cannot see. First, so no
        // later rule — italics on an underscore, escaping — reaches the key.
        s = Regex.Replace(s, @"\\(ref|eqref|cref|Cref|autoref|pageref|nameref)\{([^}]+)\}",
            m => Ph($"{RefOpen}{m.Groups[1].Value}{RefSep}{m.Groups[2].Value}{RefClose}"));
        s = Regex.Replace(s, @"@ref\{([^}]+)\}", m => Ph($"{RefOpen}ref{RefSep}{m.Groups[1].Value}{RefClose}"));

        // 0. Bare LaTeX date/author tokens in body text (Sample Report:
        //    "Date: \today"). Typst has no \today — expand to a calendar
        //    date; body `\date{…}` (preamble cmd misused mid-paragraph)
        //    rewritten the same way; \and → comma.
        var todayStr = DateTime.UtcNow.ToString("MMMM d, yyyy",
            System.Globalization.CultureInfo.InvariantCulture);
        s = Regex.Replace(s, @"\\date\{\\today\}", _ => Ph(todayStr));
        s = Regex.Replace(s, @"\\date\{([^}]*)\}", m =>
        {
            var inner = (m.Groups[1].Value ?? "").Trim();
            return Ph(string.IsNullOrEmpty(inner) || inner == @"\today" ? todayStr : inner);
        });
        s = Regex.Replace(s, @"\\today\b", _ => Ph(todayStr));
        s = Regex.Replace(s, @"\s*\\and\s*", _ => Ph(", "));

        // 1a. Display math $$x^2$$ — convert to Typst's `$ X $` form
        //     (Typst doesn't have a separate display-math syntax;
        //     spaces inside $...$ enable display layout). MUST run
        //     before the single-$ rule so the outer pair isn't read
        //     as two adjacent inline spans.
        s = Regex.Replace(s, @"\$\$([^$]+)\$\$", m => Ph($"$ {LatexMathToTypst(m.Groups[1].Value)} $"));

        // 1b. Inline math $x^2$ — Typst uses same $...$ syntax, BUT
        //     LaTeX math commands ($\mathbb{R}$, $\int$ etc.) need
        //     translation. Otherwise an inline math literal inside a
        //     paragraph/theorem/abstract breaks the whole-document
        //     Typst compile and forces a silent_fallback to pdflatex.
        s = Regex.Replace(s, @"\$([^$]+)\$", m => Ph($"${LatexMathToTypst(m.Groups[1].Value)}$"));

        // 1c. Comment marker `[%…%]` — the editor's "comment out" toggle
        //     serialises to this shape (paired with the LaTeX `\iffalse`
        //     conversion in RenderService.ProcessLatexText). Typst hides
        //     content from output via `#if false [ ... ]` — works inline
        //     AND block, no package needed. Placeholder-protect so the
        //     escape pass below doesn't backslash the brackets.
        s = Regex.Replace(s, @"\[%([\s\S]+?)%\]",
            m => Ph($"#if false [{EscapeTypstInline(m.Groups[1].Value)}]"));

        // 1d. Smallcaps `^^…^^`, subscript `%%…%%`, superscript `^…^` —
        //     match the LML markers the editor serialises. Smallcaps
        //     MUST run before single-caret sup so `^^X^^` isn't grabbed
        //     by the sup regex.
        s = Regex.Replace(s, @"\^\^([^^]+)\^\^",
            m => Ph($"#smallcaps[{EscapeTypstInline(m.Groups[1].Value)}]"));
        s = Regex.Replace(s, @"%%([^%]+)%%",
            m => Ph($"#sub[{EscapeTypstInline(m.Groups[1].Value)}]"));
        s = Regex.Replace(s, @"(?<!\^)\^([^^\s\\]+)\^(?!\^)",
            m => Ph($"#super[{EscapeTypstInline(m.Groups[1].Value)}]"));

        // 1e. LaTeX inline-styling commands the editor serialises directly
        //     (font size group, color, highlight). These came from the
        //     2026-05-13 ribbon work — TipTap marks for textColor /
        //     fontSize / colored highlight serialise to LaTeX commands
        //     (no markdown equivalent). The LaTeX preview already
        //     understands them via ProcessLatexText; Typst needs its own
        //     translation so the live PDF preview shows the same styling
        //     as the source pane.
        //
        //     Color name maps below are the same 24-color palette the
        //     ribbon picker exposes, mirrored to Typst's named colors
        //     where they exist + RGB hex elsewhere. Unknown names pass
        //     through to Typst as-is (most CSS color names work).
        s = Regex.Replace(s, @"\\textcolor\{([^{}]+)\}\{([^{}]+)\}",
            m =>
            {
                var color = MapColorToTypst(m.Groups[1].Value);
                var content = EscapeTypstInline(m.Groups[2].Value);
                return Ph($"#text(fill: {color})[{content}]");
            });
        // `\hl{text}` / `\hl[color]{text}` — soul package highlight on
        // the LaTeX side, Typst's #highlight on this side. Default yellow
        // when no color provided.
        s = Regex.Replace(s, @"\\hl(?:\[([^\]]+)\])?\{([^{}]+)\}",
            m =>
            {
                var raw = m.Groups[1].Success ? m.Groups[1].Value : "yellow";
                var color = MapHighlightColorToTypst(raw);
                var content = EscapeTypstInline(m.Groups[2].Value);
                return Ph($"#highlight(fill: {color})[{content}]");
            });
        // `{\large text}` / `{\Large text}` group form — LaTeX size
        // switches the local group's font size. Map the canonical 10
        // size names to Typst em scales matching ProcessLatexText's
        // SIZE_EM table in render-markers.ts.
        s = Regex.Replace(s,
            @"\{\\(tiny|scriptsize|footnotesize|small|normalsize|large|Large|LARGE|huge|Huge)\s+([^{}]+)\}",
            m =>
            {
                var em = MapLatexSizeToEm(m.Groups[1].Value);
                var content = EscapeTypstInline(m.Groups[2].Value);
                return Ph($"#text(size: {em}em)[{content}]");
            });

        // TeX's quotes before inline code: ``goes down'' (or closed by a straight ") printed as code in the Typst PDF
        // (launch-bot #165, 18 Nov 2026; the export builds Typst here, not in TypstRenderService). Maths is already a
        // placeholder, so f'' stays a prime.
        s = s.Replace("``", "\u201C").Replace("''", "\u201D");
        s = Regex.Replace(s, "\u201C([^\u201C\u201D\"\n]*)\"", "\u201C$1\u201D");

        // 2. Inline code `text` — same backtick syntax in Typst.
        s = Regex.Replace(s, @"`([^`]+)`", m => Ph($"`{m.Groups[1].Value}`"));

        // 2.5. LaTeX literal pass — first-N high-frequency commands the
        //      parser passes through unchanged from imported documents
        //      (CV, journal article paste, etc.). Driven by post-launch
        //      silent_fallback telemetry: top gap was \\noindent /
        //      \\hfill / \\\\ pass-through hitting Typst's parser.
        //      Strategy: rewrite into the markdown / Typst surface that
        //      later steps already understand, so each command needs
        //      one regex and no extra placeholder bookkeeping.
        s = TranslateLatexLiterals(s, Ph);

        // 3. Bold **text** → Typst *text*. Captured content is escaped
        //    so dollar/hashtag/etc. inside don't break parse.
        s = Regex.Replace(s, @"\*\*([^*]+)\*\*", m => Ph($"*{EscapeTypstInline(m.Groups[1].Value)}*"));

        // 4. Italic *text* → Typst _text_ (Typst convention is underscore).
        s = Regex.Replace(s, @"(?<!\*)\*([^*]+)\*(?!\*)", m => Ph($"_{EscapeTypstInline(m.Groups[1].Value)}_"));

        // 5. Italic _text_ stays as-is (already Typst italic).
        s = Regex.Replace(s, @"(?<![A-Za-z0-9_])_([^_\s][^_]*?[^_\s]|[^_\s])_(?![A-Za-z0-9_])",
            m => Ph($"_{EscapeTypstInline(m.Groups[1].Value)}_"));

        // 6. Citations — Typst uses @key. (References were taken at the top.)
        s = Regex.Replace(s, @"\\cite\{([^}]+)\}", m => Ph($"@{m.Groups[1].Value}"));
        s = Regex.Replace(s, @"@cite\{([^}]+)\}", m => Ph($"@{m.Groups[1].Value}"));

        // 7. URLs + links.
        s = Regex.Replace(s, @"\\url\{([^}]+)\}", m => Ph($"#link({QuoteTypst(m.Groups[1].Value)})"));
        // Two-arg \href{url}{text} first, then single-arg \href{url} as a
        // bare link (covers users who typed only the URL).
        s = Regex.Replace(s, @"\\href\{([^}]+)\}\{([^}]+)\}",
            m => Ph($"#link({QuoteTypst(m.Groups[1].Value)})[{EscapeTypstInline(m.Groups[2].Value)}]"));
        s = Regex.Replace(s, @"\\href\{([^}]+)\}", m => Ph($"#link({QuoteTypst(m.Groups[1].Value)})"));

        // 7.5. \footnote{X} — Typst uses #footnote[X]
        s = Regex.Replace(s, @"\\footnote\{([^}]+)\}",
            m => Ph($"#footnote[{EscapeTypstInline(m.Groups[1].Value)}]"));

        // 7.6. \label{X} — Typst uses <X> after the heading/element.
        // For inline contexts we drop the label (Typst's label semantics
        // attach to preceding content; mid-paragraph labels rarely make
        // semantic sense). Keeps the source compiling.
        s = Regex.Replace(s, @"\\label\{([^}]+)\}", m => Ph($"<{m.Groups[1].Value}>"));

        // 8. Escape remaining plain text (everything not in placeholders).
        s = EscapeTypstInline(s);

        // 9. Restore placeholders.
        for (int i = placeholders.Count - 1; i >= 0; i--)
        {
            s = s.Replace($" PH{i} ", placeholders[i]);
        }

        return s;
    }

    /// <summary>Best-effort LaTeX math → Typst math conversion. Most
    /// KaTeX-compatible LaTeX works in Typst's math mode unchanged;
    /// this just rewrites the most common divergences.</summary>
    /// <summary>
    /// LaTeX maths → Typst maths.
    ///
    /// <para>Sixteen ordered regex rewrites used to live here, and whatever
    /// none of them matched was passed through — so Typst read the backslash
    /// as its own escape and <c>\nabla</c> arrived as the variable
    /// <c>abla</c>. Worse, an expression the rules emptied out produced
    /// <c>$  $</c>: a document that compiles perfectly with a blank space
    /// where the mathematics was.</para>
    ///
    /// <para>The work now sits in <see cref="LatexToTypst"/> — a scanner, with
    /// its substitutions held as data in <see cref="LatexToTypstSymbols"/> —
    /// and anything it cannot express is reported rather than dropped.</para>
    /// </summary>
    private static string LatexMathToTypst(string latex)
    {
        // Every formula the build writes passes here: the accessible PDF goes to LaTeX when there is one (#259).
        EmittedMath = true;
        if (DocumentMacros is { Count: > 0 } macros) latex = Lilia.Core.Capabilities.MacroExpander.Expand(latex, macros).Source;
        return LatexToTypst.Convert(latex);
    }

    /// <summary>
    /// Separate adjacent single-letter variables so Typst reads them as a
    /// product rather than as one identifier.
    /// </summary>
    /// <remarks>
    /// <para>LaTeX and Typst disagree about what <c>mc</c> means. In LaTeX it is
    /// m times c; in Typst it is an identifier named "mc", and since no such
    /// variable exists the compile fails with <c>unknown variable: mc</c>.</para>
    ///
    /// <para>This was not a theoretical gap. Of the 34 <c>typst-compile-failed</c>
    /// fallbacks in the telemetry, <b>26 were this one error</b>, essentially all
    /// of them <c>E = mc^2</c> — the most famous equation there is, in the demo
    /// documents. The remaining 8 were "Typst binary not found", which is not a
    /// translation problem at all. Nothing in the corpus was Typst failing to
    /// express something; the catalogue nonetheless rated
    /// <c>math.two-letter-identifier</c> as severity <c>info</c>.</para>
    ///
    /// <para>Splitting is what LaTeX actually means. A multi-letter name there
    /// has to be written <c>\mathit{name}</c> or <c>\text{name}</c>, and both
    /// arrive here already wrapped, so they are skipped.</para>
    /// </remarks>
    internal static string SplitImplicitProducts(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;

        var result = new System.Text.StringBuilder(s.Length + 8);
        var i = 0;

        while (i < s.Length)
        {
            var c = s[i];

            // A quoted literal is text, not variables — \text{kg} became "kg"
            // above, and splitting it would render "k g".
            if (c == '"')
            {
                var close = s.IndexOf('"', i + 1);
                if (close < 0) { result.Append(s, i, s.Length - i); break; }
                result.Append(s, i, close - i + 1);
                i = close + 1;
                continue;
            }

            // An unrecognised LaTeX command keeps its backslash and its name.
            // Mangling it into spaced letters would bury the evidence that the
            // command is unsupported — the failure should stay legible.
            if (c == '\\')
            {
                result.Append(c);
                i++;
                while (i < s.Length && char.IsAsciiLetter(s[i])) result.Append(s[i++]);
                continue;
            }

            if (!char.IsAsciiLetter(c))
            {
                result.Append(c);
                i++;
                continue;
            }

            var start = i;
            while (i < s.Length && char.IsAsciiLetter(s[i])) i++;
            var run = s[start..i];

            if (KeepAsIdentifier(s, start, i, run))
            {
                // A font-family or text wrapper takes the whole group verbatim:
                // upright(Hello) must not become upright(H e l l o).
                if (i < s.Length && s[i] == '(' && VerbatimArgumentFunctions.Contains(run))
                {
                    var close = MatchingParen(s, i);
                    if (close > 0)
                    {
                        result.Append(s, start, close - start + 1);
                        i = close + 1;
                        continue;
                    }
                }

                result.Append(run);
                continue;
            }

            // The split itself. `mc` → `m c`, which Typst reads as a product.
            for (var k = 0; k < run.Length; k++)
            {
                if (k > 0) result.Append(' ');
                result.Append(run[k]);
            }
        }

        return result.ToString();
    }

    private static bool KeepAsIdentifier(string s, int start, int end, string run)
    {
        // A lone letter is already a variable; there is nothing to separate.
        if (run.Length == 1) return true;

        // Anything this translator emits deliberately.
        if (TypstMathIdentifiers.Contains(run)) return true;

        // A call — mat(...), root(...), and any Typst function added later,
        // without needing to be listed here.
        if (end < s.Length && s[end] == '(') return true;

        // A named argument: mat(delim: "[", ...).
        if (end < s.Length && s[end] == ':') return true;

        // Part of a dotted path — integral.double, limits.lim.sup, product.co.
        if (end < s.Length && s[end] == '.') return true;
        if (start > 0 && s[start - 1] == '.') return true;

        return false;
    }

    private static int MatchingParen(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '(') depth++;
            else if (s[i] == ')' && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>Wrappers whose argument is styled text rather than variables.</summary>
    private static readonly HashSet<string> VerbatimArgumentFunctions = new(StringComparer.Ordinal)
    {
        "bb", "cal", "bold", "italic", "upright", "sans", "mono", "frak",
    };

    /// <summary>
    /// Every identifier the translation above can emit. A run that is not in
    /// here, and is not a call, is user variables.
    /// </summary>
    private static readonly HashSet<string> TypstMathIdentifiers = new(StringComparer.Ordinal)
    {
        // Font families and structural functions.
        "bb", "cal", "bold", "italic", "upright", "sans", "mono", "frak",
        "frac", "sqrt", "root", "mat", "vec", "cases", "delim",
        // Spacing.
        "quad", "wide", "thin", "med",
        // Big operators, including the renamed forms and their dotted tails.
        "integral", "product", "limits", "lim", "sum", "double", "triple",
        "cont", "co", "sup", "inf",
        // Functions Typst accepts bare.
        "min", "max", "sin", "cos", "tan", "cot", "sec", "csc",
        "arcsin", "arccos", "arctan", "sinh", "cosh", "tanh",
        "log", "ln", "exp", "det", "dim", "ker", "deg",
        "gcd", "hom", "arg", "Pr", "mod",
        // Greek.
        "alpha", "beta", "gamma", "delta", "epsilon", "varepsilon",
        "zeta", "eta", "theta", "vartheta", "iota", "kappa", "lambda",
        "mu", "nu", "xi", "pi", "varpi", "rho", "varrho", "sigma",
        "varsigma", "tau", "upsilon", "phi", "varphi", "chi", "psi",
        "omega",
        "Gamma", "Delta", "Theta", "Lambda", "Xi", "Pi", "Sigma",
        "Upsilon", "Phi", "Psi", "Omega",
    };

    /// <summary>
    /// Resolve \title/\author/\date from a Title block if present, else
    /// document title. Mirrors RenderService.ResolveTitleMeta so Typst
    /// live-preview and LaTeX export agree.
    /// </summary>
    private static (string title, string? author, string? date) ResolveTitleMeta(
        Document doc, List<Block> blocks)
    {
        var titleBlock = blocks.FirstOrDefault(b =>
            string.Equals(b.Type, BlockTypes.Title, StringComparison.OrdinalIgnoreCase));
        if (titleBlock?.Content != null)
        {
            try
            {
                var root = titleBlock.Content.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    var t = root.TryGetProperty("title", out var tp) ? tp.GetString() : null;
                    var a = root.TryGetProperty("author", out var ap) ? ap.GetString() : null;
                    var d = root.TryGetProperty("date", out var dp) ? dp.GetString() : null;
                    return (
                        string.IsNullOrWhiteSpace(t) ? (doc.Title ?? "Untitled") : t!,
                        string.IsNullOrWhiteSpace(a) ? null : a,
                        string.IsNullOrWhiteSpace(d) ? null : d);
                }
            }
            catch { /* malformed — fall through */ }
        }
        return (doc.Title ?? "Untitled", null, null);
    }

    /// <summary>
    /// Emit a centered maketitle-style block: title + author + date.
    /// Author/date convert common LaTeX tokens (\and, \today, \thanks)
    /// into plain Typst-safe text.
    /// </summary>
    internal static void AppendTypstTitleBlock(
        StringBuilder sb, string title, string? author, string? date)
    {
        if (string.IsNullOrWhiteSpace(title) &&
            string.IsNullOrWhiteSpace(author) &&
            string.IsNullOrWhiteSpace(date))
            return;

        sb.AppendLine("#align(center)[");
        if (!string.IsNullOrWhiteSpace(title))
        {
            sb.AppendLine($"  #text(size: 1.6em, weight: \"bold\")[{TitleMarkup(title, EscapeTypstInline, LatexMathToTypst)}]");
        }
        var gridAuthors = TypstTitleAuthors.ParseForGrid(author);
        if (gridAuthors.Count > 0)
        {
            sb.AppendLine("  #v(0.6em)");
            TypstTitleAuthors.AppendGrid(sb, gridAuthors);
        }
        else if (!string.IsNullOrWhiteSpace(author))
        {
            sb.AppendLine("  #v(0.6em)");
            sb.AppendLine($"  {EscapeTypstInline(PlainTitleMetaForTypst(author))}");
        }
        // Show date when the Title block provided one, or when author is set
        // (LaTeX \maketitle defaults missing date to \today). Pure title-only
        // docs (no Title block author/date) stay title-only — no forced date.
        if (!string.IsNullOrWhiteSpace(date) || !string.IsNullOrWhiteSpace(author))
        {
            var dateDisplay = !string.IsNullOrWhiteSpace(date)
                ? PlainTitleMetaForTypst(date)
                : DateTime.UtcNow.ToString("MMMM d, yyyy",
                    System.Globalization.CultureInfo.InvariantCulture);
            sb.AppendLine("  #v(0.4em)");
            sb.AppendLine($"  {EscapeTypstInline(dateDisplay)}");
        }
        sb.AppendLine("]");
        if (gridAuthors.Count > 0) TypstTitleAuthors.AppendNotes(sb, gridAuthors);
        sb.AppendLine("#v(1.2em)");
        sb.AppendLine();
    }

    /// <summary>
    /// A title as Typst markup: its inline maths, found by the rule every export reads a title with (<see cref="TitleMaths"/>,
    /// API #751), in Typst's maths syntax; its words escaped by <paramref name="escape"/>. The PDF's title escaped the
    /// dollars and printed them, and the .typ download passed the LaTeX through, which Typst can't compile (4 Dec 2026).
    /// A price, "Costs $5" or "Costs \$5", prints "Costs $5".
    /// </summary>
    internal static string TitleMarkup(string title, Func<string, string> escape, Func<string, string> maths)
    {
        var sb = new StringBuilder();
        foreach (var (text, isMaths) in TitleMaths.Split(title))
            sb.Append(isMaths ? $"${maths(text)}$" : escape(text.Replace(@"\$", "$")));
        return sb.ToString();
    }

    /// <summary>
    /// Convert common LaTeX title-meta tokens into plain text for Typst.
    /// <c>\and</c> → comma, <c>\today</c> → formatted date, strip
    /// <c>\thanks{…}</c>, collapse <c>\\</c> line breaks.
    /// </summary>
    internal static string PlainTitleMetaForTypst(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text;
        s = Regex.Replace(s, @"\\thanks\{[^{}]*\}", "");
        // Swallow surrounding whitespace so "Ada \and Bob" → "Ada, Bob".
        s = Regex.Replace(s, @"\s*\\and\s*", ", ");
        s = Regex.Replace(s, @"\\today\b",
            DateTime.UtcNow.ToString("MMMM d, yyyy",
                System.Globalization.CultureInfo.InvariantCulture));
        s = Regex.Replace(s, @"\s*\\\\\s*", ", ");
        // Drop residual simple LaTeX commands that would break Typst.
        s = Regex.Replace(s, @"\\[a-zA-Z]+\*?(?:\[[^\]]*\])?(?:\{[^{}]*\})?", "");
        s = Regex.Replace(s, @"\s*,\s*", ", ");
        s = Regex.Replace(s, @"\s{2,}", " ").Trim(' ', ',', ';');
        return s;
    }

    /// <summary>
    /// Find the first heading block whose text matches the document
    /// title (case-insensitive, trim, normalize whitespace). When such
    /// a block exists, callers skip rendering it so the title doesn't
    /// double up alongside the explicit `= Title` line. Returns null
    /// when there's no duplicate.
    /// </summary>
    private static Guid? FindTitleDuplicateBlockId(string? title, List<Block> blocks)
    {
        if (string.IsNullOrWhiteSpace(title)) return null;
        var canonTitle = NormalizeTitle(title);
        foreach (var block in blocks.OrderBy(b => b.SortOrder))
        {
            if (!string.Equals(block.Type, "heading", StringComparison.OrdinalIgnoreCase))
            {
                // Only a *leading* heading counts as a duplicate-title;
                // a heading further down is just the user's own H1.
                // Stop at the first non-heading content block.
                if (IsContentBlock(block.Type)) return null;
                continue;
            }
            try
            {
                var text = block.Content.RootElement.TryGetProperty("text", out var t)
                    ? t.GetString() ?? ""
                    : "";
                if (NormalizeTitle(text) == canonTitle) return block.Id;
            }
            catch { /* malformed content — skip */ }
            return null; // first heading didn't match → no dedup
        }
        return null;
    }

    private static string NormalizeTitle(string s) =>
        Regex.Replace(s.Trim().ToLowerInvariant(), @"\s+", " ");

    private static bool IsContentBlock(string type) => type?.ToLowerInvariant() switch
    {
        "paragraph" or "equation" or "figure" or "table" or "code"
            or "list" or "blockquote" or "theorem" or "abstract"
            or "bibliography" => true,
        _ => false,
    };

    /// <summary>
    /// Translate LaTeX matrix environments
    /// (<c>pmatrix</c>, <c>bmatrix</c>, <c>vmatrix</c>, <c>Vmatrix</c>,
    /// <c>matrix</c>) to Typst's <c>mat(...)</c> function. LaTeX uses
    /// <c>&amp;</c> for column separators and <c>\\\\</c> for row
    /// separators; Typst uses <c>,</c> and <c>;</c>. Each variant maps
    /// to a different <c>delim:</c> argument.
    /// </summary>
    private static string ConvertMatrixEnvironments(string s)
    {
        var matrixVariants = new (string Env, string? Delim)[]
        {
            ("pmatrix", "("),
            ("bmatrix", "["),
            ("Bmatrix", "{"),
            ("vmatrix", "|"),
            ("Vmatrix", "||"),
            ("matrix",  null),
        };
        foreach (var (env, delim) in matrixVariants)
        {
            var pattern = $@"\\begin\{{{env}\}}(.*?)\\end\{{{env}\}}";
            s = Regex.Replace(s, pattern, m =>
            {
                var body = m.Groups[1].Value.Trim();
                // Strip optional row-spacing like \\\\[5pt] → \\\\
                body = Regex.Replace(body, @"\\\\\s*\[[^\]]*\]", @"\\");
                // Split rows on \\ (LaTeX line break in math)
                var rows = body.Split(new[] { @"\\" }, StringSplitOptions.None)
                    .Select(r => r.Trim())
                    .Where(r => r.Length > 0)
                    .ToList();
                // Each row: split on `&`, comma-join
                var typstRows = rows.Select(r =>
                {
                    var cols = r.Split('&').Select(c => c.Trim());
                    return string.Join(", ", cols);
                });
                var inner = string.Join("; ", typstRows);
                var delimArg = delim is null ? "" : $"delim: \"{delim}\", ";
                return $"mat({delimArg}{inner})";
            }, RegexOptions.Singleline);
        }
        return s;
    }

    /// <summary>
    /// External / placeholder image URLs can't be resolved at compile
    /// time inside Typst's sandboxed file system. Detect them and emit
    /// a drawn placeholder box so the doc still compiles via the
    /// transparent preview path; the LaTeX fallback resolves the real
    /// asset on the export path.
    /// </summary>
    private static bool IsUnresolvableFigureSrc(string src)
    {
        if (string.IsNullOrEmpty(src)) return true;
        if (src.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return true;
        if (src.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return true;
        if (src.StartsWith("/api/placeholder/", StringComparison.OrdinalIgnoreCase)) return true;
        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>The document's font size for Typst: 8 to 24 pt, else the LaTeX default of 12.</summary>
    internal static int TypstFontSize(int size) => size is >= 8 and <= 24 ? size : 12;

    internal static string EscapeInline(string text) => EscapeTypstInline(text);

    private static string EscapeTypstInline(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        // Typst syntax-significant chars in markup mode. Placeholder
        // markers ( ) pass through untouched.
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            // "//" starts a comment in Typst markup and swallowed the rest of the line, closing
            // brackets included ("Dept. A // B" in an author cell stopped the compile). "://" is a
            // link, which Typst reads first, so a URL keeps working.
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '/' && (i == 0 || text[i - 1] != ':'))
            {
                sb.Append("\\/");
                continue;
            }
            switch (c)
            {
                case '*':
                case '_':
                case '`':
                case '$':
                case '#':
                case '[':
                case ']':
                case '<':
                case '>':
                case '@':
                case '\\':
                    sb.Append('\\').Append(c);
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string EscapeTypstComment(string text)
    {
        // Inside `// comment` lines the only thing that breaks parse is
        // a newline. Strip them.
        return text.Replace("\n", " ").Replace("\r", "");
    }

    private static string QuoteTypst(string s)
    {
        // Typst string literal: "...". Escape backslash and double-quote.
        return "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    /// <summary>
    /// Map the editor's 24-color text palette (mirrored from
    /// FormatRailPanel + render-markers.ts) to Typst color values.
    /// Typst's stdlib has the named CSS colors; for the few that
    /// differ we emit the hex form. Unknown names pass through as
    /// a Typst identifier (most CSS color names work natively).
    /// </summary>
    private static string MapColorToTypst(string name)
    {
        return name switch
        {
            "red" => "rgb(\"#ef4444\")",
            "orange" => "rgb(\"#f97316\")",
            "amber" => "rgb(\"#f59e0b\")",
            "yellow" => "rgb(\"#eab308\")",
            "lime" => "rgb(\"#84cc16\")",
            "green" => "rgb(\"#22c55e\")",
            "emerald" => "rgb(\"#10b981\")",
            "teal" => "rgb(\"#14b8a6\")",
            "cyan" => "rgb(\"#06b6d4\")",
            "sky" => "rgb(\"#0ea5e9\")",
            "blue" => "rgb(\"#3b82f6\")",
            "indigo" => "rgb(\"#6366f1\")",
            "violet" => "rgb(\"#8b5cf6\")",
            "purple" => "rgb(\"#a855f7\")",
            "fuchsia" => "rgb(\"#d946ef\")",
            "pink" => "rgb(\"#ec4899\")",
            "rose" => "rgb(\"#f43f5e\")",
            "black" => "black",
            "gray" or "grey" => "gray",
            "darkgray" => "rgb(\"#374151\")",
            "lightgray" => "rgb(\"#9ca3af\")",
            "brown" => "rgb(\"#92400e\")",
            "olive" => "rgb(\"#65a30d\")",
            "navy" => "rgb(\"#1e3a8a\")",
            "white" => "white",
            // Unknown — wrap as a string and let Typst's color parser try.
            _ => $"rgb(\"#888888\")",
        };
    }

    /// <summary>
    /// Highlight palette — pastel tints of the text-color names. The
    /// 11-color set matches the Highlight ribbon picker.
    /// </summary>
    private static string MapHighlightColorToTypst(string name)
    {
        return name switch
        {
            "yellow" => "rgb(\"#fef08a\")",
            "orange" => "rgb(\"#fed7aa\")",
            "lime" => "rgb(\"#d9f99d\")",
            "green" => "rgb(\"#bbf7d0\")",
            "cyan" => "rgb(\"#a5f3fc\")",
            "sky" => "rgb(\"#bae6fd\")",
            "blue" => "rgb(\"#bfdbfe\")",
            "violet" => "rgb(\"#ddd6fe\")",
            "pink" => "rgb(\"#fbcfe8\")",
            "rose" => "rgb(\"#fecdd3\")",
            "gray" or "grey" => "rgb(\"#e5e7eb\")",
            _ => "rgb(\"#fef08a\")",
        };
    }

    /// <summary>
    /// Map LaTeX size keywords to em scales matching ProcessLatexText
    /// + render-markers.ts SIZE_EM table — keeps preview, LaTeX, and
    /// PDF visually aligned.
    /// </summary>
    private static string MapLatexSizeToEm(string size)
    {
        return size switch
        {
            "tiny" => "0.5",
            "scriptsize" => "0.7",
            "footnotesize" => "0.8",
            "small" => "0.9",
            "normalsize" => "1.0",
            "large" => "1.2",
            "Large" => "1.44",
            "LARGE" => "1.728",
            "huge" => "2.074",
            "Huge" => "2.488",
            _ => "1.0",
        };
    }

    private static string StripHtmlTags(string html) =>
        Regex.Replace(html, "<[^>]+>", "");

    private static string Capitalize(string s) =>
        string.IsNullOrEmpty(s) ? s : char.ToUpper(s[0]) + s.Substring(1);

    private static string MapPaper(string? size) => size?.ToLowerInvariant() switch
    {
        "letter" => "us-letter",
        "legal" => "us-legal",
        "a3" => "a3",
        "a5" => "a5",
        _ => "a4",
    };

    /// <summary>
    /// Top-N LaTeX inline commands that show up in imported document
    /// content (CVs in particular). Each command rewrites into the
    /// markdown / Typst surface that later FormatInline steps already
    /// know how to emit, so we don't grow the placeholder table or
    /// double-emit. Driven by real silent_fallback telemetry —
    /// extend as new top-rank gaps surface.
    /// </summary>
    private static string TranslateLatexLiterals(string s, Func<string, string> placeholder)
    {
        // Layout primitives.
        s = Regex.Replace(s, @"\\noindent\b\s*", "");
        s = Regex.Replace(s, @"\\indent\b\s*", "");
        s = Regex.Replace(s, @"\\par\b\s*", "\n\n");
        // Vertical skips — LaTeX `\smallskip` / `\medskip` / `\bigskip`
        // emit a small / medium / large amount of vertical space.
        // Map to Typst's `#v(...)` so the spacing actually shows up
        // (was previously stripped to empty — the user-facing Spacing
        // ribbon buttons rely on these being honoured, 2026-05-14).
        // `(?:\{\})?` matches the optional `{}` terminator the
        // editor's atom-node serialiser appends (see document-
        // serializer.ts comment on the no-arg form).
        s = Regex.Replace(s, @"\\smallskip\b(?:\{\})?\s*", _ => placeholder("#v(0.4em) "));
        s = Regex.Replace(s, @"\\medskip\b(?:\{\})?\s*", _ => placeholder("#v(0.7em) "));
        s = Regex.Replace(s, @"\\bigskip\b(?:\{\})?\s*", _ => placeholder("#v(1.2em) "));
        // Sized vertical space — `\vspace{1em}` / `\vspace*{2ex}` →
        // `#v(1em)` / `#v(2ex)`. Typst accepts the same unit suffixes.
        s = Regex.Replace(s, @"\\vspace\*?\{([^}]+)\}", m => placeholder($"#v({m.Groups[1].Value}) "));
        // Vertical fill (push content to page bottom).
        s = Regex.Replace(s, @"\\vfill\b(?:\{\})?\s*", _ => placeholder("#v(1fr) "));

        // Horizontal fill — Typst uses #h(1fr) for "spring" spacing.
        // Wrap in a placeholder so escape pass doesn't break the #h() syntax.
        s = Regex.Replace(s, @"\\hfill\b(?:\{\})?\s*", _ => placeholder("#h(1fr) "));
        // Sized horizontal space — `\hspace{1em}` / `\hspace*{2cm}` →
        // `#h(1em)` / `#h(2cm)`. Typst accepts the same unit suffixes
        // as LaTeX (em, cm, pt, ex, mm, in). The `*`-variant doesn't
        // suppress at line breaks in Typst — close enough for preview.
        s = Regex.Replace(s, @"\\hspace\*?\{([^}]+)\}", m => placeholder($"#h({m.Groups[1].Value}) "));

        // Explicit line break — LaTeX `\\` (or `\\\\` after JSON escape).
        // Both collapse to Typst's single-backslash line break in source.
        s = Regex.Replace(s, @"\\\\(?!\\)", _ => placeholder(" \\ "));
        s = Regex.Replace(s, @"\\linebreak\b\s*", _ => placeholder(" \\ "));
        s = Regex.Replace(s, @"\\newline\b\s*", _ => placeholder(" \\ "));

        // Inline font-shape commands → markdown so the existing bold/italic
        // regexes catch them on the next pass. Note \textbf{...} can nest;
        // we only translate the outermost pair, which is enough for the
        // overwhelmingly common case of a flat run of text.
        s = Regex.Replace(s, @"\\textbf\{([^{}]+)\}", "**$1**");
        s = Regex.Replace(s, @"\\textit\{([^{}]+)\}", "*$1*");
        s = Regex.Replace(s, @"\\emph\{([^{}]+)\}", "*$1*");
        s = Regex.Replace(s, @"\\texttt\{([^{}]+)\}", "`$1`");

        // Underline + small caps — no markdown equivalent; emit Typst
        // function calls via placeholder so escaping doesn't touch them.
        s = Regex.Replace(s, @"\\underline\{([^{}]+)\}",
            m => placeholder($"#underline[{EscapeTypstInline(m.Groups[1].Value)}]"));
        s = Regex.Replace(s, @"\\textsc\{([^{}]+)\}",
            m => placeholder($"#smallcaps[{EscapeTypstInline(m.Groups[1].Value)}]"));

        // Quotation environments — flatten to literal quotes since
        // Typst's #quote() at inline scope adds visual ceremony users
        // didn't ask for in body text.
        s = Regex.Replace(s, @"\\enquote\{([^{}]+)\}", "“$1”");
        s = Regex.Replace(s, @"\\textquote\{([^{}]+)\}", "“$1”");

        // Section commands accidentally placed inside paragraph content
        // (CV imports do this). Promote to Typst heading marker in-line;
        // the marker only renders as a heading when at start of line, so
        // mid-paragraph occurrences degrade gracefully to literal text.
        s = Regex.Replace(s, @"\\section\*?\{([^{}]+)\}", "\n= $1\n");
        s = Regex.Replace(s, @"\\subsection\*?\{([^{}]+)\}", "\n== $1\n");
        s = Regex.Replace(s, @"\\subsubsection\*?\{([^{}]+)\}", "\n=== $1\n");
        s = Regex.Replace(s, @"\\paragraph\*?\{([^{}]+)\}", "\n==== $1\n");

        return s;
    }

    /// <summary>
    /// The four families the typst binary carries inside itself. Measured with
    /// <c>typst fonts --ignore-system-fonts</c> on 0.15.0 — this is the entire
    /// list, and the only thing guaranteed to resolve in a container.
    /// </summary>
    /// <remarks>
    /// Easy to get wrong on a developer machine, which is what happened here:
    /// this box reports 202 families to Typst, so a request for a font that
    /// production does not have still renders locally and looks fine.
    /// </remarks>
    private static readonly string[] TypstBundledFonts =
    [
        "Libertinus Serif", "New Computer Modern", "New Computer Modern Math", "DejaVu Sans Mono",
    ];

    private static string MapFont(string? family) => family?.ToLowerInvariant() switch
    {
        // Was "Linux Libertine" — a serif, returned for a request for sans.
        "sans" or "sans-serif" => "DejaVu Sans",
        "mono" or "monospace" => "DejaVu Sans Mono",
        _ => "Libertinus Serif",
    };

    /// <summary>
    /// Comma-separated quoted font list for Typst's <c>font: (..., ...)</c>
    /// syntax. Always ends with a family the typst binary bundles, so the list
    /// resolves without consulting the host at all.
    /// </summary>
    /// <remarks>
    /// <para>Every entry used to end at "New Computer Modern", which is bundled
    /// and did resolve — but the entry before it was <c>Linux Libertine</c>,
    /// which Typst does not bundle and the Dockerfile does not install. It
    /// installs <c>fonts-liberation</c>: Liberation, a metric clone of Arial and
    /// Times, an unrelated family whose name differs by three letters. So every
    /// document was typeset in New Computer Modern while the code believed it
    /// was Libertine, and the comment credited a Dockerfile line that was never
    /// there.</para>
    ///
    /// <para>Typst reports this as <c>warning: unknown font family</c> and exits
    /// 0. The PDF is produced, in a font nobody chose, and nothing tells the
    /// user — the failure shape this whole plan is about.</para>
    ///
    /// <para>The successor to Linux Libertine is <b>Libertinus Serif</b>, which
    /// Typst does bundle, so the intended typeface is now actually what gets
    /// used. Sans and mono name families the Dockerfile really installs
    /// (<c>fonts-dejavu-core</c>, <c>fonts-noto-core</c>) before falling back to
    /// something bundled.</para>
    /// </remarks>
    private static string MapFontList(string? family)
    {
        var primary = MapFont(family);
        var kind = family?.ToLowerInvariant();

        // Only families that actually exist somewhere: bundled with typst, or
        // installed by the Dockerfile. Naming anything else buys a warning and
        // a silent substitution.
        string[] fallbacks = kind switch
        {
            "mono" or "monospace" =>
                ["DejaVu Sans Mono", "New Computer Modern"],
            "sans" or "sans-serif" =>
                ["DejaVu Sans", "Noto Sans", "Liberation Sans", "Libertinus Serif"],
            _ =>
                [primary, "Libertinus Serif", "New Computer Modern"],
        };

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var unique = new List<string>();
        foreach (var f in fallbacks)
        {
            if (seen.Add(f)) unique.Add(f);
        }

        return string.Join(", ", unique.Select(QuoteTypst));
    }

    /// <summary>
    /// Whether a font list ends somewhere the typst binary can always reach.
    /// Exposed for tests: a list that ends at a host font is one bad container
    /// image away from rendering in whatever Typst picks instead.
    /// </summary>
    internal static bool EndsInABundledFont(string fontList) =>
        TypstBundledFonts.Any(b => fontList.TrimEnd().EndsWith($"\"{b}\"", StringComparison.Ordinal));

    /// <summary>Test seam over the private font-list builder.</summary>
    internal static string FontListForTest(string? family) => MapFontList(family);
}

public interface ITypstExportService
{
    string BuildTypstDocument(
        Document doc,
        List<Block> blocks,
        IReadOnlyList<BlockGroup>? layoutGroups = null,
        TypstExportOptions? options = null);

    /// <summary>The document as a PDF/UA-1 source, and whether it has maths (launch-bot #259, 19 Nov 2026).</summary>
    TypstAccessibleSource BuildAccessibleTypstDocument(
        Document doc,
        List<Block> blocks,
        IReadOnlyList<BlockGroup>? layoutGroups,
        TypstExportOptions options);

    string RenderBlockForTest(Block block);
}

/// <summary>
/// The accessible PDF's Typst source (launch-bot #259, 19 Nov 2026). <paramref name="HasMaths"/>: the document has
/// maths, which the LaTeX accessible PDF tags as MathML and PDF/UA-1 would only carry as alt text.
/// </summary>
public sealed record TypstAccessibleSource(string Source, bool HasMaths);

public class TypstExportOptions
{
    /// <summary>
    /// Whether references.bib will sit beside the source. The callers load the document without its entries and
    /// write the file from their own query, so the document said "none" and #bibliography was left out: every
    /// citation then failed ("label &lt;knuth84&gt; does not exist") and the Typst engine refused the PDF (10 Nov 2026).
    /// Null falls back to the document's entries.
    /// </summary>
    public bool? HasBibliography { get; set; }

    public string DocumentClass { get; set; } = "article";
    public string FontSize { get; set; } = "11pt";
    public string PaperSize { get; set; } = "a4";

    /// <summary>
    /// Where each figure's stored <c>src</c> can be found inside the compile
    /// directory, keyed by the src exactly as the block holds it.
    ///
    /// <para>Typst reads images from disk and cannot fetch a URL, and blocks
    /// store an absolute one. Without this every figure fell to the
    /// "unresolvable" branch and rendered as a grey placeholder — in the
    /// preview, and in the PDF whenever Typst served it.</para>
    ///
    /// <para>The caller resolves and stages the files, because it is the only
    /// layer that may: an image is fetched from this document's own asset
    /// rows, never from the URL the block names. The same rule the Word and
    /// PDF exporters follow, for the same reason.</para>
    /// </summary>
    public IReadOnlyDictionary<string, string>? LocalImagePaths { get; set; }

    /// <summary>
    /// The TikZ figures drawn for this build, keyed by their source: the staged SVG's path, or
    /// the error to show in its place (DocumentImageStager). A TikZ figure absent from it gets a
    /// neutral placeholder.
    /// </summary>
    public IReadOnlyDictionary<string, TikzStaged>? TikzFigures { get; set; }

    /// <summary>
    /// The accessible PDF (PDF/UA-1, launch-bot #259, 19 Nov 2026): a title that is never empty, the language and
    /// alt text on every figure. Set by <see cref="ITypstExportService.BuildAccessibleTypstDocument"/>; false keeps
    /// the normal Typst exactly as it was.
    /// </summary>
    public bool Accessible { get; set; }

    /// <summary>The document's language as a BCP 47 code ("fr", "en-GB"), for the accessible PDF's <c>set text(lang:)</c>.</summary>
    public string? Language { get; set; }
}
