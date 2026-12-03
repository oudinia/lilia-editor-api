using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.Blocks;
using Lilia.Core.Documents;
using Lilia.Core.Entities;

namespace Lilia.Admin.Data;

/// <summary>A red flag on a block or a document: a fixed code, fixed words and how serious. Never the block's text.</summary>
public sealed record StructureFlag(string Code, string Title, string Severity);

/// <summary>
/// One block in a document's outline: its place, its type, its heading level, and safe facts about it (sizes, counts, yes/no,
/// values picked from a list in the editor). Every string in <see cref="Details"/> is written here from numbers and fixed
/// words, or is a short token checked by <see cref="DocumentStructureAnalyzer.Token"/>; none comes from what the author typed.
/// </summary>
public sealed record OutlineBlock(int Index, Guid Id, string Type, int Depth, int? Level, IReadOnlyList<string> Details, IReadOnlyList<StructureFlag> Flags);

/// <summary>What a document's blocks add up to: counts only.</summary>
public sealed record StructureCounts(
    int Blocks, IReadOnlyList<KeyValuePair<string, int>> Types, IReadOnlyList<int> HeadingLevels, int Words,
    int FiguresWithImage, int FiguresWithoutImage, int FiguresDrawn, int Tables, int Equations,
    int BibliographyItems, int Citations, int CrossReferences, int Labels, int FlaggedBlocks, int Flags);

/// <summary>The outline, the counts and the document-wide flags.</summary>
public sealed record StructureAnalysis(IReadOnlyList<OutlineBlock> Outline, StructureCounts Counts, IReadOnlyList<StructureFlag> DocumentFlags);

/// <summary>
/// A document's structure, never its text (3 Dec 2026, the owner: "an admin page or section for the structure of each
/// created document per user"; and what Lilia told a user on 2 Dec: our checks "look at the structure, not at what you
/// wrote"). Reads the blocks' content in memory to count and to run the import-review skill's red-flag checks (the same
/// rules as <c>ops/import-review.py</c>), and returns only types, levels, numbers, yes/no, short tokens picked from a list,
/// and fixed flag names. Nothing the author wrote (text, headings, captions, titles, LaTeX, file names) leaves this class;
/// a figure's image shows only its extension.
/// </summary>
public static partial class DocumentStructureAnalyzer
{
    // ── Red flags: the import-review skill's table, as ops/import-review.py checks it ──────────────────────────────
    public static readonly StructureFlag MacroAlone = new("macro_alone_paragraph", "Macro shown as text", "high");
    public static readonly StructureFlag CutOpen = new("class_command_cut", "Command cut open", "high");
    public static readonly StructureFlag TitleUnresolved = new("title_unresolved", "Title not resolved (a command)", "high");
    public static readonly StructureFlag PackageText = new("package_settings_text", "Settings shown as text", "medium");
    public static readonly StructureFlag TableAsText = new("table_as_text", "Table read as text", "high");
    public static readonly StructureFlag TableGarbled = new("table_garbled", "Garbled table", "medium");
    public static readonly StructureFlag NoImage = new("images_lost", "Figure without an image", "high");
    public static readonly StructureFlag MissingFile = new("missing_file_text", "Missing file shown as text", "high");
    public static readonly StructureFlag RawLatex = new("raw_latex_in_text", "Raw LaTeX left in text", "medium");
    public static readonly StructureFlag CommentKept = new("comment_kept", "LaTeX comment kept", "low");
    public static readonly StructureFlag ProseInEmbed = new("prose_in_embed", "Prose kept as raw LaTeX", "low");
    public static readonly StructureFlag Placeholder = new("placeholder", "Template placeholder text (not a fault)", "info");
    public static readonly StructureFlag StructureLost = new("structure_lost", "Structure lost: almost all paragraphs, no heading", "high");
    public static readonly StructureFlag HeadingsOneLevel = new("headings_flattened", "Every heading at level 1 in a chapter-based class", "medium");

    /// <summary>The flags in the order the pages explain them.</summary>
    public static readonly IReadOnlyList<StructureFlag> AllFlags =
        [MacroAlone, CutOpen, TitleUnresolved, PackageText, TableAsText, TableGarbled, NoImage, MissingFile, RawLatex,
         CommentKept, ProseInEmbed, Placeholder, StructureLost, HeadingsOneLevel];

