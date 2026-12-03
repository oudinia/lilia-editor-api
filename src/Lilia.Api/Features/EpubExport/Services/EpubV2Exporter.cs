using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lilia.Core.Entities;
using Lilia.Engines;
using SkiaSharp;

namespace Lilia.Api.Features.EpubExport.Services;

public sealed record EpubV2ExportResult(
    string Target, int Blocks, int Files, int FragmentsFromCache, int FragmentsWritten, IReadOnlyList<string> Warnings,
    IReadOnlyCollection<(string Kind, string Name)> Constructs);

/// <summary>
/// The EPUB v2 export (piece 1, 3 Dec 2026): a document's blocks to an EPUB 3 file (3.4 by default), driven by the
/// #671 catalog, block by block.
///
/// <list type="number">
/// <item>The outline pass streams the blocks once and keeps only the headings list, the label index, numbers and
/// each block's file (<see cref="EpubV2Outline"/>).</item>
/// <item>The writing pass streams them again. Each block becomes its own fragment (<see cref="EpubV2BlockRenderer"/>,
/// cached per block), its tokens are filled from the outline, and it is written straight into its chapter's entry of
/// the zip: no whole-document string or DOM is ever built.</item>
/// <item>The navigation document (contents, landmarks, page list) comes from the headings list; the package document
/// is written last, from the catalog's metadata rules and what the chapters needed.</item>
/// </list>
/// </summary>
public sealed class EpubV2Exporter
{
    private readonly EpubV2CatalogProvider _catalogs;
    private readonly IEpubV2MathConverter _math;
    private readonly IEpubV2FragmentCache _cache;
    private readonly ILogger<EpubV2Exporter> _logger;

    public EpubV2Exporter(EpubV2CatalogProvider catalogs, IEpubV2MathConverter math, IEpubV2FragmentCache cache, ILogger<EpubV2Exporter> logger)
    {
        _catalogs = catalogs;
        _math = math;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>The target named by <paramref name="version"/>, or why it can't be written.</summary>
    public async Task<(EpubV2Target? Target, string? Error)> ResolveTargetAsync(string? version, CancellationToken ct = default)
    {
        var catalog = await _catalogs.GetAsync(ct);
        var target = EpubV2Target.Resolve(catalog, version, out var error);
        return (target, error);
    }

    public async Task<EpubV2ExportResult> ExportAsync(IEpubV2DocumentSource source, EpubV2Target target, Stream output, CancellationToken ct = default)
    {
        var catalog = target.Catalog;
        var doc = source.Document;

        var macros = MathMacros.ForEditor(doc.CustomPreamble);
        var parser = new EpubV2InlineParser(catalog);
        // A first renderer only routes blocks to rows for the outline (no fragment is written by it).
        var router = new EpubV2BlockRenderer(catalog, target, _math, _cache, macros, LanguageNames.English, null);
        var outline = await EpubV2Outline.BuildAsync(source, router, parser, ct);

        var language = DocumentLanguage.For(new Document
        {
            Title = doc.Title, Language = doc.Language,
            Blocks = new List<Block> { new() { Type = BlockTypes.Paragraph, Content = JsonDocument.Parse(JsonSerializer.Serialize(new { text = outline.ProseSample })) } },
        });
        var names = DocumentLanguage.Names(language);
        var renderer = new EpubV2BlockRenderer(catalog, target, _math, _cache, macros, names, DocumentLanguage.TheoremNames(language));

        var bibliography = await BibliographyAsync(source, outline, ct);
        var state = new EpubV2WriteState(target, outline, doc, names, language, bibliography, source);
        if (bibliography.Count > 0 && outline.BibliographyBlock is null)
        {
            // Cited references and no bibliography block: the references get a file of their own, at the end.
            outline.Files.Add(new EpubV2OutlineFile { Name = $"ch{outline.Files.Count + 1:000}.xhtml", Title = names.References });
            state.BibliographyFile = outline.Files.Count - 1;
        }
        else if (outline.BibliographyBlock is { } bb) state.BibliographyFile = outline.FileOf[bb];

        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, Encoding.UTF8);
        WriteEntry(zip, "mimetype", "application/epub+zip", CompressionLevel.NoCompression);
        WriteEntry(zip, "META-INF/container.xml",
            "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<container version=\"1.0\" xmlns=\"urn:oasis:names:tc:opendocument:xmlns:container\">" +
            "<rootfiles><rootfile full-path=\"EPUB/package.opf\" media-type=\"application/oebps-package+xml\"/></rootfiles></container>\n");
        WriteEntry(zip, "EPUB/lilia.css", Css);
        state.Manifest.Add(new EpubV2ManifestItem("css", "lilia.css", "text/css", null));

        var index = -1;
        await foreach (var block in source.BlocksAsync(ct))
        {
            index++;
            using var owned = block.Content;
            var file = index < outline.FileOf.Count ? outline.FileOf[index] : outline.Files.Count - 1;
            var fragment = await renderer.RenderAsync(block.Type, block.Content.RootElement, block.ContentHash);
            if (fragment.Xhtml.Length == 0 && fragment.Notes.Length == 0 && !outline.PageBefore.ContainsKey(index))
            {
                state.Absorb(fragment, writeWarnings: true);
                continue;
            }
            if (state.CurrentFile != file)
            {
                await state.CloseFileAsync(zip, ct);
                state.OpenFile(zip, file);
            }
            await state.WriteBlockAsync(index, fragment, ct);
        }
        await state.CloseFileAsync(zip, ct);
        if (state.Spine.Count == 0)
        {
            // A document with nothing to show is still a valid book: one page with its title.
            state.OpenFile(zip, 0);
            await state.Writer!.WriteAsync($"<h1>{EpubV2Xml.Text(doc.Title)}</h1>\n");
            await state.CloseFileAsync(zip, ct);
        }

        if (state.BibliographyFile is { } bf && outline.BibliographyBlock is null)
        {
            state.OpenFile(zip, bf);
            var row = catalog.Mapping(BlockTypes.Bibliography, "");
            var s = new StringBuilder();
            var tag = row is null ? null : OpenTagFor(target, row, "references");
            if (tag is not null) s.Append(tag.Value.Open);
            s.Append("<h2>").Append(EpubV2Xml.Text(names.References)).Append("</h2>");
            s.Append(state.BibliographyList());
            if (tag is not null) s.Append(tag.Value.Close);
            await state.Writer!.WriteAsync(s.ToString());
            await state.CloseFileAsync(zip, ct);
        }

        WriteNav(zip, state);
        if (target.Supports("nav-type", "ncx")) WriteNcx(zip, state);
        WritePackage(zip, state);

        _logger.LogInformation("[EpubV2] {Doc}: {Blocks} blocks, {Files} files, {Hits} fragments from cache, {Misses} written, {Warnings} warnings ({Target})",
            doc.Id, index + 1, outline.Files.Count, renderer.Hits, renderer.Misses, state.Warnings.Count, target.Slug);
        return new EpubV2ExportResult(target.Slug, index + 1, outline.Files.Count, renderer.Hits, renderer.Misses,
            state.Warnings.Distinct().ToList(), target.Written.ToList());
    }

