using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.Blocks;
using Lilia.Core.Entities;
using Lilia.Engines;

namespace Lilia.Api.Features.EpubExport.Services;

public sealed record EpubV2OutlineHeading(int Block, int Level, string Text, string? Number, int File);

/// <summary>A label's target. <see cref="Anchor"/>: an id inside the block (a sub-figure), else the block's own.</summary>
public sealed record EpubV2OutlineTarget(int Block, string Kind, string? Number, string? Text, string? Anchor = null);

public sealed class EpubV2OutlineFile
{
    public required string Name { get; init; }
    public string? Title { get; set; }
}

/// <summary>
/// What the whole document contributes to each block's page, read in one streamed pass before the writing pass:
/// the headings list (chapters, the navigation and the page list), the label index (each label's block, number and
/// file, for cross-references), the numbers of numbered blocks, which file each block goes to, the cited keys, and the
/// title block. Only these facts are kept, never the blocks: memory grows with the number of headings and labels.
///
/// <para>Numbers: a labelled block takes the number its label had in the last compile (the label index the LaTeX side
/// keeps, <c>Document.LabelNumbers</c>), as the PDF prints it; anything else is counted as the Word export counts
/// (headings to the document's numbering depth, theorems by kind, numbered equations, captioned floats).</para>
/// </summary>
public sealed class EpubV2Outline
{
    public List<EpubV2OutlineHeading> Headings { get; } = new();
    public List<EpubV2OutlineFile> Files { get; } = new();
    public List<int> FileOf { get; } = new();
    public Dictionary<int, string> Numbers { get; } = new();
    public Dictionary<int, string> Anchors { get; } = new();
    public Dictionary<string, EpubV2OutlineTarget> Labels { get; } = new(StringComparer.Ordinal);
    public List<string> CitedKeys { get; } = new();
    public List<Block> BibliographyBlocks { get; } = new();
    /// <summary>Where the navigation document sits in the reading order (before file N), when a contents block places it.</summary>
    public int? NavBeforeFile { get; set; }
    public int? BibliographyBlock { get; set; }
    public int? CoverFile { get; set; }
    /// <summary>PDF page markers before a block: the page each labelled heading prints on (first heading of each page).</summary>
    public Dictionary<int, int> PageBefore { get; } = new();
    public string? TitleText { get; set; }
    public string? AuthorText { get; set; }
    public string? DateText { get; set; }
    public string? AbstractText { get; set; }
    public string ProseSample { get; set; } = "";
    public int BlockCount => FileOf.Count;

    public string AnchorOf(int block) => Anchors.TryGetValue(block, out var a) ? a : $"b{block}";

    public string FileName(int file) => file >= 0 && file < Files.Count ? Files[file].Name : Files.Count > 0 ? Files[0].Name : "ch001.xhtml";

    private static readonly Regex CiteKeys = new(
        @"\\(?:no)?cite[a-zA-Z]*\*?(?:\[[^\]]*\]){0,2}\{(?<k>[^}]*)\}|@cite\{(?<k>[^}]*)\}|@cite\[(?<k>[^\]]*)\]", RegexOptions.Compiled);

