using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.Entities;
using Lilia.Core.Interfaces;
using Lilia.Import.Interfaces;
using Lilia.Import.Models;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Lilia.Engines;
using Lilia.Engines.Themes;
using Lilia.Core.Blocks;

namespace Lilia.Api.Services;

public interface IDocumentExportService
{
    Task<ExportDocument> BuildExportDocumentAsync(Guid documentId);
    Task<byte[]> ExportToDocxAsync(Guid documentId);
    Task<byte[]> ExportToPdfAsync(Guid documentId);
    Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(Guid documentId, string? engineHint = null);

    /// <summary>
    /// The PDF with this export's look: <paramref name="lookTheme"/> (a theme id) and
    /// <paramref name="printSafe"/> override the document's stored look for this export only.
    /// </summary>
    Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(
        Guid documentId, string? engineHint, string? lookTheme, bool printSafe);

    /// <summary>
    /// The PDF, its engine, and the LaTeX errors it was made in spite of (empty when clean, and for Typst). The
    /// preview says so rather than show a PDF that may be missing text without a word (the launch bot's #103).
    /// </summary>
    async Task<(byte[] Pdf, string Engine, IReadOnlyList<string> Problems)> ExportToPdfWithProblemsAsync(
        Guid documentId, string? engineHint, string? lookTheme, bool printSafe)
    {
        var (pdf, engine) = await ExportToPdfWithEngineAsync(documentId, engineHint, lookTheme, printSafe);
        return (pdf, engine, []);
    }
}

public class DocumentExportService : IDocumentExportService
{
    private readonly LiliaDbContext _context;
    private readonly IDocxExportService _docxExportService;
    private readonly IRenderService _renderService;
    private readonly ILaTeXExportService _latexExportService;
    private readonly ILaTeXRenderService _latexRenderService;
    private readonly IPreviewRenderService _previewRender;
    private readonly IStorageService _storageService;
    private readonly ILogger<DocumentExportService> _logger;
    private readonly DocumentVersions? _versions;

    public DocumentExportService(
        LiliaDbContext context,
        IDocxExportService docxExportService,
        IRenderService renderService,
        ILaTeXExportService latexExportService,
        ILaTeXRenderService latexRenderService,
        IPreviewRenderService previewRender,
        IStorageService storageService,
        ILogger<DocumentExportService> logger,
        DocumentVersions? versions = null,
        IDocumentWatermark? watermark = null,
        TaggedMathSpeech? mathSpeech = null,
        IConfiguration? config = null)
    {
        _mathSpeech = mathSpeech;
        _unicodeMaths = config?.GetValue<bool?>("Export:UnicodeMathFont") ?? true;
        _versions = versions;
        _watermark = watermark;
        _context = context;
        _docxExportService = docxExportService;
        _renderService = renderService;
        _latexExportService = latexExportService;
        _latexRenderService = latexRenderService;
        _previewRender = previewRender;
        _storageService = storageService;
        _logger = logger;
    }

    /// <summary>A document over its owner's per-document caps compiles with a watermark (8 Dec 2026, #312).</summary>
    private readonly IDocumentWatermark? _watermark;

    /// <summary>The accessible PDF's formulas with spoken descriptions as their alt text (13 Dec 2026); null: none.</summary>
    private readonly TaggedMathSpeech? _mathSpeech;

    /// <summary>
    /// The accessible PDF's maths in Latin Modern Math, so ∑, ∫ and big brackets read, copy and search as themselves
    /// (13 Dec 2026, Mohammed's screen-reader test). <c>Export:UnicodeMathFont=false</c> keeps the Type 1 maths fonts.
    /// </summary>
    private readonly bool _unicodeMaths;

    private Func<string, string?>? _labelNumber;
    private Dictionary<Guid, string> _blockNumbers = [];
    private string? _currentBlockNumber;
    private bool _chapterClass;
    private string? _customPreamble;

    public async Task<ExportDocument> BuildExportDocumentAsync(Guid documentId)
    {
        var doc = await _context.Documents
            .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
            .Include(d => d.BibliographyEntries)
            .FirstOrDefaultAsync(d => d.Id == documentId);

        if (doc == null)
            throw new KeyNotFoundException($"Document {documentId} not found");

        // The file's Author is the document's own author line, never the account id: that is an
        // internal identifier, and it travelled with every shared Word file (13 Oct sweep).
        var titleBlock = doc.Blocks.FirstOrDefault(b => b.Type == "title");
        var author = titleBlock is null ? null : NullIfEmpty(ProseLatex.PlainForWord(
            Regex.Replace(GetString(titleBlock.Content.RootElement, "author"), @"\s*\\and\b\s*", ", ")));

        var exportDoc = new ExportDocument
        {
            Title = doc.Title,
            Author = author,
            Language = doc.Language,
            PaperSize = doc.PaperSize,
            FontFamily = doc.FontFamily,
            FontSize = doc.FontSize,
            Columns = doc.Columns,
            BalancedColumns = doc.BalancedColumns,
            // The running header and footer (MCP-105: the .docx had none). The slots, or the legacy
            // header / footer text on the left, as the LaTeX export reads them.
            HeaderLeft = NullIfEmpty(doc.HeaderLeft) ?? (AllEmpty(doc.HeaderLeft, doc.HeaderCenter, doc.HeaderRight) ? NullIfEmpty(doc.HeaderText) : null),
            HeaderCenter = NullIfEmpty(doc.HeaderCenter),
            HeaderRight = NullIfEmpty(doc.HeaderRight),
            FooterLeft = NullIfEmpty(doc.FooterLeft) ?? (AllEmpty(doc.FooterLeft, doc.FooterCenter, doc.FooterRight) ? NullIfEmpty(doc.FooterText) : null),
            FooterCenter = NullIfEmpty(doc.FooterCenter),
            FooterRight = NullIfEmpty(doc.FooterRight),
            PageNumbering = doc.PageNumbering,
            Metadata = new ExportMetadata
            {
                Author = author,
                Created = doc.CreatedAt,
                Modified = doc.UpdatedAt
            }
        };
        ApplyLanguage(exportDoc, doc);

        // The document's entries, then what its bibliography blocks hold (BibTeX and @cite[key] text),
        // as the LaTeX export takes them (LaTeXExportService.WithTextEntries). MCP-98: the cited ones,
        // as BibTeX lists them, numbered in the order the references print; a citation prints its number.
        var allEntries = LaTeXExportService.WithTextEntries(doc.Blocks, doc.BibliographyEntries.ToList());
        // Ties (entries with no author, year or title, as "@cite[key] text" lines are) keep the order they are
        // first cited in, as BibTeX's plain style leaves them: Word sorted them by key and disagreed with the PDF.
        var cited = CitedKeys(doc.Blocks);
        var firstCited = cited.Select((k, i) => (k, i)).ToDictionary(x => x.k, x => x.i, StringComparer.Ordinal);
        var listed = allEntries
            .Where(e => cited.Count == 0 || cited.Contains("*") || cited.Contains(e.CiteKey))
            .Select(ConvertBibliographyEntry)
            .OrderBy(e => BibTeXField.ShortAuthors(e.Fields.GetValueOrDefault("author")), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => e.Fields.GetValueOrDefault("year") ?? "", StringComparer.Ordinal)
            .ThenBy(e => e.Fields.GetValueOrDefault("title") ?? "", StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => firstCited.GetValueOrDefault(e.CiteKey, int.MaxValue))
            .ToList();
        for (var n = 0; n < listed.Count; n++) listed[n].Number = n + 1;
        var citeNumbers = listed.ToDictionary(e => e.CiteKey, e => e.Number!.Value.ToString(), StringComparer.Ordinal);

        _customPreamble = doc.CustomPreamble;

        // References in prose take the numbers Word shows (MCP-96: they came from the last LaTeX compile,
        // or printed raw labels when there was none, and disagreed with Word's own), then the last
        // compile's for anything this count doesn't cover; citations ("cite:key") the numbers above.
        var labels = LabelNumbers.Parse(doc.LabelNumbers);
        var own = WordNumbers(doc);
        _blockNumbers = own.Blocks;
        exportDoc.ChapterNumbering = _chapterClass = IsChapterClass(doc);
        // A number from the last compile that isn't one: an uncaptioned figure's label holds LaTeX's own
        // \caption@xref, which printed in Word as "Figure \caption@xref {fig:nocap}{ on input line 438}" (MCP-96).
        _labelNumber = key => key.StartsWith("cite:", StringComparison.Ordinal)
            ? citeNumbers.GetValueOrDefault(key[5..])
            : own.Labels.TryGetValue(key, out var mine) ? mine
            : labels.TryGetValue(key, out var l) && !string.IsNullOrEmpty(l.Number) && !l.Number.Contains('\\') ? l.Number : null;

        // One counter per kind, as each \newtheorem has its own; a proof and numbered:false take
        // none. Word numbered every theorem-like block with one counter, proofs too ("Proof 4", MCP-105).
        var theoremCounters = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var block in doc.Blocks)
        {
            int? theoremNumber = null;
            if (block.Type.ToLowerInvariant() == "theorem")
            {
                var kind = GetString(block.Content.RootElement, "theoremType");
                if (string.IsNullOrEmpty(kind)) kind = "theorem";
                var unnumbered = kind.Equals("proof", StringComparison.OrdinalIgnoreCase) || kind.EndsWith('*')
                    || (block.Content.RootElement.TryGetProperty("numbered", out var nb) && nb.ValueKind == JsonValueKind.False);
                if (!unnumbered) theoremNumber = theoremCounters[kind] = theoremCounters.GetValueOrDefault(kind) + 1;
            }

            _currentBlockNumber = _blockNumbers.GetValueOrDefault(block.Id);
            var exportBlock = await ConvertBlockAsync(block, theoremNumber);
            if (exportBlock != null)
            {
                if (own.Chapters.TryGetValue(block.Id, out var chapter)) exportBlock.Content.CaptionChapter = chapter;
                exportDoc.Blocks.Add(exportBlock);
            }
        }

        if (listed.Count > 0) exportDoc.Bibliography = listed;