    private static (string Open, string Close)? OpenTagFor(EpubV2Target target, Core.Entities.Epub.EpubBlockMapping row, string id)
    {
        var name = target.Element(row.ElementId);
        if (name is null) return null;
        var sb = new StringBuilder("<").Append(name).Append(" id=\"").Append(id).Append('"');
        if (target.Semantic(row.EpubTypeId) is { } t) sb.Append(" epub:type=\"").Append(t).Append('"');
        if (target.Semantic(row.AriaRoleId) is { } r) sb.Append(" role=\"").Append(r).Append('"');
        return (sb.Append('>').ToString(), $"</{name}>");
    }

    private static void WriteEntry(ZipArchive zip, string path, string text, CompressionLevel level = CompressionLevel.Optimal)
    {
        var entry = zip.CreateEntry(path, level);
        using var s = entry.Open();
        var bytes = new UTF8Encoding(false).GetBytes(text);
        s.Write(bytes, 0, bytes.Length);
    }

    // ── Bibliography ─────────────────────────────────────────────────

    public sealed record EpubV2BibItem(string Key, string Anchor, int Number, string Html);

    /// <summary>
    /// The references, as the Word export lists them (MCP-98): the document's entries and the bibliography block's own
    /// lines, the cited ones, ordered as BibTeX's plain style prints them, numbered.
    /// </summary>
    private static async Task<List<EpubV2BibItem>> BibliographyAsync(IEpubV2DocumentSource source, EpubV2Outline outline, CancellationToken ct)
    {
        var stored = (await source.BibliographyAsync(ct)).ToList();
        var all = Lilia.Api.Services.LaTeXExportService.WithTextEntries(outline.BibliographyBlocks, stored);
        foreach (var b in outline.BibliographyBlocks) b.Content.Dispose();
        var cited = outline.CitedKeys;
        var firstCited = cited.Select((k, i) => (k, i)).GroupBy(x => x.k).ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);
        if (outline.BibliographyBlock is null && cited.Count == 0) return new List<EpubV2BibItem>();
        var listed = all
            .Where(e => cited.Count == 0 || cited.Contains("*") || firstCited.ContainsKey(e.CiteKey))
            .Select(e => (Entry: e, Fields: Fields(e)))
            .OrderBy(e => BibTeXField.ShortAuthors(e.Fields.GetValueOrDefault("author")), StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => e.Fields.GetValueOrDefault("year") ?? "", StringComparer.Ordinal)
            .ThenBy(e => e.Fields.GetValueOrDefault("title") ?? "", StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(e => firstCited.GetValueOrDefault(e.Entry.CiteKey, int.MaxValue))
            .ToList();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<EpubV2BibItem>();
        foreach (var (entry, fields) in listed)
        {
            var anchor = EpubV2Xml.Id("bib-" + entry.CiteKey);
            for (var k = 2; !used.Add(anchor); k++) anchor = EpubV2Xml.Id($"bib-{entry.CiteKey}-{k}");
            items.Add(new EpubV2BibItem(entry.CiteKey, anchor, items.Count + 1, FormatEntry(fields)));
        }
        return items;
    }