    public static StructureAnalysis Analyze(IEnumerable<(Guid Id, string Type, int Depth, JsonElement Content)> blocks, string? documentClass = null)
    {
        var outline = new List<OutlineBlock>();
        var types = new Dictionary<string, int>(StringComparer.Ordinal);
        var levels = new List<int>();
        int words = 0, withImage = 0, withoutImage = 0, drawn = 0, tables = 0, equations = 0, bib = 0, cites = 0, refs = 0, labels = 0;

        foreach (var (id, rawType, depth, c) in blocks)
        {
            var type = Token(rawType) ?? "other";
            types[type] = types.GetValueOrDefault(type) + 1;
            words += BlockShaper.AuthoredStrings(c).Sum(BlockShaper.WordCount);
            var details = new List<string>();
            var flags = new List<StructureFlag>();
            int? level = null;

            switch (type)
            {
                case BlockTypes.Heading:
                    level = HeadingLevel(c);
                    levels.Add(level.Value);
                    details.Add($"level {level}");
                    if (Bool(c, "numbered") == false) details.Add("unnumbered");
                    break;
                case BlockTypes.Equation:
                    equations++;
                    var (mode, numbered) = EquationContent.ReadMode(c);
                    if (Token(mode) is { } m) details.Add(m);
                    details.Add(numbered ? "numbered" : "not numbered");
                    details.Add($"{EquationContent.ReadSource(c).Length} characters");
                    break;
                case BlockTypes.Figure or BlockTypes.Image:
                    var fig = Figure(c);
                    if (fig.Drawn) { drawn++; details.Add($"drawn ({Token(Str(c, "kind")) ?? "TikZ"}), {fig.SourceLength} characters"); }
                    else if (fig.HasImage) { withImage++; details.Add($"image: yes{(fig.Extension is { } x ? $" ({x})" : "")}"); }
                    else { withoutImage++; details.Add("image: no"); flags.Add(NoImage); }
                    if (Number(c, "width") is { } width) details.Add($"width {width.ToString("0.##", CultureInfo.InvariantCulture)}");
                    if (fig.Subfigures > 0) details.Add($"{fig.Subfigures} subfigures, {fig.SubfiguresWithImage} with an image");
                    details.Add(HasText(c, "caption") ? "caption: yes" : "caption: no");
                    break;
                case BlockTypes.Table:
                    tables++;
                    var (rows, cols, header) = TableSize(c);
                    details.Add($"{rows} rows × {cols} columns");
                    details.Add(header ? "header row" : "no header row");
                    details.Add(HasText(c, "caption") ? "caption: yes" : "caption: no");
                    break;
                case BlockTypes.List:
                    var items = Array(c, "items");
                    details.Add($"{items?.GetArrayLength() ?? 0} items");
                    details.Add(Bool(c, "ordered") == true || Str(c, "listType") is "ordered" or "numbered" ? "numbered" : "bulleted");
                    if (items is { } its && its.EnumerateArray().Any(i => i.ValueKind == JsonValueKind.Object && i.TryGetProperty("children", out var ch) && ch.ValueKind == JsonValueKind.Array && ch.GetArrayLength() > 0))
                        details.Add("nested");
                    break;
                case BlockTypes.Code or BlockTypes.Algorithm:
                    if (Token(Str(c, "language")) is { } lang) details.Add(lang);
                    details.Add($"{(Str(c, "code") ?? Str(c, "source") ?? Str(c, "text") ?? "").Split('\n').Length} lines");
                    break;
                case BlockTypes.Embed:
                    details.Add($"raw {Token(Str(c, "engine")) ?? "latex"}");
                    details.Add($"{(Str(c, "code") ?? "").Length} characters");
                    break;
                case BlockTypes.Title:
                    var filled = new[] { "title", "subtitle", "author", "authors", "date", "affiliation", "email" }
                        .Where(k => HasText(c, k) || (Array(c, k) is { } a && a.GetArrayLength() > 0)).ToList();
                    details.Add(filled.Count == 0 ? "empty" : string.Join(", ", filled) + " filled");
                    break;
                case BlockTypes.Bibliography:
                    var entries = Array(c, "entries")?.GetArrayLength() ?? 0;
                    bib += entries;
                    details.Add(entries == 1 ? "1 entry" : $"{entries} entries");
                    break;
                case BlockTypes.Theorem or BlockTypes.Callout:
                    if (Token(Str(c, "theoremType") ?? Str(c, "kind") ?? Str(c, "variant")) is { } kind) details.Add(kind);
                    break;
                case BlockTypes.ColumnLayout:
                    if (Number(c, "columns") is { } n) details.Add($"{n} columns");
                    break;
            }

            var text = BlockText(type, c);
            if (text.Length > 0 && type is not BlockTypes.Heading) details.Add(Count(BlockShaper.WordCount(text), "word"));
            var blockCites = Cites(text);
            var blockRefs = Refs(text);
            cites += blockCites;
            refs += blockRefs;
            if (blockCites > 0) details.Add(Count(blockCites, "citation"));
            if (blockRefs > 0) details.Add(Count(blockRefs, "cross-reference"));
            if (HasText(c, "label")) { labels++; details.Add("label"); }

            flags.AddRange(Flags(type, c, text));
            outline.Add(new OutlineBlock(outline.Count + 1, id, type, depth, level, details, flags.Distinct().ToList()));
        }

        var docFlags = new List<StructureFlag>();
        var total = outline.Count;
        if (total >= 30 && types.GetValueOrDefault(BlockTypes.Paragraph) >= 0.95 * total && !types.ContainsKey(BlockTypes.Heading))
            docFlags.Add(StructureLost);
        if (levels.Count >= 6 && levels.All(l => l == 1) && ChapterBased(documentClass))
            docFlags.Add(HeadingsOneLevel);

        var counts = new StructureCounts(
            total, types.OrderByDescending(kv => kv.Value).ThenBy(kv => kv.Key, StringComparer.Ordinal).ToList(),
            levels.Distinct().Order().ToList(), words, withImage, withoutImage, drawn, tables, equations, bib, cites, refs, labels,
            outline.Count(b => b.Flags.Any(f => f.Severity != "info")),
            outline.Sum(b => b.Flags.Count(f => f.Severity != "info")) + docFlags.Count);
        return new StructureAnalysis(outline, counts, docFlags);
    }

    // ── The checks (ops/import-review.py, `review`) ──────────────────────────────────────────────────────────────

    private static IEnumerable<StructureFlag> Flags(string type, JsonElement c, string text)
    {
        if (text.Length > 0 && PlaceholderText().IsMatch(text)) { yield return Placeholder; yield break; }
        if (type == BlockTypes.Title
            && new[] { "title", "author", "subtitle" }.Select(k => (Str(c, k) ?? "").Trim()).Any(v => v.StartsWith('\\') && !PlaceholderText().IsMatch(v)))
            yield return TitleUnresolved;
        if (type == BlockTypes.Table && TableIsGarbled(c)) yield return TableGarbled;
        if (type == BlockTypes.Embed)
        {
            var code = Str(c, "code") ?? "";
            var body = MathSpan().Replace(code, " ");
            if (body.Length >= 200 && body.Count(ch => ch == '\\') / (double)body.Length < 0.01 && !body.Contains('&') && !PlaceholderText().IsMatch(code))
                yield return ProseInEmbed;
        }
        if (text.Length == 0) yield break;

        var prose = MathSpan().Replace(text, " ");
        if (CutOpenText().IsMatch(prose) || (type == BlockTypes.Paragraph && OnlyClosers().IsMatch(text))) yield return CutOpen;
        else if (type == BlockTypes.Paragraph && MacroAloneText().IsMatch(text)) yield return MacroAlone;
        if (type == BlockTypes.Paragraph && Include().IsMatch(prose)) yield return MissingFile;
        if (PackageSettings().IsMatch(prose)) yield return PackageText;
        var amps = prose.Split('&').Length - 1 - (prose.Split("\\&").Length - 1);
        if (type == BlockTypes.Paragraph
            && ((ColumnSpec().IsMatch(prose) && (prose.Contains('&') || prose.Contains("\\\\") || prose.TrimEnd().EndsWith('{') || prose.Length < 25))
                || (amps >= 2 && (prose.Contains("\\\\") || prose.Contains("\\hline")))))
            yield return TableAsText;
        else if (type is BlockTypes.Paragraph or BlockTypes.Theorem or BlockTypes.List or BlockTypes.Blockquote or BlockTypes.Abstract
                 && !MacroAloneText().IsMatch(text)
                 && (RawEnvironment().IsMatch(prose) || (LayoutCommand().IsMatch(prose) && !Include().IsMatch(prose))))
            yield return RawLatex;
        if (Comment().IsMatch(text)) yield return CommentKept;
    }

    private static bool TableIsGarbled(JsonElement c)
    {
        var headers = Array(c, "headers");
        var rows = Array(c, "rows");
        var cells = new List<string>();
        if (headers is { } h) cells.AddRange(h.EnumerateArray().Select(CellText));
        if (rows is { } all) cells.AddRange(all.EnumerateArray().Where(r => r.ValueKind == JsonValueKind.Array).SelectMany(r => r.EnumerateArray().Select(CellText)));
        if (cells.Any(x => GarbledCell().IsMatch(x) && !PlaceholderText().IsMatch(x))) return true;
        var width = headers?.GetArrayLength() ?? 0;
        return width > 0 && rows is { } rs && rs.EnumerateArray().Any(r => r.ValueKind == JsonValueKind.Array && r.GetArrayLength() != width);
    }

    private static string CellText(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.Object or JsonValueKind.Array => string.Join(" ", BlockShaper.AuthoredStrings(e)),
        _ => e.GetRawText(),
    };

    /// <summary>The text the checks read: a prose block's <c>text</c>, a list's items (ops/import-review.py, <c>block_text</c>).</summary>
    private static string BlockText(string type, JsonElement c) => type switch
    {
        BlockTypes.Paragraph or BlockTypes.Heading or BlockTypes.Theorem or BlockTypes.Blockquote or BlockTypes.Abstract
            or BlockTypes.Footnote or BlockTypes.Quote or BlockTypes.Callout or "header" => Str(c, "text") ?? "",
        BlockTypes.List => Array(c, "items") is { } items ? string.Join(" ", BlockShaper.AuthoredStrings(items)) : "",
        _ => "",
    };

    private static int Cites(string text) => text.Length == 0 ? 0 : CiteCommand().Matches(text).Count;
    private static int Refs(string text) => text.Length == 0 ? 0 : RefCommand().Matches(text).Count;

    private static bool ChapterBased(string? documentClass) =>
        documentClass is { } dc && (dc is "report" or "book" or "memoir" or "scrbook" or "scrreprt" || dc.Contains("thesis", StringComparison.OrdinalIgnoreCase));

    // ── Safe readers: numbers, yes/no, and tokens from a list ────────────────────────────────────────────────────

    /// <summary>
    /// A value picked from a list in the editor (a block type, a code language, an equation mode, an engine): letters, digits,
    /// <c>-</c> and <c>_</c>, at most 24 characters, an optional trailing star. Anything else (prose, a path, a command) is null.
    /// </summary>
    public static string? Token(string? value) => value is { Length: > 0 and <= 25 } v && SafeToken().IsMatch(v) ? v : null;

    private static int HeadingLevel(JsonElement c)
    {
        if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("level", out var l))
        {
            if (l.ValueKind == JsonValueKind.Number && l.TryGetInt32(out var n)) return Math.Clamp(n, 1, 9);
            if (l.ValueKind == JsonValueKind.String && int.TryParse(l.GetString(), out var s)) return Math.Clamp(s, 1, 9);
        }
        return 1;
    }