        return exportDoc;
    }

    /// <summary>
    /// The document's language as the PDF typesets it (its setting, or what its text reads as when "auto"):
    /// its code, whether it reads right to left, and babel's words for Lilia's headings and caption labels.
    /// The Word file had "auto" or nothing, left-to-right Arabic and English words (17 Nov 2026,
    /// launch-bot #155, #156).
    /// </summary>
    internal static void ApplyLanguage(ExportDocument exportDoc, Document doc)
    {
        var spec = DocumentLanguage.For(doc);
        var names = DocumentLanguage.Names(spec);
        exportDoc.Language = spec.Code;
        exportDoc.Rtl = spec.Rtl;
        exportDoc.Names = new ExportNames
        {
            Abstract = names.Abstract, Figure = names.Figure, Table = names.Table,
            References = names.References, Contents = names.Contents, CaptionSeparator = names.CaptionSeparator,
        };
    }

    /// <summary>
    /// The numbers the LaTeX export gives, counted as it counts them, for the Word file to show and
    /// its references to use: headings to the document's heading numbering, theorem-like blocks by
    /// kind (proofs and numbered:false unnumbered), numbered display equations (an align counts each
    /// line), captioned figures, tables, listings and algorithms.
    /// </summary>
    internal static bool IsChapterClass(Document doc) =>
        Lilia.Engines.LaTeXPreambleBuilder.ResolveClassName(doc).ToLowerInvariant() is "book" or "report" or "memoir" or "scrbook" or "scrreprt";

    /// <summary>
    /// … and, in a chapter class (book, report, memoir, KOMA's), equations, figures, tables and
    /// listings within chapters as LaTeX numbers them, "2.1" (MCP-96: Word wrote "(1)", "Table 1" where
    /// the PDF prints "(2.1)", "Table 2.1"); <c>Chapters</c> holds each captioned block's chapter.
    /// </summary>
    /// <param name="asThePreambleSays">
    /// Also read the custom preamble's counters, as the PDF does (4 Dec 2026, the numbers the editor shows before any
    /// compile): <c>\numberwithin{equation}{section}</c> (or <c>\counterwithin</c>), a theorem kind numbered within a
    /// section or chapter (<c>\newtheorem{theorem}{Theorem}[section]</c>) or sharing another's counter
    /// (<c>\newtheorem{lemma}[theorem]{Lemma}</c>), and <c>\setcounter{secnumdepth}{n}</c> when the document sets no
    /// heading numbering of its own. Off for the Word file, whose theorem numbers its export counts apart.
    /// </param>
    internal static (Dictionary<Guid, string> Blocks, Dictionary<string, string> Labels, Dictionary<Guid, string> Chapters) WordNumbers(Document doc, bool asThePreambleSays = false)
    {
        var blocks = new Dictionary<Guid, string>();
        var labels = new Dictionary<string, string>(StringComparer.Ordinal);
        var chapters = new Dictionary<Guid, string>();
        var byChapter = IsChapterClass(doc);
        var counters = asThePreambleSays ? PreambleCounters.Read(doc.CustomPreamble, byChapter) : PreambleCounters.None;
        var depth = doc.HeadingNumbering switch
        {
            null when counters.SecNumDepth is { } d => d + (byChapter ? 1 : 0),
            null => 3,
            < 0 => 3,
            var n => n.Value,
        };
        var sections = new int[7];
        var kinds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var equations = 0;
        var appendix = false;
        // The top level's number: after the Appendix block, A, B… as \appendix makes it (MCP-105).
        string Top() => appendix ? Letter(Math.Max(sections[1], 1)) : Math.Max(sections[1], 0).ToString();
        static string Letter(int n) => n <= 26 ? ((char)('A' + n - 1)).ToString() : Letter((n - 1) / 26) + (char)('A' + (n - 1) % 26);
        string Within(int n) => byChapter ? $"{Top()}.{n}" : n.ToString();
        // The number of the heading at level (1-based) — the prefix of a counter numbered within it.
        string HeadingNumber(int level) => string.Join(".", new[] { Top() }.Concat(sections.Skip(2).Take(level - 1).Select(x => Math.Max(x, 0).ToString())));
        string WithinLevel(int? level, int n) => level is { } l && l >= 1 ? $"{HeadingNumber(l)}.{n}" : n.ToString();

        void Label(JsonElement content, string type, string number)
        {
            var label = GetString(content, "label");
            if (!string.IsNullOrWhiteSpace(label)) labels[LabelKey.Effective(type, label)] = number;
        }

        foreach (var block in doc.Blocks.OrderBy(b => b.SortOrder))
        {
            var content = block.Content.RootElement;
            switch (block.Type.ToLowerInvariant())
            {
                case "heading":
                {
                    var level = Math.Clamp(GetInt(content, "level", 1), 1, 6);
                    var unnumbered = content.ValueKind == JsonValueKind.Object && content.TryGetProperty("numbered", out var nb) && nb.ValueKind == JsonValueKind.False;
                    if (unnumbered || level > depth) break;
                    sections[level]++;
                    for (var k = level + 1; k < sections.Length; k++) sections[k] = 0;
                    // A chapter restarts equations, figures, tables and listings (\chapter resets their
                    // counters; listings number by chapter by default); algorithms and theorems run on.
                    if (byChapter && level == 1)
                    {
                        equations = 0;
                        kinds.Remove("#figure"); kinds.Remove("#table"); kinds.Remove("#code");
                    }
                    // A counter numbered within this level or one above restarts with it.
                    if (counters.EquationWithin is { } ew && level <= ew) equations = 0;
                    foreach (var (kind, within) in counters.TheoremWithin)
                        if (level <= within) kinds.Remove(counters.CounterOf(kind));
                    var number = HeadingNumber(level);
                    blocks[block.Id] = number;
                    Label(content, "heading", number);
                    break;
                }
                // The Appendix block: \appendix, then its title as the first lettered chapter or section
                // (a bare block only starts the lettering). Word printed it as an unnumbered heading,
                // without "Appendix A" (MCP-105, LTX-83).
                case "backmatter" when Lilia.Engines.Themes.ThemeSections.IsAppendixBlock(block):
                {
                    appendix = true;
                    Array.Clear(sections);
                    var titled = !string.IsNullOrWhiteSpace(GetString(content, "title")) || !string.IsNullOrWhiteSpace(GetString(content, "text"));
                    if (!titled || depth < 1) break;
                    sections[1] = 1;
                    if (byChapter)
                    {
                        equations = 0;
                        kinds.Remove("#figure"); kinds.Remove("#table"); kinds.Remove("#code");
                    }
                    blocks[block.Id] = Top();
                    break;
                }
                case "theorem":
                {
                    var kind = GetString(content, "theoremType");
                    if (string.IsNullOrEmpty(kind)) kind = "theorem";
                    if (kind.Equals("proof", StringComparison.OrdinalIgnoreCase) || kind.EndsWith('*')
                        || (content.TryGetProperty("numbered", out var tn) && tn.ValueKind == JsonValueKind.False)) break;
                    var counter = counters.CounterOf(kind);
                    var n = kinds[counter] = kinds.GetValueOrDefault(counter) + 1;
                    var number = WithinLevel(counters.TheoremWithin.GetValueOrDefault(counter), n);
                    Label(content, "theorem", number);
                    break;
                }
                case "equation":
                {
                    var (mode, numbered) = Lilia.Core.Blocks.EquationContent.ReadMode(content);
                    if (!numbered || mode == "inline") break;
                    var source = Lilia.Core.Blocks.EquationContent.ReadMathSource(content);
                    var rows = mode is "align" or "gather" || Lilia.Core.Blocks.EquationContent.HasTopLevelAlignment(source)
                        ? Math.Max(1, Regex.Matches(source, @"\\\\(?!\s*$)").Count + 1 - Regex.Matches(source, @"\\(?:nonumber|notag)\b").Count)
                        : 1;
                    var number = counters.EquationWithin is { } within ? WithinLevel(within, equations + 1) : Within(equations + 1);
                    equations += rows;
                    blocks[block.Id] = number;
                    Label(content, "equation", number);
                    break;
                }
                case "figure" or "image" or "table" or "code" or "algorithm":
                {
                    if (string.IsNullOrWhiteSpace(GetString(content, "caption"))) break;
                    var type = block.Type.ToLowerInvariant() == "image" ? "figure" : block.Type.ToLowerInvariant();
                    var n = kinds["#" + type] = kinds.GetValueOrDefault("#" + type) + 1;
                    var number = byChapter && type != "algorithm" ? Within(n) : n.ToString();
                    if (byChapter && type != "algorithm") chapters[block.Id] = Top();
                    Label(content, type, number);
                    break;
                }
            }
        }
        return (blocks, labels, chapters);
    }

    /// <summary>
    /// The counters a custom preamble sets up, for <see cref="WordNumbers"/>: what each theorem kind counts with and
    /// within which heading level, equations within a heading level, and <c>\setcounter{secnumdepth}</c>. Levels are
    /// the editor's (1 = a chapter in a chapter class, a section otherwise).
    /// </summary>
    internal sealed record PreambleCounters(
        int? EquationWithin, IReadOnlyDictionary<string, string> SharedCounter, IReadOnlyDictionary<string, int> TheoremWithin, int? SecNumDepth)
    {
        public static readonly PreambleCounters None = new(null, new Dictionary<string, string>(), new Dictionary<string, int>(), null);

        /// <summary>The counter a theorem kind steps: its own, or the one it shares.</summary>
        public string CounterOf(string kind) => SharedCounter.TryGetValue(kind, out var c) ? c : kind;

        public static PreambleCounters Read(string? preamble, bool chapterClass)
        {
            if (string.IsNullOrWhiteSpace(preamble)) return None;
            var text = Regex.Replace(preamble, @"(?<!\\)%.*$", "", RegexOptions.Multiline);
            int? Level(string unit) => unit.Trim() switch
            {
                "chapter" => chapterClass ? 1 : null,
                "section" => chapterClass ? 2 : 1,
                "subsection" => chapterClass ? 3 : 2,
                _ => null,
            };
            int? equationWithin = null;
            foreach (Match m in Regex.Matches(text, @"\\(?:numberwithin|counterwithin\*?)\s*(?:\[[^\]]*\])?\s*\{equation\}\s*\{([a-z]+)\}"))
                equationWithin = Level(m.Groups[1].Value);
            var shared = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var within = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in Regex.Matches(text, @"\\newtheorem\s*\{([^{}*]+)\}\s*(?:\[([^\]]+)\])?\s*\{[^{}]*\}\s*(?:\[([^\]]+)\])?"))
            {
                var name = m.Groups[1].Value.Trim();
                if (m.Groups[2].Success) shared[name] = shared.TryGetValue(m.Groups[2].Value.Trim(), out var root) ? root : m.Groups[2].Value.Trim();
                else if (m.Groups[3].Success && Level(m.Groups[3].Value) is { } l) within[name] = l;
            }
            int? secnumdepth = Regex.Match(text, @"\\setcounter\s*\{secnumdepth\}\s*\{(-?\d+)\}") is { Success: true } sd ? int.Parse(sd.Groups[1].Value) : null;
            return new PreambleCounters(equationWithin, shared, within, secnumdepth);
        }
    }

    private static readonly Regex CiteKeys = new(
        @"\\(?:no)?cite[a-zA-Z]*\*?(?:\[[^\]]*\]){0,2}\{(?<k>[^}]*)\}|@cite\{(?<k>[^}]*)\}|@cite\[(?<k>[^\]]*)\]",
        RegexOptions.Compiled);

    /// <summary>The keys the document's text cites (every string in its blocks but the bibliography).</summary>
    /// <summary>The cited keys, in the order they are first cited (BibTeX's order for ties).</summary>
    private static List<string> CitedKeys(IEnumerable<Block> blocks)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var keys = new List<string>();
        void Walk(JsonElement el)
        {
            switch (el.ValueKind)
            {
                case JsonValueKind.String:
                    foreach (Match m in CiteKeys.Matches(el.GetString() ?? ""))
                        foreach (var k in m.Groups["k"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                            if (seen.Add(k)) keys.Add(k);
                    break;
                case JsonValueKind.Object:
                    foreach (var p in el.EnumerateObject()) Walk(p.Value);
                    break;
                case JsonValueKind.Array:
                    foreach (var x in el.EnumerateArray()) Walk(x);
                    break;
            }
        }
        foreach (var b in blocks.Where(b => b.Type != "bibliography").OrderBy(b => b.SortOrder)) Walk(b.Content.RootElement);
        return keys;
    }

    public async Task<byte[]> ExportToDocxAsync(Guid documentId)
    {
        var exportDoc = await BuildExportDocumentAsync(documentId);
        return await _docxExportService.ExportAsync(exportDoc);
    }

    public async Task<byte[]> ExportToPdfAsync(Guid documentId)
    {
        var (pdf, _) = await ExportToPdfWithEngineAsync(documentId, null);
        return pdf;
    }

    public Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(Guid documentId, string? engineHint = null) =>
        ExportToPdfWithEngineAsync(documentId, engineHint, lookTheme: null, printSafe: false);

    public async Task<(byte[] Pdf, string Engine)> ExportToPdfWithEngineAsync(
        Guid documentId, string? engineHint, string? lookTheme, bool printSafe)
    {
        var (pdf, engine, _) = await ExportToPdfWithProblemsAsync(documentId, engineHint, lookTheme, printSafe);
        return (pdf, engine);
    }

    public async Task<(byte[] Pdf, string Engine, IReadOnlyList<string> Problems)> ExportToPdfWithProblemsAsync(
        Guid documentId, string? engineHint, string? lookTheme, bool printSafe)
    {
        // By document version first (DocumentVersions, 18 Oct): an unchanged document's PDF is
        // answered before anything is rendered or routed, and two requests at once share one export.
        // The entry keeps the engine in Log and the problems, one a line, in Aux.
        // A watermarked PDF (a document over its owner's per-document caps, 8 Dec 2026, #312) has a key of its own: the
        // same version, clean once the plan changes, mustn't be answered with it (nor the other way round).
        var watermark = _watermark is null ? null : await _watermark.TextForAsync(documentId);
        if (_versions is not null && await _versions.OfAsync(documentId) is { } version)
        {
            var key = DocumentVersions.OutputKey(version, "pdf", engineHint ?? "auto", lookTheme, printSafe ? "print-safe" : null,
                watermark is null ? null : "watermark");
            var (entry, hit) = await CompileCache.Versions.GetOrCompileAsync(key, async () =>
            {
                var (pdf, engine, problems) = await ExportToPdfUncachedAsync(documentId, engineHint, lookTheme, printSafe, watermark);
                return new CompileCache.Entry(pdf, engine, string.Join("\n", problems));
            });
            if (hit) Lilia.Core.Diagnostics.Timing.Mark("pdf.version hit");
            return (entry.Pdf, entry.Log, entry.Aux.Length == 0 ? [] : entry.Aux.Split('\n'));
        }
        return await ExportToPdfUncachedAsync(documentId, engineHint, lookTheme, printSafe, watermark);
    }

    private async Task<(byte[] Pdf, string Engine, IReadOnlyList<string> Problems)> ExportToPdfUncachedAsync(
        Guid documentId, string? engineHint, string? lookTheme, bool printSafe, string? watermark = null)
    {
        // engineHint = "typst"     → Typst only, throw if it fails
        // engineHint = "pdflatex"  → skip Typst, go straight to pdflatex
        // engineHint = "tagged"    → the accessible PDF: Typst's PDF/UA-1 for a document that compiles with Typst
        //                            and has no maths (launch-bot #259, 19 Nov 2026); else, or when Typst refuses,
        //                            LaTeX made tagged PDF/UA-2 (TaggedPdf), LuaLaTeX
        // null / "auto" / anything else → existing behavior (Typst first,
        //                                  silent fallback to pdflatex)
        var hint = (engineHint ?? "auto").Trim().ToLowerInvariant();

        // The engine the document itself asks for. Read before the Typst branch
        // because it decides whether that branch may run at all.
        var routing = Lilia.Core.Diagnostics.Timing.Measure("pdf.route");
        var engines = await _context.Documents
            .Where(d => d.Id == documentId)
            .Select(d => new { d.LatexEngine, d.PdfEngine })
            .FirstOrDefaultAsync();
        var documentEngine = engines?.LatexEngine ?? "pdflatex";
        // The document's own choice of how its PDF is made (Document.PdfEngine, 14 Nov 2026): "latex" skips Typst
        // whenever the caller didn't name an engine. A named one (the preview's switch, Export → PDF) still wins.
        // The accessible PDF follows the document's choice too (launch-bot #259): it is made the way its PDF is.
        var tagged = hint == "tagged";
        var documentWantsLatex = engines?.PdfEngine == "latex" && (hint == "auto" || tagged);

        // Typst is a different typesetting system, not a faster pdflatex. It is
        // a fair default for a document on the default engine, and it is the
        // wrong answer for one that has deliberately chosen xelatex or lualatex
        // — those choices exist to get fontspec and system fonts, which Typst
        // does not reproduce. Such a document used to be handed a Typst PDF
        // anyway, its engine setting never consulted.
        //
        // So: an explicit LaTeX engine in the query skips Typst, and so does a
        // document that has chosen a non-default engine for itself.
        // "latex" (the preview's switch, 14 Nov 2026) is LaTeX with the document's own engine (XeLaTeX for one that
        // chose it), where "pdflatex" names that engine.
        // The accessible PDF no longer goes to LaTeX by itself (launch-bot #259, 19 Nov 2026): a document Typst
        // compiles gets Typst's PDF/UA-1 below, by the same routing as its normal PDF.
        // A watermark is a LaTeX package (draftwatermark): a watermarked PDF is always LaTeX's (8 Dec 2026, #312), even when
        // Typst was named.
        var wantsLatex = hint is "pdflatex" or "xelatex" or "lualatex" or "latex" || documentWantsLatex
                         || documentEngine is "xelatex" or "lualatex" || watermark is not null;

        // This export's look (Export PDF: Look ▾ / Print-safe). Null: the document's own.
        DocumentLook? lookOverride = null;
        if (!string.IsNullOrWhiteSpace(lookTheme) || printSafe)
        {
            var stored = await _context.Documents.AsNoTracking()
                .Where(d => d.Id == documentId).Select(d => d.Look).FirstOrDefaultAsync();
            lookOverride = DocumentLook.Parse(stored).With(lookTheme, printSafe);
        }

        // And a document whose page setup Typst would ignore (PageSetupRouting), unless the caller asked
        // for Typst by name. A themed look is one of those: the theme is a LaTeX package.
        if (!wantsLatex && hint != "typst")
        {
            var setupDoc = await _context.Documents.AsNoTracking().FirstOrDefaultAsync(d => d.Id == documentId);
            if (setupDoc is not null && lookOverride is not null) setupDoc.Look = lookOverride.ToStorage();
            if (setupDoc is not null && PageSetupRouting.WhyLatex(setupDoc) is not null) wantsLatex = true;
            // …and content Typst would print wrong (ContentRouting, MCP-80).
            if (!wantsLatex && ContentRouting.WhyLatex((await _context.Blocks.AsNoTracking().Where(b => b.DocumentId == documentId)
                    .Select(b => new { b.Type, b.Content }).ToListAsync()).Select(b => (b.Type, b.Content.RootElement))) is not null)
                wantsLatex = true;
        }

        routing.Dispose();
        if (!wantsLatex && tagged)
        {
            // The accessible PDF of a document that compiles with Typst (launch-bot #259, 19 Nov 2026): Typst's
            // PDF/UA-1, in under a second, looking like the document's own PDF. LaTeX's tagged PDF/UA-2 took a minute
            // or more and looked like the LaTeX PDF. A document with maths, or one Typst refuses as PDF/UA-1, keeps
            // the LaTeX path below.
            TypstAccessiblePdf? accessible;
            using (Lilia.Core.Diagnostics.Timing.Measure("pdf.typst-ua"))
                accessible = await _previewRender.TryAccessibleTypstPdfAsync(documentId);
            if (accessible?.Pdf is { Length: > 0 } uaPdf)
                return (uaPdf, "typst", []);
            _logger.LogInformation("[Export] Accessible PDF of {DocumentId} goes to LaTeX: {Why}",
                documentId, accessible?.WhyLatex ?? "Typst gave no answer");
        }
        else if (!wantsLatex)
        {
            // Phase 2 step 9 — Typst-first preview path. Sub-second compile
            // when it works; on any failure we silently fall through to the
            // existing pdflatex pipeline below (unless caller asked for
            // typst-only). Telemetry on every fallback is recorded inside
            // TryTypstPdfAsync so we see real-world coverage gaps.
            byte[]? typstPdf;
            using (Lilia.Core.Diagnostics.Timing.Measure("pdf.typst"))
                typstPdf = await _previewRender.TryTypstPdfAsync(documentId);
            if (typstPdf is not null && typstPdf.Length > 0)
            {
                return (typstPdf, "typst", []);
            }
            if (hint == "typst")
            {
                throw new InvalidOperationException(
                    "Typst engine could not produce a PDF for this document. " +
                    "Try the pdflatex engine instead.");
            }
        }

        // pdflatex fallback — go through LaTeXExportService so PDF uses the
        // same preamble builder as the ZIP export — single source of truth
        // for class/options/packages filtering and the journal shims.
        var opts = new LaTeXExportOptions
        {
            Structure = "single",
            // The figures have to be in the project for the compile to find
            // them. With this false the PDF printed "[Missing figure: ...]" —
            // the \IfFileExists fallback around every \includegraphics — for
            // every image in the document.
            IncludeImages = true,
            DocumentClass = "article",
            // No FontSize / PaperSize: the document's own (they overrode it, so every LaTeX PDF was 11pt A4).
            // Compiled here: a theme this server cannot print fails the export with a message.
            CompileHere = true,
            LookOverride = lookOverride,
            Tagged = tagged,
        };
        Stream projectStream;
        using (Lilia.Core.Diagnostics.Timing.Measure("pdf.project"))
            projectStream = await _latexExportService.ExportToZipAsync(documentId, opts);
        using var archive = new System.IO.Compression.ZipArchive(projectStream, System.IO.Compression.ZipArchiveMode.Read);
        var mainEntry = archive.Entries.FirstOrDefault(e => e.Name == "main.tex");
        if (mainEntry == null)
            throw new InvalidOperationException("Generated LaTeX project has no main.tex");
        using var reader = new System.IO.StreamReader(mainEntry.Open());
        // The bibliography is built inside the compile: references.bib is written beside main.tex with
        // the figures, and BibTeX runs after pass 1 (BibliographyPasses). It was a compile of its own,
        // pasted in as a .bbl first: one more TeX run on every PDF with references (LTX-110, 18 Oct).
        var latex = await reader.ReadToEndAsync();
        // Tolerant mode — body errors produce a partial PDF instead of 500.
        // Preamble errors still surface (no PDF file generated → exception).
        // Compile with the engine the document asks for. This passed no engine
        // at all, so a document set to xelatex or lualatex was compiled with
        // pdflatex regardless — silently, and with different output for anything
        // relying on fontspec or a system font. An explicit ?engine= wins; every
        // other hint ("auto", "typst") falls back to the document's own setting.
        var engine = hint is "xelatex" or "lualatex" or "pdflatex" ? hint : documentEngine;
        // …except Chinese, Japanese or Korean text, which the exporter sets with xeCJK: XeTeX only (MCP-26).
        var detected = EngineDetector.Detect(latex);
        if (detected == LatexEngine.Xelatex) engine = "xelatex";
        // …and fontspec (a document language whose script needs Unicode faces) on a pdflatex document,
        // or what only LuaLaTeX runs (Arabic and Hebrew's bidi=basic): LuaLaTeX (DocumentLanguage).
        else if (EngineDetector.RequiresLua(latex) || (detected == LatexEngine.Lualatex && engine == "pdflatex")) engine = "lualatex";

        if (tagged)
        {
            // XeLaTeX (Chinese, Japanese, Korean) has no tagging: say so rather than hand back an untagged PDF.
            if (engine == "xelatex")
                throw new TaggedPdfUnavailableException("An accessible PDF isn't available yet for a document with Chinese, Japanese or Korean text.");
            // The language as the export resolved it ("auto" is detected from the text: DocumentLanguage).
            var doc = await _context.Documents.AsNoTracking().Include(d => d.Blocks).FirstAsync(d => d.Id == documentId);
            var made = TaggedPdf.Apply(latex, DocumentLanguage.For(doc).Code, doc.Title, _unicodeMaths);
            latex = made.Latex;
            engine = TaggedPdf.Engine;
            // Each formula's words as its /Alt, beside its MathML (13 Dec 2026): "a over b", not glyph soup for a reader that
            // reads the text layer (NVDA with Edge). Export:SpokenMathAlt=false turns it off.
            if (_mathSpeech is not null)
                using (Lilia.Core.Diagnostics.Timing.Measure("pdf.speech"))
                    latex = (await _mathSpeech.AddAsync(latex, DocumentLanguage.For(doc).Code, doc.CustomPreamble)).Latex;
            _logger.LogInformation("[Export] Accessible PDF of {DocumentId}: left out {Dropped}; used but not yet tagged by LaTeX: {Untaggable}",
                documentId, string.Join(", ", made.Dropped), made.Untaggable.Count == 0 ? "none" : string.Join(", ", made.Untaggable));
        }

        // Last, after the accessible PDF's changes: on every page, under the text (LatexWatermark).
        latex = LatexWatermark.Apply(latex, watermark);

        byte[] pdflatexPdf;
        string? aux;
        IReadOnlyList<string> problems;
        // Marked with its document: the compile starts from what this document's last one left (PassState),
        // so an edit that moves no reference needs one LaTeX pass instead of two (16 Nov 2026).
        Task<(byte[] Pdf, string? Aux, IReadOnlyList<string> Problems)> Compile(string source) =>
            _latexRenderService.RenderToPdfTolerantWithProblemsAsync(
                source, timeout: tagged ? TaggedPdf.PassTimeoutSeconds : PassTimeoutSeconds(source.Length), engine: engine,
                materialiseAssets: dir => WriteProjectAssetsAsync(archive, dir));
        // The accessible PDF with the Unicode maths font, else without it (13 Dec 2026): a document whose maths packages
        // don't go with unicode-math still gets its accessible PDF, as before that font, rather than an error.
        var unicodeMaths = tagged && TaggedPdf.HasUnicodeMaths(latex);
        using (PassState.ForDocument(documentId))
        using (Lilia.Core.Diagnostics.Timing.Measure("pdf.compile"))
        {
            try
            {
                (pdflatexPdf, aux, problems) = await Compile(latex);
            }
            catch (LatexCompileException failed) when (unicodeMaths)
            {
                _logger.LogWarning("[Export] Accessible PDF of {DocumentId} failed with the Unicode maths font ({Error}); compiling with the Type 1 maths fonts",
                    documentId, failed.Message.Split('\n').Skip(1).FirstOrDefault());
                (pdflatexPdf, aux, problems) = await Compile(TaggedPdf.WithoutUnicodeMaths(latex));
                unicodeMaths = false;
            }
            // A LaTeX error (not text cut off a page): perhaps the font's, so once more without it, and the fewer errors win.
            if (unicodeMaths && problems.Any(p => !p.StartsWith(LaTeXRenderService.TextCutOffProblem, StringComparison.Ordinal)))
            {
                var plain = await Compile(TaggedPdf.WithoutUnicodeMaths(latex));
                if (plain.Problems.Count < problems.Count)
                {
                    _logger.LogWarning("[Export] Accessible PDF of {DocumentId}: {With} problems with the Unicode maths font, {Without} without; kept the Type 1 maths fonts",
                        documentId, problems.Count, plain.Problems.Count);
                    (pdflatexPdf, aux, problems) = plain;
                }
            }
        }
        using (Lilia.Core.Diagnostics.Timing.Measure("pdf.labels"))
            await KeepLabelNumbersAsync(documentId, aux);
        return (pdflatexPdf, engine, problems);
    }

    /// <summary>
    /// A LaTeX pass's time for a document of <paramref name="chars"/> characters of LaTeX (4 Dec 2026): 60 s, plus a second
    /// per 25,000 characters, at most 300 s. War and Peace (about 3.3 MB) ran past a flat 60 s and the PDF was a 500
    /// "Process timed out after 60s"; a download that long is a job (ExportController, 202 while it runs).
    /// </summary>
    internal static int PassTimeoutSeconds(int chars) => Math.Clamp(60 + chars / 25_000, 60, 300);

    /// <summary>
    /// Keep the number every label got in this compile, dated, so the
    /// references panel can show them without compiling again — the numbers in
    /// the panel are then the ones in the PDF the author is looking at.
    ///
    /// <para>Best effort. The PDF is what was asked for; failing to record a
    /// by-product must never fail the export. And a compile that produced no
    /// labels leaves the last good numbers in place rather than blanking them,
    /// because the date beside them already says how old they are.</para>
    /// </summary>
    internal async Task KeepLabelNumbersAsync(Guid documentId, string? aux)
    {
        try
        {
            var stored = LabelNumbers.FromAux(aux);
            if (stored is null) return;

            // One statement, no tracked entity: the preview asks for its PDF twice at once, and the
            // second save of a loaded document failed its concurrency check on every export (18 Oct).
            var now = DateTime.UtcNow;
            await _context.Documents.Where(d => d.Id == documentId)
                .ExecuteUpdateAsync(u => u.SetProperty(d => d.LabelNumbers, stored).SetProperty(d => d.LabelNumbersAt, now));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "[Export] could not keep label numbers for {DocumentId}", documentId);
        }
    }

    /// <summary>
    /// Write everything the project needs beside main.tex into the compile
    /// directory — figures above all.
    ///
    /// <para>Each entry is streamed from the archive straight to disk, so a
    /// paper with a dozen images never holds a dozen images in memory. The .tex
    /// is skipped: the caller passes it separately. references.bib goes with the
    /// rest, for the BibTeX run inside the compile.</para>
    ///
    /// <para>Entry names are checked against the destination even though this
    /// archive is one we generated ourselves. A zip that can write outside its
    /// own directory is a classic, and the check costs nothing.</para>
    /// </summary>
    private async Task WriteProjectAssetsAsync(
        System.IO.Compression.ZipArchive archive, string destinationDir)
    {
        var root = Path.GetFullPath(destinationDir);

        foreach (var entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.Name)) continue;               // directory
            if (entry.FullName.EndsWith(".tex", StringComparison.OrdinalIgnoreCase)) continue;

            var target = Path.GetFullPath(Path.Combine(root, entry.FullName));
            if (!target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            {
                _logger.LogWarning("[Export] Skipping archive entry outside the project: {Entry}",
                    entry.FullName);
                continue;
            }

            var dir = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            await using var source = entry.Open();
            await using var file = File.Create(target);
            await source.CopyToAsync(file);
        }
    }

    private async Task<ExportBlock?> ConvertBlockAsync(Block block, int? theoremNumber)
    {
        var content = block.Content.RootElement;

        // If content is a plain string, wrap it as a paragraph
        if (content.ValueKind == JsonValueKind.String)
        {
            return new ExportBlock
            {
                Type = "paragraph",
                Content = new ExportBlockContent
                {
                    Text = content.GetString() ?? "",
                    RichText = ParseInlineFormatting(content.GetString() ?? "", _labelNumber)
                }
            };
        }

        var type = block.Type.ToLowerInvariant();

        // Handle legacy aliases
        type = type switch
        {
            "quote" => "blockquote",
            "image" => "figure",
            "divider" => "pagebreak",
            _ => type
        };

        return type switch
        {
            "paragraph" => ConvertParagraphBlock(content),
            "heading" => ConvertHeadingBlock(content),
            "equation" => ConvertEquationBlock(content),
            "code" => ConvertCodeBlock(content),
            "list" => ConvertListBlock(content),
            "table" => ConvertTableBlock(content),
            "figure" => await ConvertFigureBlockAsync(content, block.DocumentId),
            "blockquote" => ConvertBlockquoteBlock(content),
            "theorem" => ConvertTheoremBlock(content, theoremNumber),
            // Front and back matter: a preface, a dedication, an appendix (MCP-105: printed as text
            // without their title).
            "frontmatter" or "backmatter" => ConvertMatterBlock(content),
            "abstract" => ConvertAbstractBlock(content),
            "pagebreak" => ConvertPageBreakBlock(),
            "tableofcontents" => ConvertTableOfContentsBlock(content),
            "algorithm" => ConvertAlgorithmBlock(content),
            "callout" => ConvertCalloutBlock(content),
            "footnote" => ConvertFootnoteBlock(content),
            // CV blocks (the document sweep, 15 Nov 2026): a CV exported to Word came out as its title and date only,
            // every CV block falling through to an empty paragraph. Written as the HTML export writes them.
            "personalInfo" or "personalinfo" => ConvertPersonalInfoBlock(content),
            "cvSection" or "cvsection" => new ExportBlock { Type = "heading", Content = new ExportBlockContent { Text = GetString(content, "title").Trim(), Level = 2 } },
            "cvEntry" or "cventry" => ConvertCvEntryBlock(content),
            "photo" => await ConvertPhotoBlockAsync(content, block.DocumentId),
            // Passed through, not dropped. This returned null for "handled at
            // document level" — and no document level handled it, so the block
            // never reached the exporter and every Word export came out with no
            // References section (2026-09-09). The entries themselves were
            // being loaded and mapped onto ExportDocument.Bibliography the
            // whole time; only the block that marks where they go was missing.
            "bibliography" => new ExportBlock { Type = "bibliography" },
            // The title block carries the paper's title, author and date. It
            // had no case at all, so it fell through to null and every Word
            // export came out untitled and unattributed — a 24-block paper
            // exported starting at its abstract, with its author nowhere in the
            // file (2026-09-09).
            "title" => ConvertTitleBlock(content),
            _ => ConvertParagraphBlock(content) // fallback
        };
    }

    internal ExportBlock ConvertTitleBlock(JsonElement content) => new()
    {
        Type = "title",
        Content = new ExportBlockContent
        {
            // Read as the PDF reads them: \and between authors is a comma (13 Oct sweep, LTX-56).
            Text = ProseLatex.PlainForWord(GetString(content, "title"), _labelNumber),
            // Inline maths in the title as a Word equation, as the LaTeX export keeps it (4 Dec 2026, after API #751).
            CaptionRichText = TitleRuns(GetString(content, "title")),
            Author = ProseLatex.PlainForWord(Regex.Replace(GetString(content, "author"), @"\s*\\and\b\s*", ", "), _labelNumber),
            DateText = TitleDate(content, _labelNumber),
        }
    };

    /// <summary>
    /// A title's runs when it holds inline maths by the rule every export reads a title with (<see cref="TitleMaths"/>,
    /// API #751): its words read as a paragraph's, each formula a Word equation. Null for a title without maths, which
    /// stays one plain run. "Costs $5" has no formula.
    /// </summary>
    private List<ExportRichTextSpan>? TitleRuns(string? title)
    {
        var parts = TitleMaths.Split(title);
        if (!parts.Any(p => p.IsMaths)) return null;
        var spans = new List<ExportRichTextSpan>();
        foreach (var (text, isMaths) in parts)
        {
            if (isMaths) spans.Add(new ExportRichTextSpan { Text = text, Equation = ProseLatex.MathForWord(text) });
            else spans.AddRange(ParseInlineFormatting(text, _labelNumber).Where(s => s.Equation is not null || s.Footnote is not null || s.Text.Length > 0));
        }
        return spans;
    }

    /// <summary>
    /// The title block's date as Word prints it. dateMode "none" (an imported \date{}) prints no date, as the PDF does
    /// (LaTeXExportService.AppendTitleMeta): Word printed today's date from a stored "\today" (launch-bot #154, 18 Nov 2026).
    /// </summary>
    internal static string TitleDate(JsonElement content, Func<string, string?>? labelNumber = null) =>
        GetString(content, "dateMode") == "none" ? "" : ProseLatex.PlainForWord(GetString(content, "date"), labelNumber);

    /// <summary>
    /// A column's chosen alignment for Word: "center" or "right", else null (left, decimal and automatic print left).
    /// Word cells had no alignment while the PDF centred and right-aligned them (launch-bot #199, 18 Nov 2026).
    /// </summary>
    private static string? ColumnAlignAt(JsonElement content, int col)
    {
        if (content.ValueKind != JsonValueKind.Object) return null;
        var prop = content.TryGetProperty("columnAlign", out var ca) && ca.ValueKind == JsonValueKind.Array ? ca
            : content.TryGetProperty("alignments", out var al) && al.ValueKind == JsonValueKind.Array ? al : default;
        if (prop.ValueKind != JsonValueKind.Array || col >= prop.GetArrayLength()) return null;
        return (prop[col].ValueKind == JsonValueKind.String ? prop[col].GetString() : null)?.Trim().ToLowerInvariant() switch
        {
            "c" or "center" or "centre" => "center",
            "r" or "right" => "right",
            _ => null,
        };
    }

    private ExportBlock ConvertParagraphBlock(JsonElement content)
    {
        // Content may be a string (legacy) or an object with a "text" property
        var text = content.ValueKind == JsonValueKind.String
            ? content.GetString() ?? ""
            : GetString(content, "text");
        return new ExportBlock
        {
            Type = "paragraph",
            Content = new ExportBlockContent
            {
                Text = text,
                RichText = MapRichText(content, text),
                Alignment = Lilia.Engines.RenderService.ParagraphAlign(content),
            }
        };
    }

    /// <summary>
    /// The spans a paragraph is actually made of.
    ///
    /// <para>This used to be <c>ParseInlineFormatting(text)</c> unconditionally,
    /// which re-derived the formatting from the plain-text rendering and threw
    /// away the <c>richText</c> the editor had stored. Bold, italic, links,
    /// colour and highlight authored in Lilia all arrived in Word as plain
    /// text (2026-09-09).</para>
    ///
    /// <para>Stored spans win when present. Inline maths is still expanded
    /// inside each of them, carrying that span's marks onto the pieces, so a
    /// bold sentence containing <c>$x$</c> stays bold on both sides of the
    /// equation.</para>
    /// </summary>
    // Not static: references and citations take their numbers (_labelNumber); a paragraph printed
    // "Equation ([eq:x])" and "[key]" while lists and tables printed numbers (MCP-96, MCP-98).
    private List<ExportRichTextSpan> MapRichText(JsonElement content, string text)
    {
        if (content.ValueKind != JsonValueKind.Object
            || !content.TryGetProperty("richText", out var stored)
            || stored.ValueKind != JsonValueKind.Array
            || stored.GetArrayLength() == 0)
        {
            return ParseInlineFormatting(text, _labelNumber);
        }

        var spans = new List<ExportRichTextSpan>();

        foreach (var element in stored.EnumerateArray())
        {
            if (element.ValueKind != JsonValueKind.Object) continue;

            var spanText = GetString(element, "text");
            var marks = new ExportRichTextSpan
            {
                Bold = GetBool(element, "bold", false),
                Italic = GetBool(element, "italic", false),
                Underline = GetBool(element, "underline", false),
                Strikethrough = GetBool(element, "strikethrough", false),
                Superscript = GetBool(element, "superscript", false),
                Subscript = GetBool(element, "subscript", false),
                Color = NullIfEmpty(GetString(element, "color")),
                Highlight = NullIfEmpty(GetString(element, "highlight")),
                Link = NullIfEmpty(GetString(element, "link")),
                FontSize = NullIfEmpty(GetString(element, "fontSize")),
                FontFamily = NullIfEmpty(GetString(element, "fontFamily")),
            };

            // An explicit equation on the span needs no further parsing.
            var explicitEquation = NullIfEmpty(GetString(element, "equation"));
            if (explicitEquation != null)
            {
                spans.Add(WithMarks(marks, spanText, explicitEquation));
                continue;
            }

            if (string.IsNullOrEmpty(spanText)) continue;

            foreach (var piece in ParseInlineFormatting(spanText, _labelNumber))
            {
                // A \footnote in the span stays a footnote (17 Nov 2026, launch-bot #157).
                var withMarks = WithMarks(marks, piece.Text, piece.Equation);
                withMarks.Footnote = piece.Footnote;
                spans.Add(withMarks);
            }
        }

        return spans.Count > 0 ? spans : ParseInlineFormatting(text, _labelNumber);
    }

    private static string? NullIfEmpty(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value;

    private static ExportRichTextSpan WithMarks(
        ExportRichTextSpan marks, string text, string? equation) => new()
    {
        Text = text,
        Equation = equation,
        Bold = marks.Bold,
        Italic = marks.Italic,
        Underline = marks.Underline,
        Strikethrough = marks.Strikethrough,
        Superscript = marks.Superscript,
        Subscript = marks.Subscript,
        Color = marks.Color,
        Highlight = marks.Highlight,
        Link = marks.Link,
        FontSize = marks.FontSize,
        FontFamily = marks.FontFamily,
    };

    private static ExportBlock CvParagraph(List<ExportRichTextSpan> spans) => new()
    {
        Type = "paragraph",
        Content = new ExportBlockContent { Text = string.Concat(spans.Select(x => x.Text)), RichText = spans },
    };

    private static ExportBlock ConvertPersonalInfoBlock(JsonElement content)
    {
        var spans = new List<ExportRichTextSpan>();
        void Line(string text, bool bold = false, bool italic = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (spans.Count > 0) spans.Add(new ExportRichTextSpan { Text = "\n" });
            spans.Add(new ExportRichTextSpan { Text = text.Trim(), Bold = bold, Italic = italic });
        }
        Line(GetString(content, "name"), bold: true);
        Line(GetString(content, "headline"), italic: true);
        Line(string.Join(" · ", Lilia.Engines.RenderService.CvContact(content)));
        return CvParagraph(spans);
    }

    private static ExportBlock ConvertCvEntryBlock(JsonElement content)
    {
        var spans = new List<ExportRichTextSpan>();
        var role = GetString(content, "role").Trim();
        if (role.Length > 0) spans.Add(new ExportRichTextSpan { Text = role, Bold = true });
        var org = GetString(content, "org").Trim();
        var location = GetString(content, "location").Trim();
        var period = GetString(content, "period").Trim();
        var head = new System.Text.StringBuilder();
        if (org.Length > 0) head.Append(role.Length > 0 ? ", " : "").Append(org);
        if (location.Length > 0) head.Append(role.Length + org.Length > 0 ? " — " : "").Append(location);
        if (period.Length > 0) head.Append(role.Length + org.Length + location.Length > 0 ? $" ({period})" : period);
        if (head.Length > 0) spans.Add(new ExportRichTextSpan { Text = head.ToString() });
        void Line(string text, bool italic = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (spans.Count > 0) spans.Add(new ExportRichTextSpan { Text = "\n" });
            spans.Add(new ExportRichTextSpan { Text = text.Trim(), Italic = italic });
        }
        Line(GetString(content, "highlight"), italic: true);
        Line(GetString(content, "description"));
        Line(string.Join(", ", Lilia.Engines.RenderService.CvTech(content)));
        return CvParagraph(spans);
    }

    /// <summary>A CV photo, as a figure without caption, at the block's size (pixels, 64 by default).</summary>
    private async Task<ExportBlock> ConvertPhotoBlockAsync(JsonElement content, Guid documentId)
    {
        var figure = await ConvertFigureBlockAsync(content, documentId);
        if (figure.Content.Image is { } image)
        {
            var size = content.TryGetProperty("size", out var sz) && sz.ValueKind == JsonValueKind.Number && sz.TryGetDouble(out var px) ? px : 64;
            var aspect = image.Width is > 0 && image.Height is > 0 ? image.Height.Value / image.Width.Value : 1;
            image.Width = Math.Clamp(size, 24, 300) * 1.5;
            image.Height = image.Width * aspect;
        }
        return figure;
    }

    private ExportBlock ConvertHeadingBlock(JsonElement content)
    {
        var text = GetString(content, "text");
        var level = GetInt(content, "level", 1);
        level = Math.Clamp(level, 1, 6);

        var plain = ProseLatex.PlainForWord(HeadingAnchor.WithoutTypedNumber(text), _labelNumber);
        return new ExportBlock
        {
            Type = "heading",
            Content = new ExportBlockContent
            {
                // Numbered as the PDF numbers it, so "Section 2" in the text finds "2 Methods" (MCP-96).
                Text = _currentBlockNumber is { } n ? $"{n} {plain}" : plain,
                Level = level
            }
        };
    }

    private ExportBlock ConvertEquationBlock(JsonElement content)
    {
        // "source" is the current key and "latex" the legacy one — the same
        // order DocxExportService.ConvertEquation coalesces in, and says so in
        // its own comment. This read "latex" then "text" and never "source", so
        // an equation block saved by the current editor arrived with nothing in
        // it and exported to Word as an italic "[]" (2026-09-09).
        // ReadMathSource (6 Nov 2026): a matrix or cases stored as the mode keeps its environment.
        var latex = Lilia.Core.Blocks.EquationContent.ReadMathSource(content);
        if (string.IsNullOrEmpty(latex))
            latex = GetString(content, "text");

        var displayMode = GetBool(content, "displayMode", true);

        return new ExportBlock
        {
            Type = "equation",
            Content = new ExportBlockContent
            {
                Latex = AsWordDisplay(ProseLatex.MathForWord(latex)),
                DisplayMode = displayMode,
                // "(3)" at the right margin, as the PDF prints it; Word's equations had no number (MCP-96).
                EquationNumber = _currentBlockNumber,
                EquationRows = NumberedRows(content, latex, _currentBlockNumber),
            }
        };
    }

    /// <summary>
    /// A numbered align or gather has a number per row in the PDF, and the numbering pass above counts
    /// them all; Word printed the first one only, so the next equation's number seemed to skip
    /// (8 Nov 2026, the launch bot's issue 44). Null for a single row, an unnumbered block or a
    /// non-numeric number: one paragraph, as before.
    /// </summary>
    internal static List<ExportEquationRow>? NumberedRows(JsonElement content, string latex, string? firstNumber)
    {
        if (!int.TryParse(firstNumber, out var next)) return null;
        var (mode, numbered) = Lilia.Core.Blocks.EquationContent.ReadMode(content);
        if (!numbered || !(mode is "align" or "gather" || Lilia.Core.Blocks.EquationContent.HasTopLevelAlignment(latex))) return null;
        var rows = Lilia.Core.Blocks.EquationContent.SplitRows(latex);
        if (rows.Count(r => r.Numbered) < 2) return null;
        return rows.Select(r => new ExportEquationRow
        {
            Latex = AsWordDisplay(ProseLatex.MathForWord(r.Latex)),
            Number = r.Numbered ? (next++).ToString() : null,
        }).ToList();
    }

    /// <summary>
    /// A multi-line body (<c>a &amp;= b \\ c &amp;= d</c>, what an align or gather block stores) as
    /// one aligned display. Word's converter stopped at the first <c>\\</c>, so an align* kept
    /// only its first line (MCP-94, run 3).
    /// </summary>
    internal static string AsWordDisplay(string latex)
    {
        if (string.IsNullOrWhiteSpace(latex)) return latex;
        if (!Lilia.Core.Blocks.EquationContent.HasTopLevelAlignment(latex) && !HasTopLevelRowBreak(latex)) return latex;
        var body = Regex.Replace(latex.Trim(), @"\\\\\s*$", "");
        return $"\\begin{{aligned}}{body}\\end{{aligned}}";
    }

    private static bool HasTopLevelRowBreak(string s)
    {
        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '\\') continue;
            if (string.CompareOrdinal(s, i, @"\begin{", 0, 7) == 0) { depth++; i += 6; continue; }
            if (string.CompareOrdinal(s, i, @"\end{", 0, 5) == 0) { if (depth > 0) depth--; i += 4; continue; }
            if (i + 1 < s.Length && s[i + 1] == '\\' && depth == 0) return true;
            i++;
        }
        return false;
    }

    private ExportBlock ConvertCodeBlock(JsonElement content)
    {
        var code = GetString(content, "code");
        if (string.IsNullOrEmpty(code))
            code = GetString(content, "text");

        return new ExportBlock
        {
            Type = "code",
            Content = new ExportBlockContent
            {
                Code = code,
                Language = GetString(content, "language"),
                Caption = ProseLatex.PlainForWord(GetString(content, "caption"), _labelNumber),
                CaptionRichText = CaptionRuns(GetString(content, "caption")),
            }
        };
    }

    private ExportBlock ConvertListBlock(JsonElement content)
    {
        // One reading of kind / listType / ordered for every emitter (ListKind): "numbered" and
        // kind "description" were lost here (MCP-95, MCP-99).
        var listType = ListKind.Of(content) switch
        {
            ListKind.Numbered => "ordered",
            ListKind.Description => "description",
            _ => "bullet",
        };

        var items = new List<ExportListItem>();
        if (content.TryGetProperty("items", out var itemsEl) && itemsEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in itemsEl.EnumerateArray())
            {
                items.Add(ConvertListItem(item));
            }
        }

        return new ExportBlock
        {
            Type = "list",
            Content = new ExportBlockContent
            {
                Items = items,
                ListType = listType,
                // The label style and first number: Word showed "1. 2." for "(III), (IV)" (MCP-117).
                LabelFormat = content.TryGetProperty("labelFormat", out var lf) && lf.ValueKind == JsonValueKind.String ? lf.GetString() : null,
                Start = content.TryGetProperty("start", out var st) && st.TryGetInt32(out var n) && n > 0 ? n : null,
            }
        };
    }

    private ExportListItem ConvertListItem(JsonElement item)
    {
        string text;
        if (item.ValueKind == JsonValueKind.String)
        {
            text = item.GetString() ?? "";
        }
        else if (item.ValueKind == JsonValueKind.Object)
        {
            text = GetString(item, "text");
            if (string.IsNullOrEmpty(text) && item.TryGetProperty("richText", out var rt) && rt.ValueKind == JsonValueKind.Array)
            {
                var parts = new List<string>();
                foreach (var span in rt.EnumerateArray())
                {
                    if (span.TryGetProperty("text", out var st))
                        parts.Add(st.GetString() ?? "");
                }
                text = string.Join("", parts);
            }
        }
        else
        {
            text = "";
        }

        // A description item: {text: term, description}.
        var description = item.ValueKind == JsonValueKind.Object ? GetString(item, "description") : "";
        var exportItem = new ExportListItem
        {
            Text = text,
            RichText = ParseInlineFormatting(text, _labelNumber),
            Description = string.IsNullOrEmpty(description) ? null : ParseInlineFormatting(description, _labelNumber),
        };

        if (item.ValueKind == JsonValueKind.Object &&
            item.TryGetProperty("children", out var children) &&
            children.ValueKind == JsonValueKind.Array &&
            children.GetArrayLength() > 0)
        {
            exportItem.Children = new List<ExportListItem>();
            exportItem.ChildrenOrdered = ListItemKind.ChildrenOrderedOrNull(item);
            foreach (var child in children.EnumerateArray())
            {
                exportItem.Children.Add(ConvertListItem(child));
            }
        }

        return exportItem;
    }

    internal ExportBlock ConvertTableBlock(JsonElement content)
    {
        var hasHeader = GetBool(content, "hasHeader", true);

        // The editor stores a table as { headers: [...], rows: [[...]] } — the
        // column headings live in their own array, not as the first entry of
        // rows. Only "rows" was read, so every real table exported to Word with
        // its header row missing (2026-09-09).
        // A header row whose cells are all empty (headers: ["", ""]) is dropped and every row is data, as in the PDF and
        // the EPUB since API #749 (RenderService.IsEmptyHeaderRow: no text, note, column unit or group header). Word
        // dropped the row and promoted the first row of data to the header (4 Dec 2026). A table with no headers array
        // still reads its first row as the header.
        JsonElement? headers = null;
        var headersPresent = false;
        if (content.ValueKind == JsonValueKind.Object && content.TryGetProperty("headers", out var headersEl)
            && headersEl.ValueKind == JsonValueKind.Array && headersEl.GetArrayLength() > 0)
        {
            headersPresent = true;
            if (!RenderService.IsEmptyHeaderRow(content, headersEl)) headers = headersEl;
        }
        if (headersPresent && headers is null) hasHeader = false;
        var bodyRows = content.ValueKind == JsonValueKind.Object && content.TryGetProperty("rows", out var rowsEl) && rowsEl.ValueKind == JsonValueKind.Array
            ? rowsEl.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Array).ToList()
            : [];
        if (headers is not null) hasHeader = true;

        // MCP-93 (run 3): cells written as objects ({"content": …, "rowspan": 2}) exported empty —
        // only {text} was read — and rows came out ragged, with no spans, notes or group headers.
        // The grid is built as the LaTeX emitter builds it (RenderService table path, TableLayout).
        static int Span(JsonElement cell, string name) =>
            cell.ValueKind == JsonValueKind.Object && cell.TryGetProperty(name, out var v) && v.TryGetInt32(out var n) && n > 1 ? n : 1;
        var stored = (headers is { } hd ? new[] { hd } : []).Concat(bodyRows).ToList();
        var colCount = stored.Count == 0 ? 0 : stored.Max(r => r.EnumerateArray().Sum(c => Span(c, "colspan")));
        var layout = TableLayout.Read(content, colCount, headers is not null);

        var rows = new List<List<ExportTableCell>>();
        var covered = new Dictionary<(int Row, int Col), int>();
        for (var g = 0; g < stored.Count; g++)
        {
            var isHeader = headers is not null && g == 0;
            var layoutRow = headers is null ? g : g - 1;
            var row = new List<ExportTableCell>();
            var col = 0;
            void FillCovered()
            {
                while (col < colCount && covered.TryGetValue((g, col), out var span))
                {
                    row.Add(new ExportTableCell { MergedAbove = true, ColSpan = span });
                    col += span;
                }
            }
            var ci = 0;
            foreach (var cell in stored[g].EnumerateArray())
            {
                var index = ci++;
                FillCovered();
                if (col >= colCount) break;
                var text = TableColumnFormat.CellText(cell);
                var colspan = Math.Min(Span(cell, "colspan"), colCount - col);
                var rowspan = Span(cell, "rowspan");
                var rich = ParseInlineFormatting(text, _labelNumber) ?? [];
                if (layout.MarkAt(isHeader ? -1 : layoutRow, index) is { } mark)
                    rich.Add(new ExportRichTextSpan { Text = mark, Superscript = true });
                row.Add(new ExportTableCell
                {
                    Text = ProseLatex.PlainForWord(text, _labelNumber),
                    RichText = rich.Count > 0 ? rich : null,
                    ColSpan = colspan,
                    RowSpan = Math.Min(rowspan, stored.Count - g),
                    Align = ColumnAlignAt(content, col),
                });
                for (var k = 1; k < rowspan && g + k < stored.Count; k++) covered[(g + k, col)] = colspan;
                col += colspan;
            }
            // A short row is padded to the table's width, or Word shifts its cells under the wrong columns.
            while (col < colCount)
            {
                FillCovered();
                if (col >= colCount) break;
                row.Add(new ExportTableCell());
                col++;
            }
            rows.Add(row);
        }

        // Group headers: a row above the header, each label over its columns.
        var headerRows = headers is not null || hasHeader ? 1 : 0;
        if (headers is not null && layout.Groups.Count > 0)
        {
            var groupRow = new List<ExportTableCell>();
            var col = 0;
            foreach (var group in layout.Groups)
            {
                for (; col < group.Start; col++) groupRow.Add(new ExportTableCell());
                groupRow.Add(new ExportTableCell { Text = ProseLatex.PlainForWord(group.Label, _labelNumber), RichText = ParseInlineFormatting(group.Label, _labelNumber), ColSpan = group.Span });
                col += group.Span;
            }
            for (; col < colCount; col++) groupRow.Add(new ExportTableCell());
            rows.Insert(0, groupRow);
            headerRows = 2;
        }

        return new ExportBlock
        {
            Type = "table",
            Content = new ExportBlockContent
            {
                Rows = rows,
                HasHeader = hasHeader,
                HeaderRows = headerRows,
                TableNotes = layout.HasNotes ? layout.Notes.Select(n => (n.Mark, ProseLatex.PlainForWord(n.Text, _labelNumber))).ToList() : null,
                // Dropped until 26 Sep: every other export printed the table's
                // caption; the .docx had none.
                Caption = ProseLatex.PlainForWord(GetString(content, "caption"), _labelNumber),
                CaptionRichText = CaptionRuns(GetString(content, "caption")),
            }
        };
    }

    private async Task<ExportBlock> ConvertFigureBlockAsync(JsonElement content, Guid documentId)
    {
        var src = GetString(content, "src");
        var alt = GetString(content, "alt");
        var caption = GetString(content, "caption");
        // Read as LaTeX reads it (a fraction, 95 or "95%"): GetDouble() threw on "50%", so the Word export of such a
        // figure answered 500 (the document sweep, A-029, 15 Nov 2026), and a stored 95 made a 47,500 px image.
        var width = Lilia.Engines.FigureWidth.Fraction(content);

        ExportImageData? imageData = null;

        // An image object carrying base64 directly — what an upload produces.
        // Checked before the URL path so an embedded image never triggers a
        // network fetch.
        if (content.ValueKind == JsonValueKind.Object
            && content.TryGetProperty("image", out var embedded)
            && embedded.ValueKind == JsonValueKind.Object)
        {
            var data = GetString(embedded, "data");
            if (!string.IsNullOrWhiteSpace(data))
            {
                imageData = new ExportImageData
                {
                    Data = StripDataUriPrefix(data),
                    MimeType = NullIfEmpty(GetString(embedded, "mimeType")) ?? "image/png",
                    Filename = NullIfEmpty(GetString(embedded, "filename")),
                };
            }
        }

        // A data: URI in src — the shape the editor writes for a pasted or
        // uploaded image. DownloadImageAsync speaks HTTP only, so these used to
        // fall straight through and the figure exported with no image at all.
        if (imageData == null && src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            imageData = ImageFromDataUri(src);
        }

        // Anything else must be an asset belonging to THIS document, resolved
        // by database lookup and read straight out of storage. See
        // ResolveDocumentAssetAsync for why the URL is never fetched.
        if (imageData == null && !string.IsNullOrEmpty(src))
        {
            imageData = await ResolveDocumentAssetAsync(documentId, src);
        }

        // A TikZ figure has no file: draw it (MCP-104: it exported as its caption only).
        if (imageData == null && TikzFigure.IsTikz(content))
            imageData = await RenderTikzAsync(TikzFigure.Source(content));

        if (imageData != null)
        {
            imageData.AltText = alt;
            imageData.Width = width * 500; // approximate pixel width
            // A PNG's own proportions (its IHDR header); 4:3 for anything else.
            imageData.Height = imageData.Width * (PngAspect(imageData) ?? 0.75);
        }
        else if (!string.IsNullOrWhiteSpace(alt))
        {
            // No image, but its description: the placeholder says what the figure shows.
            imageData = new ExportImageData { AltText = alt };
        }

        return new ExportBlock
        {
            Type = "figure",
            Content = new ExportBlockContent
            {
                Image = imageData,
                Caption = ProseLatex.PlainForWord(caption, _labelNumber),
                CaptionRichText = CaptionRuns(caption),
            }
        };
    }

    /// <summary>
    /// A TikZ picture as a PNG: a standalone page with the packages the picture needs and the
    /// document's own TikZ setup (\usetikzlibrary, \tikzset…). Null when it doesn't compile, or the
    /// source is refused, and the writer prints a placeholder.
    /// </summary>
    private async Task<ExportImageData?> RenderTikzAsync(string source)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        var sb = new System.Text.StringBuilder();
        sb.Append("\\documentclass[border=4pt]{standalone}\n\\usepackage[T1]{fontenc}\n\\usepackage{amsmath,amssymb}\n\\usepackage{xcolor}\n");
        foreach (var pkg in TikzFigure.RequiredPackages(source)) sb.Append("\\usepackage{").Append(pkg).Append("}\n");
        if (TikzFigure.RequiredPackages(source).Contains("pgfplots")) sb.Append("\\pgfplotsset{compat=1.18}\n");
        sb.Append(TikzFigure.SetupLines(_customPreamble)).Append('\n');
        sb.Append("\\begin{document}\n").Append(source).Append("\n\\end{document}\n");
        var tex = sb.ToString();
        if (Lilia.Engines.TexSafety.TexSourceGuard.Violation(tex) is not null) return null;
        try
        {
            var png = await _latexRenderService.RenderToPngAsync(tex, dpi: 200, timeout: 30);
            return png is { Length: > 0 }
                ? new ExportImageData { Data = Convert.ToBase64String(png), MimeType = "image/png", Filename = "tikz.png" }
                : null;
        }
        catch (Exception ex)
        {
            _logger.LogInformation(ex, "[Export] a TikZ figure did not render for Word");
            return null;
        }
    }

    /// <summary>Height over width from a PNG's IHDR chunk, or null when it isn't a PNG.</summary>
    private static double? PngAspect(ExportImageData image)
    {
        if (!string.Equals(image.MimeType, "image/png", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(image.Data)) return null;
        try
        {
            var head = Convert.FromBase64String(image.Data.Length > 64 ? image.Data[..64] : image.Data);
            if (head.Length < 24 || head[1] != 'P' || head[2] != 'N' || head[3] != 'G') return null;
            var w = (head[16] << 24) | (head[17] << 16) | (head[18] << 8) | head[19];
            var h = (head[20] << 24) | (head[21] << 16) | (head[22] << 8) | head[23];
            return w > 0 && h > 0 ? (double)h / w : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private ExportBlock ConvertBlockquoteBlock(JsonElement content)
    {
        var text = GetString(content, "text");
        var attribution = GetString(content, "attribution");
        return new ExportBlock
        {
            Type = "blockquote",
            Content = new ExportBlockContent
            {
                Text = text,
                RichText = ParseInlineFormatting(text, _labelNumber),
                Variant = NullIfEmpty(GetString(content, "variant")),
                // The attribution was dropped (MCP-105).
                Attribution = NullIfEmpty(ProseLatex.PlainForWord(attribution, _labelNumber)),
            }
        };
    }

    private ExportBlock ConvertTheoremBlock(JsonElement content, int? theoremNumber)
    {
        var theoremType = GetString(content, "theoremType");
        if (string.IsNullOrEmpty(theoremType)) theoremType = "theorem";

        var title = GetString(content, "title");
        var text = GetString(content, "text");

        return new ExportBlock
        {
            Type = "theorem",
            Content = new ExportBlockContent
            {
                TheoremType = theoremType,
                TheoremNumber = theoremNumber,
                Text = ProseLatex.PlainForWord(title, _labelNumber),  // title goes in Text for the header
                // A title with maths or marks is written as runs (MCP-115: "(Rate of convergence in $V_p$)" printed its source).
                CaptionRichText = CaptionRuns(title),
                RichText = ParseInlineFormatting(text, _labelNumber) // body text in RichText
            }
        };
    }

    private ExportBlock ConvertMatterBlock(JsonElement content)
    {
        var subType = GetString(content, "subType");
        if (string.IsNullOrEmpty(subType)) subType = GetString(content, "kind");
        var title = GetString(content, "title");
        if (string.IsNullOrEmpty(title))
            title = subType.ToLowerInvariant() switch
            {
                "" or "dedication" => "",
                "acknowledgments" or "acknowledgements" => "Acknowledgements",
                _ => char.ToUpperInvariant(subType[0]) + subType[1..],
            };
        var text = GetString(content, "text");
        if (string.IsNullOrEmpty(text)) text = GetString(content, "content");
        var shown = ProseLatex.PlainForWord(title, _labelNumber);
        // The Appendix block's letter, as the PDF prints it: "Appendix A" over a chapter, "A" before a section.
        if (_currentBlockNumber is { } letter && subType.Equals("appendix", StringComparison.OrdinalIgnoreCase))
            shown = (_chapterClass ? $"Appendix {letter} " : $"{letter} ") + shown;
        return new ExportBlock
        {
            Type = "matter",
            Content = new ExportBlockContent
            {
                Variant = subType.ToLowerInvariant(),
                Text = shown,
                RichText = string.IsNullOrWhiteSpace(text) ? null : ParseInlineFormatting(text, _labelNumber),
            }
        };
    }

    private static bool AllEmpty(params string?[] values) => values.All(string.IsNullOrWhiteSpace);

    private ExportBlock ConvertAbstractBlock(JsonElement content)
    {
        var text = GetString(content, "text");
        return new ExportBlock
        {
            Type = "abstract",
            Content = new ExportBlockContent
            {
                Text = text,
                RichText = ParseInlineFormatting(text, _labelNumber)
            }
        };
    }

    private ExportBlock ConvertPageBreakBlock()
    {
        return new ExportBlock
        {
            Type = "pageBreak",
            Content = new ExportBlockContent()
        };
    }

    private ExportBlock ConvertTableOfContentsBlock(JsonElement content)
    {
        return new ExportBlock
        {
            Type = "tableOfContents",
            // The block's own title when the author set one; null keeps Word's "Contents" (TocTitle, 16 Nov 2026).
            Content = new ExportBlockContent { Text = TocTitle.Custom(content) }
        };
    }

    private ExportBlock ConvertAlgorithmBlock(JsonElement content)
    {
        var title = GetString(content, "title");
        // "code" is the usual key; "text" and "content" appear in documents
        // written by other paths. Reading only "code" meant an algorithm block
        // exported as an empty caption with its steps gone.
        // Readable pseudocode from whichever shape the block holds (AlgorithmText): typed lines were
        // dropped, and a code string of \STATE / \FOR printed as typed.
        var code = AlgorithmText.ForWord(content);
        var caption = GetString(content, "caption");

        if (string.IsNullOrEmpty(caption) && !string.IsNullOrEmpty(title))
            caption = $"Algorithm: {title}";

        return new ExportBlock
        {
            Type = "algorithm",
            Content = new ExportBlockContent
            {
                Code = code,
                Caption = ProseLatex.PlainForWord(caption, _labelNumber),
                CaptionRichText = CaptionRuns(caption),
                Language = "text"
            }
        };
    }

    private ExportBlock ConvertCalloutBlock(JsonElement content)
    {
        var title = GetString(content, "title");
        var text = GetString(content, "text");

        return new ExportBlock
        {
            Type = "callout",
            Content = new ExportBlockContent
            {
                Text = ProseLatex.PlainForWord(title, _labelNumber),
                RichText = ParseInlineFormatting(text, _labelNumber)
            }
        };
    }

    private ExportBlock ConvertFootnoteBlock(JsonElement content)
    {
        var text = GetString(content, "text");
        return new ExportBlock
        {
            Type = "footnote",
            Content = new ExportBlockContent
            {
                Text = text,
                RichText = ParseInlineFormatting(text, _labelNumber)
            }
        };
    }

    private ExportBibliographyEntry ConvertBibliographyEntry(BibliographyEntry entry)
    {
        var fields = new Dictionary<string, string>();
        if (entry.Data?.RootElement.ValueKind == JsonValueKind.Object)
        {
            foreach (var prop in entry.Data.RootElement.EnumerateObject())
            {
                if (prop.Value.ValueKind == JsonValueKind.String)
                    fields[prop.Name] = prop.Value.GetString() ?? "";
                else
                    fields[prop.Name] = prop.Value.ToString();
            }
        }

        return new ExportBibliographyEntry
        {
            CiteKey = entry.CiteKey,
            EntryType = entry.EntryType,
            // BibTeX markup as the reader sees it: Fej{\'e}r → Fejér, -- → –, {NLP} → NLP (MCP-98).
            Fields = fields.ToDictionary(f => f.Key, f => BibTeXField.ToPlain(f.Value)),
        };
    }

    /// <summary>Everything after the base64 comma in a data: URI.</summary>
    private static string StripDataUriPrefix(string data)
    {
        if (!data.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return data;
        var comma = data.IndexOf(',');
        return comma >= 0 ? data[(comma + 1)..] : data;
    }

    /// <summary>
    /// An image embedded in the document rather than hosted somewhere.
    /// <c>data:image/png;base64,iVBOR...</c> — no network involved.
    /// </summary>
    private static ExportImageData? ImageFromDataUri(string uri)
    {
        var comma = uri.IndexOf(',');
        if (comma < 0) return null;

        var header = uri[5..comma];          // "image/png;base64"
        var payload = uri[(comma + 1)..];
        if (string.IsNullOrWhiteSpace(payload)) return null;

        var semicolon = header.IndexOf(';');
        var mime = (semicolon >= 0 ? header[..semicolon] : header).Trim();

        return new ExportImageData
        {
            Data = payload,
            MimeType = string.IsNullOrWhiteSpace(mime) ? "image/png" : mime,
        };
    }

    /// <summary>
    /// The bytes behind a figure's <c>src</c>, if and only if they belong to
    /// this document.
    ///
    /// <para>This used to be <c>DownloadImageAsync</c>: it took the <c>src</c>
    /// string out of the block's JSON and issued an HTTP GET to it. That made
    /// exporting a document a request the server performed on behalf of
    /// whoever wrote the document — server-side request forgery with a pleasant
    /// user interface. A document containing
    /// <c>http://169.254.169.254/latest/meta-data/</c> or
    /// <c>http://127.0.0.1:5432/</c> would have had the API fetch it, from
    /// inside the network, whenever the author chose.</para>
    ///
    /// <para>The rule now is: <b>no URL is ever fetched.</b> An image exports if
    /// it is embedded in the block, or if it is an asset row belonging to this
    /// document — read from storage by its <c>StorageKey</c>, a value the server
    /// wrote and the author cannot influence. Scoping the lookup to the document
    /// also stops one document pulling in another's assets by quoting its
    /// URL.</para>
    ///
    /// <para>An unresolvable image is skipped and the figure keeps its caption.
    /// Losing a picture is a visible, recoverable loss; fetching an arbitrary
    /// URL is not.</para>
    /// </summary>
    private async Task<ExportImageData?> ResolveDocumentAssetAsync(Guid documentId, string src)
    {
        if (string.IsNullOrWhiteSpace(src)) return null;

        var asset = await _context.Assets
            .Where(a => a.DocumentId == documentId)
            .FirstOrDefaultAsync(a => a.Url == src);

        if (asset != null)
            return await ReadAssetAsync(asset.StorageKey, asset.FileType, asset.FileName, asset.FileSize);

        // Fall back to the storage key appearing in the URL: a public URL may be
        // rewritten (CDN host, signature) after the block was written, but the
        // key inside it does not move.
        var candidates = await _context.Assets
            .Where(a => a.DocumentId == documentId)
            .Select(a => new { a.StorageKey, a.FileType, a.FileName, a.FileSize })
            .ToListAsync();

        var match = candidates.FirstOrDefault(
            a => !string.IsNullOrEmpty(a.StorageKey)
                 && src.Contains(a.StorageKey, StringComparison.Ordinal));

        if (match == null)
        {
            _logger.LogInformation(
                "[Export] Figure src for document {DocId} matches no asset of that document; "
                + "skipping the image. Remote URLs are not fetched.", documentId);
            return null;
        }

        return await ReadAssetAsync(match.StorageKey, match.FileType, match.FileName, match.FileSize);
    }

    /// <summary>Ten megabytes — the same limit the asset passed to be uploaded.</summary>
    private const long MaxEmbeddableAssetBytes = 10L * 1024 * 1024;

    private async Task<ExportImageData?> ReadAssetAsync(
        string storageKey, string? fileType, string? fileName, long fileSize)
    {
        if (string.IsNullOrEmpty(storageKey)) return null;

        if (fileSize > MaxEmbeddableAssetBytes)
        {
            _logger.LogWarning(
                "[Export] Asset {Key} is {Bytes} bytes, above the embedding limit; skipping.",
                storageKey, fileSize);
            return null;
        }

        try
        {
            await using var stream = await _storageService.DownloadAsync(storageKey);
            using var buffer = new MemoryStream();
            await stream.CopyToAsync(buffer);

            if (buffer.Length == 0 || buffer.Length > MaxEmbeddableAssetBytes) return null;

            return new ExportImageData
            {
                Data = Convert.ToBase64String(buffer.ToArray()),
                MimeType = string.IsNullOrWhiteSpace(fileType) ? "image/png" : fileType,
                Filename = fileName,
            };
        }
        catch (Exception ex)
        {
            // Storage being unavailable must not cost the whole document.
            _logger.LogWarning(ex, "[Export] Could not read asset {Key}; skipping the image.", storageKey);
            return null;
        }
    }

    #region Inline Formatting Parser

    /// <summary>
    /// Parse markdown-like inline formatting into rich text spans.
    /// Supports: **bold**, *italic*, __underline__, ~~strikethrough~~, `code`, $math$
    /// </summary>
    public static List<ExportRichTextSpan> ParseInlineFormatting(string? text) => ParseInlineFormatting(text, null);

    /// <summary>
    /// The same, after the LaTeX in the prose is read for Word (<see cref="ProseLatex"/>):
    /// <paramref name="labelNumber"/> numbers references from the last compile.
    /// </summary>
    public static List<ExportRichTextSpan> ParseInlineFormatting(string? text, Func<string, string?>? labelNumber)
    {
        return Finish(ParseMarks(ProseLatex.ForWord(text, labelNumber)));
    }

    private static List<ExportRichTextSpan> Finish(List<ExportRichTextSpan> spans)
    {
        foreach (var span in spans)
        {
            // A footnote's own spans, read the same way (17 Nov 2026, launch-bot #157).
            if (span.Footnote is not null) { Finish(span.Footnote); continue; }
            // A link inside a mark read whole keeps its text (launch-bot #198).
            if (span.Text.IndexOfAny([ProseLatex.LinkOpen, ProseLatex.LinkText, ProseLatex.LinkClose]) >= 0)
                span.Text = StripLinkMarks(span.Text);
            // A note inside a mark read whole (**a\footnote{b}**) keeps its brackets, as before launch-bot #157.
            if (span.Text.IndexOf(ProseLatex.FootnoteOpen) >= 0 || span.Text.IndexOf(ProseLatex.FootnoteClose) >= 0)
                span.Text = span.Text.Replace(ProseLatex.FootnoteOpen.ToString(), " (").Replace(ProseLatex.FootnoteClose.ToString(), ")");
            if (span.Equation is null && span.Text.Contains(ProseLatex.PriceDollar))
                span.Text = span.Text.Replace(ProseLatex.PriceDollar, '$');
            if (span.Equation is not null)
                span.Equation = ProseLatex.MathForWord(span.Equation);
        }
        return spans;
    }

    /// <summary>A link's text without its marks and address: "…LinkOpen url LinkText text LinkClose…" → "…text…".</summary>
    private static string StripLinkMarks(string text) =>
        System.Text.RegularExpressions.Regex.Replace(text,
            $"{ProseLatex.LinkOpen}[^{ProseLatex.LinkText}]*{ProseLatex.LinkText}", "").Replace(ProseLatex.LinkClose.ToString(), "")
            .Replace(ProseLatex.LinkOpen.ToString(), "").Replace(ProseLatex.LinkText.ToString(), "");

    /// <summary>A caption's runs, or null when it is plain text.</summary>
    private List<ExportRichTextSpan>? CaptionRuns(string? caption)
    {
        if (string.IsNullOrWhiteSpace(caption)) return null;
        var spans = ParseInlineFormatting(caption, _labelNumber);
        return spans.Count == 1 && spans[0].Equation is null && !spans[0].Bold && !spans[0].Italic && !spans[0].Superscript
            && !spans[0].Subscript && spans[0].Highlight is null ? null : spans;
    }

    /// <summary>The LinkClose that ends the link whose text starts at <paramref name="from"/>, nested links counted.</summary>
    private static int FindLinkClose(string text, int from)
    {
        var depth = 0;
        for (var k = from; k < text.Length; k++)
        {
            if (text[k] == ProseLatex.LinkOpen) depth++;
            else if (text[k] == ProseLatex.LinkClose) { if (depth == 0) return k; depth--; }
        }
        return -1;
    }

    private static List<ExportRichTextSpan> ParseMarks(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return [new ExportRichTextSpan { Text = text ?? "" }];

        var spans = new List<ExportRichTextSpan>();
        var i = 0;
        var currentText = new System.Text.StringBuilder();

        void FlushCurrent()
        {
            if (currentText.Length > 0)
            {
                spans.Add(new ExportRichTextSpan { Text = currentText.ToString() });
                currentText.Clear();
            }
        }

        while (i < text.Length)
        {
            // A link (ProseLatex marks it): its text's spans, each carrying the address, for the Word export to make a
            // hyperlink (launch-bot #198, 18 Nov 2026: the .docx had no links at all).
            if (text[i] == ProseLatex.LinkOpen)
            {
                var sep = text.IndexOf(ProseLatex.LinkText, i + 1);
                var close = sep > i ? FindLinkClose(text, sep + 1) : -1;
                if (sep > i && close > sep)
                {
                    FlushCurrent();
                    var address = text[(i + 1)..sep];
                    foreach (var inner in ParseMarks(text[(sep + 1)..close]))
                    {
                        if (inner.Footnote is null && inner.Link is null) inner.Link = address;
                        spans.Add(inner);
                    }
                    i = close + 1;
                    continue;
                }
            }

            // A \footnote in the prose (ProseLatex marks its text): a footnote span, its text's own spans, for
            // the Word export to make a real footnote (17 Nov 2026, launch-bot #157: it printed in brackets).
            if (text[i] == ProseLatex.FootnoteOpen)
            {
                var close = text.IndexOf(ProseLatex.FootnoteClose, i + 1);
                if (close > i)
                {
                    FlushCurrent();
                    spans.Add(new ExportRichTextSpan { Text = "", Footnote = ParseMarks(text[(i + 1)..close]) });
                    i = close + 1;
                    continue;
                }
            }

            // Display math: $$...$$
            //
            // This ran second to the single-$ case below, which explicitly
            // declines to match when the next character is also '$' — so a
            // paragraph containing $$a^2 + b^2 = c^2$$ matched neither branch
            // and the dollars reached Word as literal text (2026-09-09).
            //
            // It becomes an equation span like any other. A display equation
            // sitting inside a paragraph is still typeset inline rather than
            // centred on its own line; splitting the paragraph around it is a
            // larger change than this, and literal "$$" was the actual defect.
            if (text[i] == '$' && i + 1 < text.Length && text[i + 1] == '$')
            {
                var closer = text.IndexOf("$$", i + 2, StringComparison.Ordinal);
                if (closer > i + 2)
                {
                    FlushCurrent();
                    var latex = text[(i + 2)..closer];
                    spans.Add(new ExportRichTextSpan { Text = latex, Equation = latex });
                    i = closer + 2;
                    continue;
                }
            }

            // Inline math: $...$
            if (text[i] == '$' && i + 1 < text.Length && text[i + 1] != '$')
            {
                var end = text.IndexOf('$', i + 1);
                if (end > i + 1)
                {
                    FlushCurrent();
                    spans.Add(new ExportRichTextSpan
                    {
                        Text = text[(i + 1)..end],
                        Equation = text[(i + 1)..end]
                    });
                    i = end + 1;
                    continue;
                }
            }

            // Bold: **...**
            if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushCurrent();
                    spans.Add(new ExportRichTextSpan
                    {
                        Text = text[(i + 2)..end],
                        Bold = true
                    });
                    i = end + 2;
                    continue;
                }
            }

            // Underline: __...__
            if (i + 1 < text.Length && text[i] == '_' && text[i + 1] == '_')
            {
                var end = text.IndexOf("__", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushCurrent();
                    spans.Add(new ExportRichTextSpan
                    {
                        Text = text[(i + 2)..end],
                        Underline = true
                    });
                    i = end + 2;
                    continue;
                }
            }

            // Lilia's marks the LaTeX emitter reads too (RenderService): ==highlight==, ^^small caps^^,
            // ^superscript^, %%subscript%%. They printed as typed in Word (MCP-103).
            if (Mark(text, i, "==", out var hl))
            {
                FlushCurrent();
                spans.Add(new ExportRichTextSpan { Text = hl, Highlight = "yellow" });
                i += hl.Length + 4;
                continue;
            }
            if (Mark(text, i, "^^", out var sc))
            {
                FlushCurrent();
                // Word's small capitals would need a run property the writer doesn't set; the text stays.
                spans.Add(new ExportRichTextSpan { Text = sc });
                i += sc.Length + 4;
                continue;
            }
            if (text[i] == '^' && (i == 0 || text[i - 1] != '^') && Mark(text, i, "^", out var sup) && !sup.StartsWith(' '))
            {
                FlushCurrent();
                spans.Add(new ExportRichTextSpan { Text = sup, Superscript = true });
                i += sup.Length + 2;
                continue;
            }
            if (Mark(text, i, "%%", out var sub))
            {
                FlushCurrent();
                spans.Add(new ExportRichTextSpan { Text = sub, Subscript = true });
                i += sub.Length + 4;
                continue;
            }

            // Italic: *...*
            if (text[i] == '*' && (i + 1 < text.Length && text[i + 1] != '*'))
            {
                var end = text.IndexOf('*', i + 1);
                if (end > i + 1)
                {
                    FlushCurrent();
                    spans.Add(new ExportRichTextSpan
                    {
                        Text = text[(i + 1)..end],
                        Italic = true
                    });
                    i = end + 1;
                    continue;
                }
            }

            // Strikethrough: ~~...~~
            if (i + 1 < text.Length && text[i] == '~' && text[i + 1] == '~')
            {
                var end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushCurrent();
                    spans.Add(new ExportRichTextSpan
                    {
                        Text = text[(i + 2)..end],
                        Strikethrough = true
                    });
                    i = end + 2;
                    continue;
                }
            }

            // Inline code: `...`
            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    FlushCurrent();
                    spans.Add(new ExportRichTextSpan
                    {
                        Text = text[(i + 1)..end],
                        FontFamily = "Consolas"
                    });
                    i = end + 1;
                    continue;
                }
            }

            currentText.Append(text[i]);
            i++;
        }

        FlushCurrent();

        // If no formatting was found, return a single span
        if (spans.Count == 0)
            spans.Add(new ExportRichTextSpan { Text = text });

        return spans;
    }

    /// <summary>A mark opened by <paramref name="fence"/> at <paramref name="i"/> and closed by it on the
    /// same line, with something between (no ^ inside a ^…^ superscript).</summary>
    private static bool Mark(string text, int i, string fence, out string inner)
    {
        inner = "";
        if (string.CompareOrdinal(text, i, fence, 0, fence.Length) != 0) return false;
        if (fence == "^" && i + 1 < text.Length && text[i + 1] == '^') return false;
        var close = text.IndexOf(fence, i + fence.Length, StringComparison.Ordinal);
        if (close <= i + fence.Length) return false;
        var body = text[(i + fence.Length)..close];
        // A body holding a LaTeX command isn't a superscript: pasted LaTeX "mc^2 + \frac12 mv^2" has two carets (11 Nov).
        if (body.Contains('\n') || (fence == "^" && (body.Contains(' ') || body.Contains('\\') || (close + 1 < text.Length && text[close + 1] == '^')))) return false;
        inner = body;
        return true;
    }

    #endregion

    #region JSON Helpers

    private static string GetString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString() ?? ""
            : "";
    }

    private static int GetInt(JsonElement element, string property, int defaultValue = 0)
    {
        if (element.TryGetProperty(property, out var val))
        {
            if (val.ValueKind == JsonValueKind.Number)
                return val.GetInt32();
        }
        return defaultValue;
    }

    private static bool GetBool(JsonElement element, string property, bool defaultValue = false)
    {
        if (element.TryGetProperty(property, out var val))
        {
            if (val.ValueKind == JsonValueKind.True) return true;
            if (val.ValueKind == JsonValueKind.False) return false;
        }
        return defaultValue;
    }

    #endregion
}