    private static Dictionary<string, string> Fields(BibliographyEntry e)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (e.Data?.RootElement.ValueKind == JsonValueKind.Object)
            foreach (var p in e.Data.RootElement.EnumerateObject())
                fields[p.Name] = BibTeXField.ToPlain(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString());
        return fields;
    }

    private static string FormatEntry(Dictionary<string, string> f)
    {
        string? F(params string[] names) => names.Select(n => f.GetValueOrDefault(n)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
        var sb = new StringBuilder();
        void Part(string? text, bool italic = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            if (sb.Length > 0) sb.Append(' ');
            var t = EpubV2Xml.Text(text.TrimEnd('.'));
            sb.Append(italic ? $"<em>{t}</em>" : t).Append('.');
        }
        Part(F("author", "authors", "editor")?.Replace(" and ", ", "));
        Part(F("title"));
        Part(F("journal", "booktitle", "journaltitle"), italic: true);
        var vol = F("volume");
        var num = F("number", "issue");
        var pages = F("pages");
        var details = string.Join(", ", new[] { vol is null ? null : num is null ? vol : $"{vol}({num})", pages is null ? null : $"pp. {pages}" }.Where(x => x is not null));
        Part(details);
        Part(F("publisher", "institution", "school", "organization"));
        Part(F("year", "date"));
        Part(F("note", "howpublished"));
        var doi = F("doi");
        var url = doi is not null ? (doi.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? doi : "https://doi.org/" + doi) : F("url");
        if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
            sb.Append(' ').Append("<a href=\"").Append(EpubV2Xml.Attr(u.AbsoluteUri)).Append("\">").Append(EpubV2Xml.Text(doi is not null ? "doi:" + doi : url)).Append("</a>");
        return sb.Length == 0 ? "" : sb.ToString();
    }

    // ── Writing state: the open chapter, the manifest, tokens ────────

    private sealed record EpubV2ManifestItem(string Id, string Href, string MediaType, string? Properties);

    private sealed class EpubV2WriteState
    {
        public EpubV2Target Target { get; }
        public EpubV2Outline Outline { get; }
        public EpubV2SourceDocument Doc { get; }
        public LanguageNames Names { get; }
        public LanguageSpec Language { get; }
        public List<EpubV2BibItem> Bibliography { get; }
        public IEpubV2DocumentSource Source { get; }
        public List<EpubV2ManifestItem> Manifest { get; } = new();
        public List<string> Spine { get; } = new();
        public List<string> Warnings { get; } = new();
        public int? BibliographyFile { get; set; }
        public int CurrentFile { get; private set; } = -1;
        public StreamWriter? Writer { get; private set; }
        public bool HasMath { get; private set; }
        public int Images { get; private set; }
        public int ImagesWithoutAlt { get; private set; }
        public bool HasPageList => Outline.PageBefore.Count > 0;

        private readonly Dictionary<string, string> _bibAnchors;
        private readonly Dictionary<string, EpubV2BibItem> _bibByKey;
        private readonly Stack<(int Level, string Close)> _sections = new();
        private readonly HashSet<string> _fileProperties = new(StringComparer.Ordinal);
        private readonly List<(int Block, string Notes)> _notes = new();
        private readonly Dictionary<(int, string), int> _noteNumbers = new();
        private readonly Dictionary<string, string> _imageHrefs = new(StringComparer.Ordinal);
        private readonly List<(string Href, byte[] Data, string Mime, string? Props)> _pendingImages = new();
        private readonly HashSet<string> _imageProps = new(StringComparer.Ordinal);
        private readonly HashSet<int> _writtenFiles = new();
        private Stream? _entryStream;

        public EpubV2WriteState(EpubV2Target target, EpubV2Outline outline, EpubV2SourceDocument doc, LanguageNames names, LanguageSpec language,
            List<EpubV2BibItem> bibliography, IEpubV2DocumentSource source)
        {
            Target = target; Outline = outline; Doc = doc; Names = names; Language = language; Bibliography = bibliography; Source = source;
            _bibByKey = bibliography.GroupBy(b => b.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            _bibAnchors = _bibByKey.ToDictionary(b => b.Key, b => b.Value.Anchor, StringComparer.Ordinal);
        }

        public void Absorb(EpubV2Fragment f, bool writeWarnings)
        {
            if (writeWarnings) Warnings.AddRange(f.Warnings);
            HasMath |= f.HasMath;
            Images += f.Images;
            ImagesWithoutAlt += f.ImagesWithoutAlt;
        }

        public string Title(int file) => Outline.Files[file].Title ?? Outline.TitleText ?? Doc.Title;

        public void OpenFile(ZipArchive zip, int file)
        {
            CurrentFile = file;
            _writtenFiles.Add(file);
            var entry = zip.CreateEntry("EPUB/" + Outline.FileName(file), CompressionLevel.Optimal);
            _entryStream = entry.Open();
            Writer = new StreamWriter(_entryStream, new UTF8Encoding(false), bufferSize: 16 * 1024);
            Writer.Write(XhtmlHead(Title(file), "lilia.css"));
            Writer.Write("<body>\n");
        }

        public string XhtmlHead(string title, string? css)
        {
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<!DOCTYPE html>\n<html xmlns=\"http://www.w3.org/1999/xhtml\"");
            if (Target.Attribute("epub:type")) sb.Append(" xmlns:epub=\"http://www.idpf.org/2007/ops\"");
            if (Target.Attribute("lang")) sb.Append(" lang=\"").Append(Language.Code).Append('"');
            if (Target.Attribute("xml:lang")) sb.Append(" xml:lang=\"").Append(Language.Code).Append('"');
            if (Language.Rtl && Target.Attribute("dir")) sb.Append(" dir=\"rtl\"");
            sb.Append(">\n<head>\n<meta charset=\"utf-8\"/>\n<title>").Append(EpubV2Xml.Text(title)).Append("</title>\n");
            if (css is not null) sb.Append("<link rel=\"stylesheet\" type=\"text/css\" href=\"").Append(css).Append("\"/>\n");
            return sb.Append("</head>\n").ToString();
        }

        public async Task WriteBlockAsync(int block, EpubV2Fragment f, CancellationToken ct)
        {
            Absorb(f, writeWarnings: true);
            foreach (var p in f.Properties) _fileProperties.Add(p);
            if (Outline.PageBefore.TryGetValue(block, out var page)) await Writer!.WriteAsync(PageMarker(page));
            if (f.SectionLevel is { } level && f.SectionOpen is not null && f.SectionClose is not null)
            {
                while (_sections.Count > 0 && _sections.Peek().Level >= level) await Writer!.WriteAsync(_sections.Pop().Close);
                await Writer!.WriteAsync(f.SectionOpen);
                _sections.Push((level, f.SectionClose));
            }
            if (f.Xhtml.Length > 0)
            {
                await Writer!.WriteAsync(await ResolveAsync(f.Xhtml, block, ct));
                await Writer.WriteAsync('\n');
            }
            if (f.Notes.Length > 0) _notes.Add((block, f.Notes));
        }

        private string PageMarker(int page)
        {
            var row = Target.Catalog.Mapping(BlockTypes.PageBreak, "");
            var span = row is null ? null : Target.Element(row.ElementId);
            if (span is null) return "";
            var sb = new StringBuilder("<").Append(span).Append(" id=\"page-").Append(page).Append('"');
            if (Target.Semantic(row!.EpubTypeId) is { } t) sb.Append(" epub:type=\"").Append(t).Append('"');
            if (Target.Semantic(row.AriaRoleId) is { } r) sb.Append(" role=\"").Append(r).Append('"');
            return sb.Append(" aria-label=\"").Append(page).Append("\"></").Append(span).Append(">\n").ToString();
        }

        public async Task CloseFileAsync(ZipArchive zip, CancellationToken ct)
        {
            if (Writer is null) return;
            while (_sections.Count > 0) await Writer.WriteAsync(_sections.Pop().Close);
            foreach (var (block, notes) in _notes) await Writer.WriteAsync(await ResolveAsync(notes, block, ct) + "\n");
            await Writer.WriteAsync("</body>\n</html>\n");
            await Writer.FlushAsync(ct);
            await Writer.DisposeAsync();
            Writer = null;
            _entryStream = null;
            var name = Outline.FileName(CurrentFile);
            var id = Path.GetFileNameWithoutExtension(name);
            var props = _fileProperties.Count > 0 ? string.Join(' ', _fileProperties.OrderBy(p => p, StringComparer.Ordinal)) : null;
            Manifest.Add(new EpubV2ManifestItem(id, name, "application/xhtml+xml", props));
            Spine.Add(id);
            _fileProperties.Clear();
            _notes.Clear();
            _noteNumbers.Clear();
            // The pictures this chapter named, now that its entry is closed (a zip writes one entry at a time).
            foreach (var (href, data, mime, p) in _pendingImages)
            {
                var entry = zip.CreateEntry("EPUB/" + href, mime is "image/png" or "image/jpeg" or "image/gif" or "image/webp" ? CompressionLevel.NoCompression : CompressionLevel.Optimal);
                await using var s = entry.Open();
                await s.WriteAsync(data, ct);
                Manifest.Add(new EpubV2ManifestItem(Path.GetFileNameWithoutExtension(href), href, mime, p));
            }
            _pendingImages.Clear();
        }

        // ── Tokens ──

        private async Task<string> ResolveAsync(string text, int block, CancellationToken ct)
        {
            if (text.IndexOf(EpubV2Tokens.Open) < 0) return text;
            var sb = new StringBuilder(text.Length + 64);
            var at = 0;
            foreach (var (start, end, op, arg) in EpubV2Tokens.Find(text))
            {
                sb.Append(text, at, start - at);
                sb.Append(await TokenAsync(op, arg, block, ct));
                at = end;
            }
            sb.Append(text, at, text.Length - at);
            return sb.ToString();
        }

        private string? NumberOf(int block) => Outline.Numbers.TryGetValue(block, out var n) ? n : null;

        private async Task<string> TokenAsync(string op, string arg, int block, CancellationToken ct)
        {
            switch (op)
            {
                case "self": return Outline.AnchorOf(block);
                case "id": return $"b{block}-{arg}";
                case "secno": return NumberOf(block) is { } s ? $"<span class=\"secno\">{EpubV2Xml.Text(s)}</span> " : "";
                case "caption": return EpubV2Xml.Text(NumberOf(block) is { } c ? $"{arg} {c}" : arg);
                case "eqno": return NumberOf(block) is { } e ? $"<span class=\"eq-number\">({EpubV2Xml.Text(e)})</span>" : "";
                case "num": return NumberOf(block) is { } n ? EpubV2Xml.Text(arg + n) : "";
                case "doctitle": return EpubV2Xml.Text(Doc.Title);
                case "fn":
                    if (!_noteNumbers.TryGetValue((block, arg), out var fn)) _noteNumbers[(block, arg)] = fn = _noteNumbers.Count + 1;
                    return fn.ToString();
                case "xref": return Xref(arg);
                case "cite": return Cite(arg);
                case "bib": return BibliographyList();
                case "img": return await ImageAsync(arg, ct);
                default: return "";
            }
        }

        private (string Element, string Attrs)? LinkElement(string markKey)
        {
            if (!Target.Catalog.Inlines.TryGetValue(markKey, out var row)) return null;
            var el = Target.Element(row.ElementId);
            if (el is null) return null;
            var attrs = new StringBuilder();
            if (Target.Semantic(row.EpubTypeId) is { } t) attrs.Append(" epub:type=\"").Append(t).Append('"');
            if (Target.Semantic(row.AriaRoleId) is { } r) attrs.Append(" role=\"").Append(r).Append('"');
            return (el, attrs.ToString());
        }

        private static readonly string[] BarePrefixes = { "eq:", "fig:", "tbl:", "tab:", "alg:", "thm:", "sec:" };

        private string Xref(string arg)
        {
            var parts = arg.Split('\u001F');
            var (form, key, kind) = (parts[0], parts.Length > 1 ? parts[1] : "", parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null);
            if (!Outline.Labels.TryGetValue(key, out var target))
                foreach (var p in BarePrefixes)
                    if (Outline.Labels.TryGetValue(p + key, out target)) break;
            if (target is null)
            {
                Warnings.Add($"a reference to an unknown label: {key}");
                return EpubV2Xml.Text(kind is null ? $"[{key}]" : $"{kind} [{key}]");
            }
            var number = target.Number ?? target.Text ?? key;
            var text = form == "eqref" ? $"({number})" : number;
            if (kind is not null) text = $"{kind} {text}";
            var href = $"{Outline.FileName(Outline.FileOf[target.Block])}#{Outline.AnchorOf(target.Block)}";
            var link = LinkElement("xref");
            return link is { } l
                ? $"<{l.Element} href=\"{EpubV2Xml.Attr(href)}\"{l.Attrs}>{EpubV2Xml.Text(text)}</{l.Element}>"
                : EpubV2Xml.Text(text);
        }

        private string Cite(string arg)
        {
            var keys = arg.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var link = LinkElement("cite");
            var parts = new List<string>();
            foreach (var key in keys)
            {
                if (_bibByKey.TryGetValue(key, out var item) && BibliographyFile is { } bf && link is { } l)
                    parts.Add($"<{l.Element} href=\"{EpubV2Xml.Attr(Outline.FileName(bf))}#{item.Anchor}\"{l.Attrs}>{item.Number}</{l.Element}>");
                else
                {
                    Warnings.Add($"a citation of a reference the document doesn't have: {key}");
                    parts.Add(EpubV2Xml.Text(key));
                }
            }
            return "[" + string.Join(", ", parts) + "]";
        }

        public string BibliographyList()
        {
            if (Bibliography.Count == 0) return "<p class=\"no-references\">—</p>";
            var row = Target.Catalog.Mapping(BlockTypes.Bibliography, "");
            var ol = (row is null ? null : Target.Element(row.InnerElementId)) ?? "ol";
            var entryType = Target.SemanticNamed("structural-semantic", "biblioentry");
            var sb = new StringBuilder("<").Append(ol).Append(" class=\"references\">");
            foreach (var item in Bibliography)
            {
                sb.Append("<li id=\"").Append(item.Anchor).Append('"');
                if (entryType is not null) sb.Append(" epub:type=\"").Append(entryType).Append('"');
                sb.Append("><span class=\"ref-number\">[").Append(item.Number).Append("]</span> ")
                  .Append(item.Html.Length > 0 ? item.Html : EpubV2Xml.Text(item.Key)).Append("</li>");
            }
            return sb.Append("</").Append(ol).Append('>').ToString();
        }

        private async Task<string> ImageAsync(string json, CancellationToken ct)
        {
            using var args = JsonDocument.Parse(json);
            var root = args.RootElement;
            var src = EpubV2Json.Str(root, "src");
            var alt = EpubV2Json.Str(root, "alt");
            var role = EpubV2Json.Str(root, "role");
            var props = root.TryGetProperty("props", out var p) && p.ValueKind == JsonValueKind.Array
                ? string.Join(' ', p.EnumerateArray().Select(x => x.GetString())) : null;
            if (!_imageHrefs.TryGetValue(src, out var href))
            {
                EpubV2Image? image = null;
                try
                {
                    image = src.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ? FromDataUri(src) : await Source.ImageAsync(src, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Warnings.Add($"an image could not be read ({ex.GetType().Name})");
                }
                image = image is null ? null : ForTarget(image);
                if (image is null)
                {
                    Warnings.Add(src.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                        ? "an image that isn't one of the document's files was left out (remote images are never fetched)"
                        : "an image could not be packed into the book");
                    return $"<span class=\"lilia-missing-image\">{EpubV2Xml.Text(alt.Length > 0 ? $"[{alt}]" : "[Image]")}</span>";
                }
                var ext = image.MediaType switch { "image/jpeg" => "jpg", "image/gif" => "gif", "image/svg+xml" => "svg", "image/webp" => "webp", _ => "png" };
                href = $"images/img{_imageHrefs.Count + 1:000}.{ext}";
                _imageHrefs[src] = href;
                if (!string.IsNullOrWhiteSpace(props)) _imageProps.Add(href);
                _pendingImages.Add((href, image.Data, image.MediaType, string.IsNullOrWhiteSpace(props) ? null : props));
            }
            var sb = new StringBuilder("<img src=\"").Append(href).Append("\" alt=\"").Append(EpubV2Xml.Attr(alt)).Append('"');
            if (role.Length > 0) sb.Append(" role=\"").Append(EpubV2Xml.Attr(role)).Append('"');
            return sb.Append("/>").ToString();
        }

        private static EpubV2Image? FromDataUri(string uri)
        {
            var comma = uri.IndexOf(',');
            if (comma < 0) return null;
            var header = uri[5..comma];
            var mime = header.Split(';')[0].Trim().ToLowerInvariant();
            try
            {
                var data = header.Contains("base64", StringComparison.OrdinalIgnoreCase)
                    ? Convert.FromBase64String(uri[(comma + 1)..])
                    : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(uri[(comma + 1)..]));
                return data.Length == 0 ? null : new EpubV2Image(data, mime.Length > 0 ? mime : "image/png");
            }
            catch (FormatException)
            {
                return null;
            }
        }

        /// <summary>The picture in a media type the target has; another (AVIF, JPEG XL, WebP before 3.3) is converted to PNG,
        /// as the media type's catalog row says (fallback <c>convert</c>).</summary>
        private EpubV2Image? ForTarget(EpubV2Image image)
        {
            var mime = image.MediaType.ToLowerInvariant() == "image/jpg" ? "image/jpeg" : image.MediaType.ToLowerInvariant();
            if (Target.Use("media-type", mime)) return image with { MediaType = mime };
            try
            {
                using var bitmap = SKBitmap.Decode(image.Data);
                if (bitmap is null) return null;
                using var png = SKImage.FromBitmap(bitmap).Encode(SKEncodedImageFormat.Png, 100);
                Target.Use("media-type", "image/png");
                return new EpubV2Image(png.ToArray(), "image/png");
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    // ── Navigation, NCX, package ─────────────────────────────────────

    private static void WriteNav(ZipArchive zip, EpubV2WriteState st)
    {
        var t = st.Target;
        var o = st.Outline;
        var sb = new StringBuilder(st.XhtmlHead(st.Names.Contents, "lilia.css")).Append("<body>\n");
        var tocRow = t.Catalog.Mapping(BlockTypes.TableOfContents, "");
        var navEl = t.ElementNamed("nav") ?? "div";
        sb.Append('<').Append(navEl).Append(" id=\"toc\"");
        if (t.SemanticNamed("structural-semantic", "toc") is { } tocType && t.Use("nav-type", "toc")) sb.Append(" epub:type=\"").Append(tocType).Append('"');
        if (tocRow is not null && t.Semantic(tocRow.AriaRoleId) is { } tocRole) sb.Append(" role=\"").Append(tocRole).Append('"');
        sb.Append(">\n<h1>").Append(EpubV2Xml.Text(st.Names.Contents)).Append("</h1>\n");
        var entries = o.Headings.Select(h => (h.Level, Href: $"{o.FileName(h.File)}#{o.AnchorOf(h.Block)}", Text: h.Number is null ? h.Text : $"{h.Number} {h.Text}")).ToList();
        if (entries.Count == 0)
            entries = o.Files.Select((f, i) => (1, f.Name, st.Title(i))).ToList();
        if (st.BibliographyFile is { } bf && o.BibliographyBlock is null) entries.Add((1, o.FileName(bf), st.Names.References));
        sb.Append(NestedList(entries));
        sb.Append("</").Append(navEl).Append(">\n");

        // Landmarks: each one's epub:type from the catalog, written only when the target has it.
        var landmarks = new List<(string Type, string Href, string Text)>();
        if (o.CoverFile is { } cf) landmarks.Add(("cover", o.FileName(cf), "Cover"));
        if (o.NavBeforeFile is not null) landmarks.Add(("toc", "nav.xhtml#toc", st.Names.Contents));
        var body = o.Headings.FirstOrDefault(h => h.Level == 1) ?? o.Headings.FirstOrDefault();
        landmarks.Add(("bodymatter", body is null ? o.FileName(0) : $"{o.FileName(body.File)}#{o.AnchorOf(body.Block)}", body?.Text ?? st.Title(0)));
        if (st.BibliographyFile is { } bib)
            landmarks.Add(("bibliography", o.BibliographyBlock is { } bb ? $"{o.FileName(bib)}#{o.AnchorOf(bb)}" : $"{o.FileName(bib)}#references", st.Names.References));
        var lm = landmarks.Where(l => t.Supports("structural-semantic", l.Type)).ToList();
        if (lm.Count > 0 && t.Use("nav-type", "landmarks") && t.SemanticNamed("structural-semantic", "landmarks") is { } lmType)
        {
            sb.Append('<').Append(navEl).Append(" epub:type=\"").Append(lmType).Append("\" hidden=\"hidden\">\n<h2>Landmarks</h2>\n<ol>\n");
            foreach (var (type, href, text) in lm)
                sb.Append("<li><a epub:type=\"").Append(t.SemanticNamed("structural-semantic", type)).Append("\" href=\"").Append(EpubV2Xml.Attr(href)).Append("\">")
                  .Append(EpubV2Xml.Text(text)).Append("</a></li>\n");
            sb.Append("</ol>\n</").Append(navEl).Append(">\n");
        }

        // The page list: the PDF page each labelled heading prints on (the last compile's label index).
        if (st.HasPageList && t.Use("nav-type", "page-list") && t.SemanticNamed("structural-semantic", "page-list") is { } plType)
        {
            sb.Append('<').Append(navEl).Append(" epub:type=\"").Append(plType).Append("\" hidden=\"hidden\">\n<h2>Pages</h2>\n<ol>\n");
            foreach (var (block, page) in o.PageBefore.OrderBy(p => p.Key))
                sb.Append("<li><a href=\"").Append(o.FileName(o.FileOf[block])).Append("#page-").Append(page).Append("\">").Append(page).Append("</a></li>\n");
            sb.Append("</ol>\n</").Append(navEl).Append(">\n");
        }
        sb.Append("</body>\n</html>\n");
        WriteEntry(zip, "EPUB/nav.xhtml", sb.ToString());
        st.Manifest.Add(new EpubV2ManifestItem("nav", "nav.xhtml", "application/xhtml+xml", t.ManifestProperty("nav") ? "nav" : null));
    }

    private static string NestedList(List<(int Level, string Href, string Text)> entries)
    {
        var sb = new StringBuilder("<ol>\n");
        var stack = new Stack<int>();
        stack.Push(entries.Count > 0 ? entries[0].Level : 1);
        var open = false;
        foreach (var (level, href, text) in entries)
        {
            if (open && level > stack.Peek()) { sb.Append("\n<ol>\n"); stack.Push(level); open = false; }
            else
            {
                if (open) sb.Append("</li>\n");
                while (stack.Count > 1 && level < stack.Peek()) { stack.Pop(); sb.Append("</ol>\n</li>\n"); }
            }
            sb.Append("<li><a href=\"").Append(EpubV2Xml.Attr(href)).Append("\">").Append(EpubV2Xml.Text(text)).Append("</a>");
            open = true;
        }
        if (open) sb.Append("</li>\n");
        while (stack.Count > 1) { stack.Pop(); sb.Append("</ol>\n</li>\n"); }
        if (entries.Count == 0) sb.Append("<li><span>—</span></li>\n");
        return sb.Append("</ol>\n").ToString();
    }

    private static void WriteNcx(ZipArchive zip, EpubV2WriteState st)
    {
        var o = st.Outline;
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<ncx xmlns=\"http://www.daisy.org/z3986/2005/ncx/\" version=\"2005-1\">\n<head>\n")
            .Append("<meta name=\"dtb:uid\" content=\"").Append(Identifier(st.Doc.Id)).Append("\"/>\n</head>\n<docTitle><text>")
            .Append(EpubV2Xml.Text(st.Doc.Title)).Append("</text></docTitle>\n<navMap>\n");
        var entries = o.Headings.Select(h => (h.Level, Href: $"{o.FileName(h.File)}#{o.AnchorOf(h.Block)}", Text: h.Number is null ? h.Text : $"{h.Number} {h.Text}")).ToList();
        if (entries.Count == 0) entries = o.Files.Select((f, i) => (1, f.Name, st.Title(i))).ToList();
        var depth = new Stack<int>();
        var order = 0;
        foreach (var (level, href, text) in entries)
        {
            while (depth.Count > 0 && depth.Peek() >= level) { depth.Pop(); sb.Append("</navPoint>\n"); }
            order++;
            sb.Append("<navPoint id=\"np").Append(order).Append("\" playOrder=\"").Append(order).Append("\"><navLabel><text>")
              .Append(EpubV2Xml.Text(text)).Append("</text></navLabel><content src=\"").Append(EpubV2Xml.Attr(href)).Append("\"/>\n");
            depth.Push(level);
        }
        while (depth.Count > 0) { depth.Pop(); sb.Append("</navPoint>\n"); }
        sb.Append("</navMap>\n</ncx>\n");
        WriteEntry(zip, "EPUB/toc.ncx", sb.ToString());
        st.Manifest.Add(new EpubV2ManifestItem("ncx", "toc.ncx", "application/x-dtbncx+xml", null));
    }

    /// <summary>A stable identifier per document (a name-based UUID of its id), so a re-export updates the same book.</summary>
    public static string Identifier(Guid documentId, string? edition = null)
    {
        var ns = Guid.Parse("6f1c0f5e-3b8e-4c1a-9a51-6c1ea1e0b001").ToByteArray(bigEndian: true);
        var name = Encoding.UTF8.GetBytes(documentId.ToString("D") + (edition is null ? "" : "/" + edition));
        var hash = SHA1.HashData(ns.Concat(name).ToArray());
        hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
        hash[8] = (byte)((hash[8] & 0x3F) | 0x80);
        return "urn:uuid:" + new Guid(hash.AsSpan(0, 16), bigEndian: true).ToString("D");
    }

    private static void WritePackage(ZipArchive zip, EpubV2WriteState st)
    {
        var t = st.Target;
        var doc = st.Doc;
        var meta = new StringBuilder();
        // Each rule's construct, written when the target has it, from the source the rule names.
        foreach (var rule in t.MetadataRules())
        {
            var c = t.Catalog.Construct(rule.ConstructId);
            if (c is null || !t.Supports(c)) continue;
            var values = Source(rule.Source, st);
            if (values.Count == 0) continue;
            t.Written.Add((c.Kind, c.Name));
            switch (c.Name)
            {
                case "dc:identifier":
                    meta.Append("<dc:identifier id=\"pub-id\">").Append(EpubV2Xml.Text(values[0])).Append("</dc:identifier>\n");
                    break;
                case "dc:creator":
                    for (var i = 0; i < values.Count; i++)
                    {
                        meta.Append("<dc:creator id=\"creator-").Append(i + 1).Append("\">").Append(EpubV2Xml.Text(values[i])).Append("</dc:creator>\n");
                        if (t.Use("package-metadata", "refines") && t.Use("package-metadata", "role"))
                            meta.Append("<meta refines=\"#creator-").Append(i + 1).Append("\" property=\"role\" scheme=\"marc:relators\">aut</meta>\n");
                    }
                    break;
                case var name when name.StartsWith("dc:", StringComparison.Ordinal):
                    foreach (var v in values) meta.Append('<').Append(name).Append('>').Append(EpubV2Xml.Text(v)).Append("</").Append(name).Append(">\n");
                    break;
                default:
                    t.Use("package-metadata", "meta-property");
                    foreach (var v in values)
                        meta.Append("<meta property=\"").Append(c.Name).Append("\">").Append(EpubV2Xml.Text(v)).Append("</meta>\n");
                    break;
            }
        }
        if (st.HasPageList)
        {
            // Where the page numbers come from (Ace's epub-pagesource): the PDF edition, named by its own identifier.
            // EPUB 3.4 says it with pageBreakSource; 3.3 with dc:source refined by source-of; each as the catalog has it.
            var pdf = Identifier(doc.Id, "pdf");
            if (t.Use("package-metadata", "pageBreakSource"))
                meta.Append("<meta property=\"pageBreakSource\">").Append(pdf).Append("</meta>\n");
            if (t.Use("package-metadata", "dc:source"))
            {
                meta.Append("<dc:source id=\"pdf-source\">").Append(pdf).Append("</dc:source>\n");
                if (!t.Supports("package-metadata", "pageBreakSource") && t.Use("package-metadata", "source-of") && t.Use("package-metadata", "refines"))
                    meta.Append("<meta refines=\"#pdf-source\" property=\"source-of\">pagination</meta>\n");
            }
        }

        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<package xmlns=\"http://www.idpf.org/2007/opf\" version=\"")
            .Append(t.Spec.PackageVersion).Append("\" unique-identifier=\"pub-id\" xml:lang=\"").Append(st.Language.Code).Append('"');
        if (st.Language.Rtl) sb.Append(" dir=\"rtl\"");
        sb.Append(">\n<metadata xmlns:dc=\"http://purl.org/dc/elements/1.1/\">\n").Append(meta).Append("</metadata>\n<manifest>\n");
        foreach (var item in st.Manifest)
        {
            sb.Append("<item id=\"").Append(item.Id).Append("\" href=\"").Append(EpubV2Xml.Attr(item.Href)).Append("\" media-type=\"").Append(item.MediaType).Append('"');
            if (item.Properties is not null) sb.Append(" properties=\"").Append(item.Properties).Append('"');
            sb.Append("/>\n");
        }
        sb.Append("</manifest>\n<spine");
        if (st.Manifest.Any(m => m.Id == "ncx") && t.Use("spine-property", "toc")) sb.Append(" toc=\"ncx\"");
        if (st.Language.Rtl && t.Use("spine-property", "page-progression-direction")) sb.Append(" page-progression-direction=\"rtl\"");
        sb.Append(">\n");
        var spine = st.Spine.ToList();
        if (st.Outline.NavBeforeFile is { } at) spine.Insert(Math.Clamp(at, 0, spine.Count), "nav");
        foreach (var id in spine) sb.Append("<itemref idref=\"").Append(id).Append("\"/>\n");
        sb.Append("</spine>\n</package>\n");
        WriteEntry(zip, "EPUB/package.opf", sb.ToString());
    }

    /// <summary>The values a metadata rule's <c>source</c> names. A source with no value writes nothing.</summary>
    private static List<string> Source(string source, EpubV2WriteState st)
    {
        var o = st.Outline;
        var doc = st.Doc;
        var features = new List<string> { "structuralNavigation", "tableOfContents", "readingOrder", "displayTransformability" };
        if (st.Images > 0 && st.ImagesWithoutAlt == 0) features.Add("alternativeText");
        if (st.HasMath) features.Add("MathML");
        if (st.HasPageList) features.Add("pageNavigation");
        return source switch
        {
            "document.epub_identifier" => new() { Identifier(doc.Id) },
            "document.title" => new() { string.IsNullOrWhiteSpace(o.TitleText) ? doc.Title : o.TitleText! },
            "document.language" => new() { st.Language.Code },
            "computed:export_time" => new() { DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") },
            "document.authors" => string.IsNullOrWhiteSpace(o.AuthorText) ? new() :
                System.Text.RegularExpressions.Regex.Split(o.AuthorText!, @"\s*\\and\b\s*|\s*;\s*")
                    .Select(a => EpubV2InlineParser.Plain(new EpubV2InlineParser(st.Target.Catalog).Parse(a))).Where(a => a.Length > 0).ToList(),
            "document.published_on" => DateTime.TryParse(o.DateText, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AssumeUniversal, out var date) ? new() { date.ToString("yyyy-MM-dd") } : new(),
            "document.abstract" => string.IsNullOrWhiteSpace(o.AbstractText) ? new() { } : new() { o.AbstractText!.Length > 1000 ? o.AbstractText[..997] + "..." : o.AbstractText },
            "computed:access_modes" => st.Images > 0 ? new() { "textual", "visual" } : new() { "textual" },
            "computed:access_mode_sufficient" => st.Images == 0 ? new() { "textual" }
                : st.ImagesWithoutAlt == 0 ? new() { "textual", "textual,visual" } : new() { "textual,visual" },
            "computed:features" => features,
            "constant:none" => new() { "none" },
            "computed:summary" => new() { Summary(st) },
            // Never claimed by default: only after an accessibility check passes (piece 2: Ace as a gate).
            "computed:conformance" => new(),
            _ => new(),
        };
    }

    private static string Summary(EpubV2WriteState st)
    {
        var parts = new List<string> { "This publication has a navigable table of contents and headings in reading order." };
        if (st.Images > 0)
            parts.Add(st.ImagesWithoutAlt == 0 ? "Every image has a text alternative." : $"{st.ImagesWithoutAlt} of {st.Images} images have no text alternative.");
        if (st.HasMath) parts.Add("Mathematics is written as MathML, with its LaTeX source as alternative text.");
        if (st.HasPageList) parts.Add("A page list follows the page numbers of the PDF edition.");
        return string.Join(" ", parts);
    }

    private const string Css = """
        body { font-family: serif; line-height: 1.5; margin: 0 1em; }
        h1, h2, h3, h4, h5, h6 { font-family: sans-serif; line-height: 1.25; }
        .secno { margin-right: 0.4em; }
        .titlepage { text-align: center; margin-top: 3em; }
        .titlepage .author, .titlepage .date, .titlepage .affiliation { font-style: italic; }
        .abstract { margin: 1.5em 2em; font-size: 0.95em; }
        figure { margin: 1.2em 0; text-align: center; }
        figure img { max-width: 100%; height: auto; }
        figcaption, caption, .caption { font-size: 0.9em; margin-top: 0.4em; }
        .caption-label { font-weight: bold; }
        table { border-collapse: collapse; margin: 1em auto; }
        th, td { border: 1px solid #888; padding: 0.25em 0.5em; vertical-align: top; }
        th { background: #eee; }
        pre { white-space: pre-wrap; font-size: 0.85em; background: #f4f4f4; padding: 0.6em; }
        .equation { margin: 1em 0; text-align: center; }
        .eq-number { float: right; }
        .theorem, .proof { margin: 1em 0; }
        .theorem-head { margin-bottom: 0.2em; }
        .qed { text-align: right; margin-top: 0; }
        .verse, .verse-lines { white-space: pre-line; margin-left: 2em; }
        blockquote { margin: 1em 2em; }
        .attribution { text-align: right; font-style: italic; }
        .callout { border-left: 4px solid #888; padding: 0.4em 0.8em; margin: 1em 0; }
        .callout-title { font-weight: bold; margin-top: 0; }
        .noteref { vertical-align: super; font-size: 0.75em; }
        .footnote { font-size: 0.9em; }
        .references li { margin-bottom: 0.4em; }
        .lilia-unsupported, .lilia-missing-image { color: #a33; font-style: italic; }
        """;
}