    private sealed record FigureFacts(bool HasImage, bool Drawn, int SourceLength, string? Extension, int Subfigures, int SubfiguresWithImage);

    private static FigureFacts Figure(JsonElement c)
    {
        var kind = Str(c, "kind");
        var drawn = TikzFigure.IsTikz(c) || kind is "plot" or "tikz";
        var src = Str(c, "src") ?? Str(c, "url") ?? Str(c, "imageUrl");
        var has = !string.IsNullOrWhiteSpace(src) || HasText(c, "assetId");
        var subs = Array(c, "subfigures")?.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object).ToList() ?? [];
        var subsWith = subs.Count(s => HasText(s, "src") || HasText(s, "assetId"));
        return new FigureFacts(has || subsWith > 0, drawn && !has, drawn ? TikzFigure.Source(c).Length : 0, Extension(src), subs.Count, subsWith);
    }

    /// <summary>The image's extension only (".png"), never its name or path; null when it has none or an odd one.</summary>
    internal static string? Extension(string? src)
    {
        if (string.IsNullOrWhiteSpace(src)) return null;
        var path = src.Split('?', '#')[0];
        var dot = path.LastIndexOf('.');
        if (dot < 0 || dot < path.LastIndexOf('/')) return null;
        var ext = path[dot..].ToLowerInvariant();
        return ImageExtension().IsMatch(ext) ? ext : null;
    }

    private static (int Rows, int Columns, bool Header) TableSize(JsonElement c)
    {
        var rows = Array(c, "rows");
        var headers = Array(c, "headers");
        var widest = rows?.EnumerateArray().Select(r => r.ValueKind == JsonValueKind.Array ? r.GetArrayLength() : 0).DefaultIfEmpty(0).Max() ?? 0;
        var header = headers is { } h && h.GetArrayLength() > 0;
        return ((rows?.GetArrayLength() ?? 0) + (header ? 1 : 0), Math.Max(headers?.GetArrayLength() ?? 0, widest), header);
    }

    private static string? Str(JsonElement c, string key) =>
        c.ValueKind == JsonValueKind.Object && c.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool HasText(JsonElement c, string key) => !string.IsNullOrWhiteSpace(Str(c, key));

    private static bool? Bool(JsonElement c, string key) =>
        c.ValueKind == JsonValueKind.Object && c.TryGetProperty(key, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : null;

    private static double? Number(JsonElement c, string key) =>
        c.ValueKind == JsonValueKind.Object && c.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDouble() : null;

    private static JsonElement? Array(JsonElement c, string key) =>
        c.ValueKind == JsonValueKind.Object && c.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Array ? v : null;

    // ── Words for the counts ──────────────────────────────────────────────────────────────────────────────────────

    private static readonly Dictionary<string, (string One, string Many)> Nouns = new(StringComparer.Ordinal)
    {
        [BlockTypes.Heading] = ("heading", "headings"),
        [BlockTypes.Paragraph] = ("paragraph", "paragraphs"),
        [BlockTypes.Equation] = ("equation", "equations"),
        [BlockTypes.Figure] = ("figure", "figures"),
        [BlockTypes.Image] = ("image", "images"),
        [BlockTypes.Table] = ("table", "tables"),
        [BlockTypes.List] = ("list", "lists"),
        [BlockTypes.Code] = ("code block", "code blocks"),
        [BlockTypes.Algorithm] = ("algorithm", "algorithms"),
        [BlockTypes.Blockquote] = ("quotation", "quotations"),
        [BlockTypes.Quote] = ("quotation", "quotations"),
        [BlockTypes.Theorem] = ("theorem-like block", "theorem-like blocks"),
        [BlockTypes.Abstract] = ("abstract", "abstracts"),
        [BlockTypes.Title] = ("title block", "title blocks"),
        [BlockTypes.Bibliography] = ("bibliography", "bibliographies"),
        [BlockTypes.TableOfContents] = ("table of contents", "tables of contents"),
        [BlockTypes.PageBreak] = ("page break", "page breaks"),
        [BlockTypes.Embed] = ("raw-LaTeX block", "raw-LaTeX blocks"),
        [BlockTypes.Footnote] = ("footnote", "footnotes"),
        [BlockTypes.Callout] = ("callout", "callouts"),
    };

    /// <summary><c>12 headings</c>, <c>1 table</c>; a type without a noun keeps its name: <c>2 × cvEntry</c>.</summary>
    public static string CountWords(string type, int n) =>
        Nouns.TryGetValue(type, out var noun) ? $"{n} {(n == 1 ? noun.One : noun.Many)}" : $"{n} × {type}";

    /// <summary><c>1 citation</c>, <c>3 citations</c>.</summary>
    public static string Count(int n, string word) => $"{n} {word}{(n == 1 ? "" : "s")}";

    /// <summary>The heading levels in a few words: <c>levels 1–3</c>, <c>levels 1, 3</c>, <c>level 2</c>, <c>none</c>.</summary>
    public static string Levels(IReadOnlyList<int> levels) => levels.Count switch
    {
        0 => "none",
        1 => $"level {levels[0]}",
        _ when levels[^1] - levels[0] == levels.Count - 1 => $"levels {levels[0]}–{levels[^1]}",
        _ => "levels " + string.Join(", ", levels),
    };

    // ── Patterns (ops/import-review.py) ──────────────────────────────────────────────────────────────────────────

    [GeneratedRegex(@"^[A-Za-z0-9_\-]{1,24}\*?$")]
    private static partial Regex SafeToken();

    [GeneratedRegex(@"^\.[a-z0-9]{1,5}$")]
    private static partial Regex ImageExtension();

    [GeneratedRegex(@"\\(lipsum|blindtext|Blindtext|kant|lorem)\b|lorem ipsum|\bArticle item \d|\bexample-image", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderText();

    [GeneratedRegex(@"\$\$.*?\$\$|\$[^$]*\$|\\\(.*?\\\)|\\\[.*?\\\]", RegexOptions.Singleline)]
    private static partial Regex MathSpan();

    [GeneratedRegex(@"^(\s*\\[A-Za-z@]+\*?(\[[^\]]*\])?(\{\})?)+\s*[{}]?\s*$")]
    private static partial Regex MacroAloneText();

    [GeneratedRegex(@"\\[A-Za-z@]+\*?\s*(\[[^\]]*\])?\s*\{\s*$")]
    private static partial Regex CutOpenText();

    [GeneratedRegex(@"^\s*\}+\s*$")]
    private static partial Regex OnlyClosers();

    [GeneratedRegex(@"\b(pdftitle|pdfauthor|pdfsubject|pdfkeywords|pdfcreator|colorlinks|linkcolor|urlcolor|citecolor|filecolor)\s*=|\\(hypersetup|usepackage|documentclass|geometry|newcommand|renewcommand|providecommand|setlength|definecolor|pagestyle|newtheorem|DeclareMathOperator)\b")]
    private static partial Regex PackageSettings();

    [GeneratedRegex(@"^\s*\{?\s*\|?\s*(?:(?:[lcrX]|p\{[^}]*\}|m\{[^}]*\}|@\{[^}]*\})\s*\|?\s*){2,}\}?(?=\s|\{|&|$)")]
    private static partial Regex ColumnSpec();

    [GeneratedRegex(@"\\(include|input|subfile|import|includepdf|InputIfFileExists)\s*\{")]
    private static partial Regex Include();

    [GeneratedRegex(@"\\(begin|end)\s*\{(itemize|enumerate|description|tabular\*?|tabularx|longtable|table\*?|figure\*?|center|flushleft|flushright|minipage|quote|quotation|verbatim|lstlisting|minted|thebibliography|abstract|titlepage|multicols|subfigure|wrapfigure|tikzpicture)\}|(^|\s)\\item\b")]
    private static partial Regex RawEnvironment();

    [GeneratedRegex(@"\\(vspace|hspace|newpage|clearpage|cleardoublepage|centering|raggedright|raggedleft|maketitle|tableofcontents|listoffigures|listoftables|bibliographystyle|bibliography|printbibliography|frontmatter|mainmatter|backmatter|appendix|pagenumbering|thispagestyle|singlespacing|doublespacing|onehalfspacing|linespread|setcounter|addcontentsline|vfill|hfill|bigskip|medskip|smallskip)\b")]
    private static partial Regex LayoutCommand();

    [GeneratedRegex(@"(^|\n)\s*(?<!\\)%")]
    private static partial Regex Comment();

    [GeneratedRegex(@"\\(makecell|multirow|multicolumn|cline|hline|toprule|midrule|bottomrule|begin)\b|\}\}|\\\\")]
    private static partial Regex GarbledCell();

    // @cite{…} / @cite[…] (Lilia's shorthand) and \cite, \citep, \citet, \parencite, \textcite, \autocite… (each command once).
    [GeneratedRegex(@"@cite[\{\[]|\\(?:[a-z]*cite[a-z]*|nocite)\*?(?:\[[^\]]*\]){0,2}\{")]
    private static partial Regex CiteCommand();

    [GeneratedRegex(@"@ref[\{\[]|\\(?:eqref|ref|cref|Cref|autoref|pageref|nameref)\*?\{")]
    private static partial Regex RefCommand();
}