    public static async Task<EpubV2Outline> BuildAsync(IEpubV2DocumentSource source, EpubV2BlockRenderer renderer,
        EpubV2InlineParser parser, CancellationToken ct = default)
    {
        var o = new EpubV2Outline();
        var doc = source.Document;
        var compiled = LabelNumbers.Parse(doc.LabelNumbers);
        var depth = doc.HeadingNumbering is null or < 0 ? 3 : doc.HeadingNumbering.Value;
        var sections = new int[7];
        var kinds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var equations = 0;
        string Within(int n) => doc.ChapterClass ? $"{Math.Max(sections[1], 0)}.{n}" : n.ToString();
        var seenCites = new HashSet<string>(StringComparer.Ordinal);
        var usedIds = new HashSet<string>(StringComparer.Ordinal);
        var prose = new StringBuilder();
        var needNewFile = true;
        var currentHasContent = false;
        var lastPage = 0;

        var index = -1;
        await foreach (var block in source.BlocksAsync(ct))
        {
            index++;
            using var owned = block.Content;
            var content = block.Content.RootElement;
            var type = block.Type;
            var row = renderer.RowFor(type, content);
            var template = row?.TemplateKey;
            var produces = row is null || !renderer.Target.Drops(row) && template is not ("file-break" or "toc");

            // Which file the block goes to: a row that starts a file closes the current one if it has content.
            if (template == "toc" && !renderer.Target.Drops(row!))
            {
                if (o.NavBeforeFile is null) o.NavBeforeFile = currentHasContent ? o.Files.Count : Math.Max(o.Files.Count - (o.Files.Count > 0 && !currentHasContent ? 1 : 0), 0);
                if (currentHasContent) needNewFile = true;
            }
            else if (row?.FileSplit == "starts-file" && currentHasContent) needNewFile = true;
            if (produces && (needNewFile || o.Files.Count == 0))
            {
                if (o.Files.Count == 0 || currentHasContent) o.Files.Add(new EpubV2OutlineFile { Name = $"ch{o.Files.Count + 1:000}.xhtml" });
                needNewFile = false;
                currentHasContent = false;
            }
            if (o.Files.Count == 0) o.Files.Add(new EpubV2OutlineFile { Name = "ch001.xhtml" });
            var file = o.Files.Count - 1;
            o.FileOf.Add(file);
            if (produces) currentHasContent = true;
            if (template == "cover") o.CoverFile ??= file;

            if (content.ValueKind != JsonValueKind.Object)
            {
                if (content.ValueKind == JsonValueKind.String && prose.Length < 8000) prose.Append(content.GetString()).Append('\n');
                continue;
            }
            if (prose.Length < 8000) prose.Append(DocumentLanguage.Prose(null, new[] { (type, content) })).Append('\n');

            // Cited keys, in the order first cited (every string of every block but the bibliography, as the Word export).
            if (type != BlockTypes.Bibliography) CollectCites(content, o.CitedKeys, seenCites);

            string? number = null;
            switch (type)
            {
                case BlockTypes.Heading:
                {
                    var level = Math.Clamp(EpubV2Json.Int(content, "level", 1), 1, 6);
                    if (!EpubV2Json.IsFalse(content, "numbered") && level <= depth)
                    {
                        sections[level]++;
                        for (var k = level + 1; k < sections.Length; k++) sections[k] = 0;
                        if (doc.ChapterClass && level == 1) { equations = 0; kinds.Remove("#figure"); kinds.Remove("#table"); kinds.Remove("#code"); }
                        number = string.Join(".", Enumerable.Range(1, level).Select(k => Math.Max(sections[k], 0)));
                    }
                    break;
                }
                case BlockTypes.Theorem:
                {
                    var kind = EpubV2Json.Str(content, "theoremType");
                    if (kind.Length == 0) kind = "theorem";
                    if (!kind.Equals("proof", StringComparison.OrdinalIgnoreCase) && !kind.EndsWith('*') && !EpubV2Json.IsFalse(content, "numbered"))
                        number = (kinds[kind] = kinds.GetValueOrDefault(kind) + 1).ToString();
                    break;
                }
                case BlockTypes.Equation:
                {
                    var (mode, numbered) = EquationContent.ReadMode(content);
                    if (!numbered || mode == "inline") break;
                    var src = EquationContent.ReadMathSource(content);
                    var rows = mode is "align" or "gather" || EquationContent.HasTopLevelAlignment(src)
                        ? Math.Max(1, EquationContent.SplitRows(src).Count(r => r.Numbered)) : 1;
                    number = Within(equations + 1);
                    equations += rows;
                    break;
                }
                case BlockTypes.Figure or BlockTypes.Image or BlockTypes.Table or BlockTypes.Code or BlockTypes.Algorithm:
                {
                    if (string.IsNullOrWhiteSpace(EpubV2Json.Str(content, "caption")) && !(type == BlockTypes.Algorithm && EpubV2Json.Str(content, "title").Length > 0)) break;
                    var kindKey = "#" + (type == BlockTypes.Image ? BlockTypes.Figure : type);
                    var n = kinds[kindKey] = kinds.GetValueOrDefault(kindKey) + 1;
                    number = doc.ChapterClass && type != BlockTypes.Algorithm ? Within(n) : n.ToString();
                    break;
                }
                case BlockTypes.Title when o.TitleText is null:
                    o.TitleText = EpubV2InlineParser.Plain(parser.Parse(EpubV2Json.Str(content, "title")));
                    o.AuthorText = EpubV2Json.Str(content, "author");
                    o.DateText = Lilia.Api.Services.DocumentExportService.TitleDate(content);
                    break;
                case BlockTypes.Abstract when o.AbstractText is null:
                    o.AbstractText = EpubV2InlineParser.Plain(parser.Parse(EpubV2Json.Str(content, "text")));
                    break;
                case BlockTypes.Bibliography:
                    o.BibliographyBlock ??= index;
                    o.BibliographyBlocks.Add(new Block { Id = block.Id, Type = type, Content = JsonDocument.Parse(content.GetRawText()) });
                    break;
            }

            // The label index: the block's label, its number as the last compile printed it when there is one.
            var label = EpubV2Json.Str(content, "label").Trim();
            if (label.Length > 0)
            {
                var key = LabelKey.Effective(type == BlockTypes.Image ? BlockTypes.Figure : type, label);
                if (compiled.TryGetValue(key, out var aux))
                {
                    if (!string.IsNullOrEmpty(aux.Number) && !aux.Number.Contains('\\')) number = aux.Number;
                    // EPUB 2 has no page list in this export (no nav document; its pages carry no page markers).
                    if (type == BlockTypes.Heading && aux.Page is int page && page > lastPage && !renderer.Target.IsEpub2)
                    {
                        o.PageBefore[index] = page;
                        lastPage = page;
                    }
                }
                var id = EpubV2Xml.Id(key);
                var unique = id;
                for (var k = 2; !usedIds.Add(unique); k++) unique = $"{id}-{k}";
                o.Anchors[index] = unique;
                o.Labels.TryAdd(key, new EpubV2OutlineTarget(index, type, number,
                    type == BlockTypes.Heading ? EpubV2InlineParser.Plain(parser.Parse(HeadingAnchor.WithoutTypedNumber(EpubV2Json.Str(content, "text")))) : null));
            }
            if (number is not null) o.Numbers[index] = number;

            // Sub-figures' labels (piece 2): "1a", "1b"… (the compile's number when it has one), each linking to its own
            // figure inside the block (the writer's id token "sub{k}" resolves to b{index}-sub{k}).
            if (type is BlockTypes.Figure or BlockTypes.Image && content.TryGetProperty("subfigures", out var subs) && subs.ValueKind == JsonValueKind.Array)
            {
                var k = 0;
                foreach (var sub in subs.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object))
                {
                    var letter = TableLayout.MarkFor(k);
                    k++;
                    var subLabel = EpubV2Json.Str(sub, "label").Trim();
                    if (subLabel.Length == 0) continue;
                    var subKey = LabelKey.Effective(BlockTypes.Figure, subLabel);
                    var subNumber = compiled.TryGetValue(subKey, out var subAux) && !string.IsNullOrEmpty(subAux.Number) && !subAux.Number.Contains('\\')
                        ? subAux.Number : number is null ? letter : number + letter;
                    o.Labels.TryAdd(subKey, new EpubV2OutlineTarget(index, BlockTypes.Figure, subNumber, null, $"b{index}-sub{k}"));
                }
            }

            if (type == BlockTypes.Heading)
            {
                var level = Math.Clamp(EpubV2Json.Int(content, "level", 1), 1, 6);
                var text = EpubV2InlineParser.Plain(parser.Parse(HeadingAnchor.WithoutTypedNumber(EpubV2Json.Str(content, "text"))));
                if (text.Length == 0) text = number ?? "Section";
                o.Headings.Add(new EpubV2OutlineHeading(index, level, text, number, file));
                o.Files[file].Title ??= text;
            }
        }

        if (o.Files.Count == 0) o.Files.Add(new EpubV2OutlineFile { Name = "ch001.xhtml" });
        if (o.TitleText is { Length: > 0 } t) o.Files[0].Title ??= t;
        o.ProseSample = prose.ToString();
        return o;
    }

    private static void CollectCites(JsonElement el, List<string> keys, HashSet<string> seen)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.String:
                var s = el.GetString() ?? "";
                if (s.Contains("cite", StringComparison.Ordinal))
                    foreach (Match m in CiteKeys.Matches(s))
                        foreach (var k in m.Groups["k"].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
                            if (seen.Add(k)) keys.Add(k);
                break;
            case JsonValueKind.Object:
                foreach (var p in el.EnumerateObject()) CollectCites(p.Value, keys, seen);
                break;
            case JsonValueKind.Array:
                foreach (var x in el.EnumerateArray()) CollectCites(x, keys, seen);
                break;
        }
    }
}
