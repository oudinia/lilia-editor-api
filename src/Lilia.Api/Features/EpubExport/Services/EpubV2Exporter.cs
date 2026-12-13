using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Engines;
using SkiaSharp;

namespace Lilia.Api.Features.EpubExport.Services;

public sealed record EpubV2ExportResult(
    string Target, int Blocks, int Files, int FragmentsFromCache, int FragmentsWritten, IReadOnlyList<string> Warnings,
    IReadOnlyCollection<(string Kind, string Name)> Constructs)
{
    /// <summary>Where each block landed in the book (file and lines), for the checkers' findings (piece 2).</summary>
    public IReadOnlyList<EpubV2BlockSpan> Spans { get; init; } = Array.Empty<EpubV2BlockSpan>();

    /// <summary>Pictures drawn by Lilia's LaTeX for this export (maths fallback, TikZ, raw LaTeX).</summary>
    public int Pictures { get; init; }

    /// <summary>
    /// Where the time went, in milliseconds (3 Dec 2026, the big-book timeout): the passes by wall clock
    /// (<c>outline</c>, <c>write</c>, <c>package</c>), and inside them the summed time of the maths conversions
    /// (<c>maths</c>, with <c>formulas</c> their count) and the pictures' compiles (<c>pictures</c>).
    /// </summary>
    public IReadOnlyDictionary<string, long> Timings { get; init; } = new Dictionary<string, long>();
}

/// <summary>One block's place in the book: its file, its first and last line there (1-based), its row and what it wrote.</summary>
public sealed record EpubV2BlockSpan(string File, int FirstLine, int LastLine, int Block, Guid BlockId, string BlockType, string Variant,
    IReadOnlyList<(string Kind, string Name)> Constructs, IReadOnlyList<string> Ids);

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
    private readonly IEpubV2PictureRenderer? _pictures;
    private readonly int _maxPictures;
    private readonly TimeSpan _pictureTime;
    private readonly int _prepassWorkers;
    private readonly bool _prepassConfigured;
    private readonly int _tocDepth;
    private readonly IMathSpeech? _speech;

    public EpubV2Exporter(EpubV2CatalogProvider catalogs, IEpubV2MathConverter math, IEpubV2FragmentCache cache, ILogger<EpubV2Exporter> logger,
        IEpubV2PictureRenderer? pictures = null, IConfiguration? configuration = null, IMathSpeech? speech = null)
    {
        // 13 Dec 2026: formulas' alttext in words (EpubV2SpokenMath); null or not installed: the LaTeX, as before.
        _speech = speech;
        _catalogs = catalogs;
        _math = math;
        _cache = cache;
        _logger = logger;
        _pictures = pictures;
        // 2,000 since 4 Dec 2026 (was 300): pictures are drawn 50 to 60 a compile now, and the time for pictures
        // (EpubExport:PictureSeconds) bounds what they cost; at 300 the tester's book in EPUB 2 left 690 formulas as LaTeX.
        _maxPictures = Math.Max(0, configuration?.GetValue<int?>("EpubExport:MaxPictures") ?? 2000);
        // 4 Dec 2026: the time an export may spend drawing pictures, from its start (EpubV2PictureBudget).
        _pictureTime = TimeSpan.FromSeconds(Math.Clamp(configuration?.GetValue<double?>("EpubExport:PictureSeconds") ?? 60, 1, 600));
        // As many as the maths converter can serve at once (its pool), at least one.
        _prepassWorkers = Math.Clamp(configuration?.GetValue<int?>("EpubExport:PrepassWorkers") ?? (math as EpubV2KatexMath)?.Workers ?? 2, 1, 8);
        _prepassConfigured = configuration?.GetValue<int?>("EpubExport:PrepassWorkers") is not null;
        // 4 Dec 2026, the reader check: how many heading levels the contents list (EPUB 3 nav, EPUB 2 NCX), counted from the
        // book's top level; 3 by default (chapters, sections, subsections).
        _tocDepth = Math.Clamp(configuration?.GetValue<int?>("EpubExport:TocDepth") ?? 3, 1, 6);
    }

    /// <summary>
    /// siunitx's degrees in a formula as the degree sign (12 Dec 2026, the tester's French EPUB): the editor's stand-in
    /// for <c>\celsius</c> is <c>{}^\circ\mathrm{C}</c>, which KaTeX writes as a raised ring operator (∘, read aloud
    /// "ring operator") before the C. In the book it is the text "°C", as in the prose. A document's own definition of
    /// these macros (its preamble) is kept.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> WithDegreeSigns(IReadOnlyDictionary<string, string> macros)
    {
        var all = new Dictionary<string, string>(macros, StringComparer.Ordinal);
        foreach (var (name, sign) in new[] { (@"\celsius", "°C"), (@"\degreeCelsius", "°C"), (@"\degree", "°") })
            if (all.TryGetValue(name, out var body) && MathMacros.EditorStandIns.TryGetValue(name, out var standIn) && body == standIn)
                all[name] = $@"\text{{{sign}}}";
        return all;
    }

    /// <summary>
    /// The maths macros with the preamble's pick macros added (<c>\DPchg{as printed}{corrected}</c> is <c>#2</c>, 4 Dec 2026:
    /// KaTeX refused the formulas holding one), when the editor's list doesn't have them already.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> WithPicks(IReadOnlyDictionary<string, string> macros, string? preamble)
    {
        var picks = EpubV2PreambleMacros.Read(preamble).Picks;
        if (picks.Count == 0) return macros;
        var all = macros.ToDictionary(m => m.Key, m => m.Value, StringComparer.Ordinal);
        // KaTeX counts a string macro's arguments from #1 up, so each argument before the kept one is named and dropped.
        static string Keep(int j, int k) => j == k ? "#" + k : $@"\@secondoftwo{{#{j}}}{{{Keep(j + 1, k)}}}";
        foreach (var (name, k) in picks) all.TryAdd("\\" + name, Keep(1, k));
        return all;
    }

    /// <summary>One line for every reference to a label this document doesn't hold (a part of a book imported on its own
    /// refers to the other parts): they read as plain text (4 Dec 2026, the third reader pass: one "unknown label" warning
    /// each, as if the document were wrong).</summary>
    internal static string LabelsElsewhereNote(IReadOnlyCollection<string> keys) =>
        $"references to labels not in this document, written as plain text ({keys.Count}): {string.Join(", ", keys.Take(12))}{(keys.Count > 12 ? ", …" : "")}";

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

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var timings = new Dictionary<string, long>(StringComparer.Ordinal);
        var math = new EpubV2TimedMath(_math);
        var macros = new EpubV2MathMacros(WithDegreeSigns(WithPicks(MathMacros.ForEditor(doc.CustomPreamble), doc.CustomPreamble)), EpubV2UserMacros.Read(doc.CustomPreamble));
        var parser = new EpubV2InlineParser(catalog, doc.CustomPreamble);
        // A first renderer only routes blocks to rows for the outline (no fragment is written by it).
        var router = new EpubV2BlockRenderer(catalog, target, math, _cache, macros, LanguageNames.English, null);
        var outline = await EpubV2Outline.BuildAsync(source, router, parser, ct);
        timings["outline"] = clock.ElapsedMilliseconds;

        var language = DocumentLanguage.For(new Document
        {
            Title = doc.Title, Language = doc.Language,
            Blocks = new List<Block> { new() { Type = BlockTypes.Paragraph, Content = JsonDocument.Parse(JsonSerializer.Serialize(new { text = outline.ProseSample })) } },
        });
        var names = DocumentLanguage.Names(language);
        var pictures = _pictures is null ? null : new EpubV2PictureBudget(_pictures, _maxPictures, _pictureTime);
        var theoremNames = DocumentLanguage.TheoremNames(language);
        // Spoken alttext in the book's language (13 Dec 2026), when the engine is here: its locale is in the fragments' key.
        var spoken = _speech is { Available: true } speech ? new EpubV2SpokenMath(math, speech, speech.LocaleFor(language.Code)) : null;
        IEpubV2MathConverter bookMath = spoken is null ? math : spoken;
        var renderer = new EpubV2BlockRenderer(catalog, target, bookMath, _cache, macros, names, theoremNames, pictures, doc, language.Rtl, spoken?.Locale);
        // The pre-pass (3 Dec 2026): every block written in parallel into the fragment cache, the formulas KaTeX refuses
        // gathered and drawn together; the writing pass below then reads fragments and answers it already has.
        var mark = clock.ElapsedMilliseconds;
        // With speech, a formula waits for KaTeX then the speech engine: more blocks at once keep both pools busy.
        var prepassWorkers = spoken is null || _prepassConfigured ? _prepassWorkers
            : Math.Clamp(_prepassWorkers + ((_speech as SreMathSpeech)?.Workers ?? 0), 1, 8);
        var (prepassHits, prepassMisses) = await PrepassAsync(source, catalog, target, bookMath, macros, names, theoremNames, pictures, doc, language.Rtl, spoken?.Locale, prepassWorkers, ct);
        timings["prepass"] = clock.ElapsedMilliseconds - mark;

        var bibliography = await BibliographyAsync(source, outline, renderer, ct);
        var state = new EpubV2WriteState(target, outline, doc, names, language, bibliography, source) { TocDepth = _tocDepth, SpokenMath = spoken is not null };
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
            var row = renderer.RowFor(block.Type, block.Content.RootElement);
            await state.WriteBlockAsync(index, fragment, ct, block.Id, block.Type, row?.Variant ?? "");
        }
        await state.CloseFileAsync(zip, ct);
        if (state.Spine.Count == 0)
        {
            // A document with nothing to show is still a valid book: one page with its title.
            state.OpenFile(zip, 0);
            await state.EmitAsync($"<h1>{EpubV2Xml.Text(doc.Title)}</h1>\n");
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
            s.Append(await state.BibliographyListAsync(ct));
            if (tag is not null) s.Append(tag.Value.Close);
            await state.EmitAsync(s.ToString());
            await state.CloseFileAsync(zip, ct);
        }

        timings["write"] = clock.ElapsedMilliseconds - timings["outline"] - timings["prepass"];
        if (state.LabelsElsewhere.Count > 0) state.Warnings.Add(LabelsElsewhereNote(state.LabelsElsewhere));
        if (pictures is { Late: > 0 } late)
            state.Warnings.Add($"pictures: the export's {late.Time.TotalSeconds:0} s for pictures ran out; {late.Late} were left as text or placeholders (export again: the pictures drawn so far are kept)");
        // EPUB 2 has no navigation document: its NCX (and guide) do that job.
        if (!target.IsEpub2) WriteNav(zip, state);
        if (target.Supports("nav-type", "ncx")) WriteNcx(zip, state);
        if (target.IsEpub2) WritePackage2(zip, state);
        else WritePackage(zip, state);

        timings["package"] = clock.ElapsedMilliseconds - timings["outline"] - timings["prepass"] - timings["write"];
        timings["maths"] = math.Milliseconds;
        timings["formulas"] = math.Count;
        if (spoken is not null)
        {
            timings["speech"] = spoken.Milliseconds;
            timings["spoken"] = spoken.Spoken;
            timings["unspoken"] = spoken.Unspoken;
        }
        timings["pictures"] = pictures?.Milliseconds ?? 0;
        // Counted in the pre-pass, which met every block first: from the cache, or written (and cached) there.
        _logger.LogInformation("[EpubV2] {Doc}: {Blocks} blocks, {Files} files, {Hits} fragments from cache, {Misses} written, {Warnings} warnings ({Target}) in {Ms} ms ({Timings})",
            doc.Id, index + 1, outline.Files.Count, prepassHits, prepassMisses, state.Warnings.Count, target.Slug, clock.ElapsedMilliseconds,
            string.Join(", ", timings.Select(t => $"{t.Key} {t.Value}")));
        return new EpubV2ExportResult(target.Slug, index + 1, outline.Files.Count, prepassHits, prepassMisses,
            state.Warnings.Distinct().ToList(), target.Written.ToList())
        {
            Spans = state.Spans, Pictures = pictures?.Made ?? 0, Timings = timings,
        };
    }

    /// <summary>
    /// The pre-pass (3 Dec 2026, the big-book timeout): the blocks go to <see cref="_prepassWorkers"/> renderers side by
    /// side (one each, with its own target: a renderer isn't shared between threads), which put every fragment in the
    /// cache and every formula's MathML in the export's memo (<see cref="EpubV2TimedMath"/>). Meanwhile the pictures
    /// are only gathered (<see cref="EpubV2PictureBudget.Gathering"/>); a fragment waiting for one isn't cached, and is
    /// written again by the writing pass once the pictures are drawn, together, at the end of this pass.
    /// Returns how many blocks came from the cache and how many were written.
    /// </summary>
    private async Task<(int Hits, int Misses)> PrepassAsync(IEpubV2DocumentSource source, EpubV2Catalog catalog, EpubV2Target target,
        IEpubV2MathConverter math, IReadOnlyDictionary<string, string> macros, LanguageNames names, IReadOnlyDictionary<string, string>? theoremNames,
        EpubV2PictureBudget? pictures, EpubV2SourceDocument doc, bool bookRtl, string? speechLocale, int prepassWorkers, CancellationToken ct)
    {
        if (pictures is not null) pictures.Gathering = true;
        var hits = 0;
        var misses = 0;
        var channel = System.Threading.Channels.Channel.CreateBounded<EpubV2SourceBlock>(
            new System.Threading.Channels.BoundedChannelOptions(prepassWorkers * 8) { SingleWriter = true });
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var workers = Enumerable.Range(0, prepassWorkers).Select(n => Task.Run(async () =>
        {
            var own = EpubV2Target.Resolve(catalog, target.Slug, out _)!;
            var r = new EpubV2BlockRenderer(catalog, own, math, _cache, macros, names, theoremNames, pictures, doc, bookRtl, speechLocale);
            try
            {
                await foreach (var block in channel.Reader.ReadAllAsync(stop.Token))
                    using (block.Content) await r.RenderAsync(block.Type, block.Content.RootElement, block.ContentHash);
            }
            catch
            {
                stop.Cancel();
                throw;
            }
            finally
            {
                Interlocked.Add(ref hits, r.Hits);
                Interlocked.Add(ref misses, r.Misses);
            }
        }, stop.Token)).ToList();
        try
        {
            await foreach (var block in source.BlocksAsync(stop.Token))
                await channel.Writer.WriteAsync(block, stop.Token);
        }
        finally
        {
            channel.Writer.TryComplete();
            // Blocks left in the channel by a stopped pass are disposed here.
            await Task.WhenAll(workers.Select(w => w.ContinueWith(_ => { }, TaskScheduler.Default)));
            while (channel.Reader.TryRead(out var left)) left.Content.Dispose();
        }
        await Task.WhenAll(workers);
        if (pictures is not null) await pictures.DrawGatheredAsync(macros, ct);
        return (hits, misses);
    }

    private static (string Open, string Close)? OpenTagFor(EpubV2Target target, Core.Entities.Epub.EpubBlockMapping row, string id)
    {
        var name = target.Element(target.RowElementId(row));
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

    /// <summary>One reference: its anchor and number, its text as XHTML (which may hold tokens: a citation, a link), and
    /// what writing it needs (manifest properties such as mathml) or said (warnings).</summary>
    public sealed record EpubV2BibItem(string Key, string Anchor, int Number, string Html)
    {
        public IReadOnlyList<string> Properties { get; init; } = [];
        public IReadOnlyList<string> Warnings { get; init; } = [];
        public bool HasMath { get; init; }
    }

    /// <summary>
    /// The references, as the PDF lists them (MCP-98, then 12 Dec 2026): the document's entries and the bibliography
    /// block's own lines, the cited ones, numbered in the order the PDF's BibTeX style prints them. The PDF writes them to
    /// references.bib with the publisher's style or <c>plain</c> (<see cref="BibliographyStyle"/>): a style that keeps
    /// citation order (unsrt, IEEEtran: <see cref="BibliographyOrder.KeepsCitationOrder"/>) lists them as first cited;
    /// the others sort by author, year and title, and entries with none of those (a <c>thebibliography</c>'s
    /// <c>\bibitem</c> lines, imported as text) tie and keep the order they are first cited in, as BibTeX leaves them.
    /// Each entry's text is LaTeX, written by the reader the body's paragraphs go through (<see cref="EpubV2BlockRenderer.InlineAsync"/>):
    /// <c>\newblock</c>, <c>\emph</c>, <c>{\TeX}</c> and accents read as the PDF prints them.
    /// </summary>
    private static async Task<List<EpubV2BibItem>> BibliographyAsync(IEpubV2DocumentSource source, EpubV2Outline outline, EpubV2BlockRenderer renderer,
        CancellationToken ct)
    {
        var stored = (await source.BibliographyAsync(ct)).ToList();
        var all = Lilia.Api.Services.LaTeXExportService.WithTextEntries(outline.BibliographyBlocks, stored);
        var cited = outline.CitedKeys;
        var firstCited = cited.Select((k, i) => (k, i)).GroupBy(x => x.k).ToDictionary(g => g.Key, g => g.First().i, StringComparer.Ordinal);
        if (outline.BibliographyBlock is null && cited.Count == 0)
        {
            foreach (var b in outline.BibliographyBlocks) b.Content.Dispose();
            return new List<EpubV2BibItem>();
        }
        var candidates = all
            .Where(e => cited.Count == 0 || cited.Contains("*") || firstCited.ContainsKey(e.CiteKey))
            .Select(e => (Entry: e, Raw: RawFields(e), Fields: Fields(e)))
            .ToList();
        foreach (var b in outline.BibliographyBlocks) b.Content.Dispose();
        // LINQ's OrderBy is stable: entries never cited (\nocite{*}) keep their order after the cited ones.
        var listed = BibliographyOrder.KeepsCitationOrder(BibliographyStyle(source.Document))
            ? candidates.OrderBy(e => firstCited.GetValueOrDefault(e.Entry.CiteKey, int.MaxValue)).ToList()
            : candidates
                .OrderBy(e => BibTeXField.ShortAuthors(e.Fields.GetValueOrDefault("author")), StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => e.Fields.GetValueOrDefault("year") ?? "", StringComparer.Ordinal)
                .ThenBy(e => e.Fields.GetValueOrDefault("title") ?? "", StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(e => firstCited.GetValueOrDefault(e.Entry.CiteKey, int.MaxValue))
                .ToList();
        var used = new HashSet<string>(StringComparer.Ordinal);
        var items = new List<EpubV2BibItem>();
        foreach (var (entry, raw, fields) in listed)
        {
            ct.ThrowIfCancellationRequested();
            var anchor = EpubV2Xml.Id("bib-" + entry.CiteKey);
            for (var k = 2; !used.Add(anchor); k++) anchor = EpubV2Xml.Id($"bib-{entry.CiteKey}-{k}");
            var written = await FormatEntryAsync(raw, fields, renderer);
            items.Add(new EpubV2BibItem(entry.CiteKey, anchor, items.Count + 1, written.Html)
            {
                Properties = written.Properties, Warnings = written.Warnings, HasMath = written.HasMath,
            });
        }
        return items;
    }

    /// <summary>The BibTeX style the PDF export writes for this document: its publisher's (profile or class), else plain
    /// (LaTeXExportService: <c>PublisherProfiles.BibliographyStyleFor(…) ?? BibStyleName("plain")</c>; natbib's
    /// variants of plain and unsrt order the same way).</summary>
    internal static string BibliographyStyle(EpubV2SourceDocument doc) =>
        Lilia.Engines.Publishers.PublisherProfiles.BibliographyStyleFor(doc.PublisherProfile,
            LaTeXPreambleBuilder.ResolveClassName(new Document { LatexDocumentClass = doc.LatexDocumentClass })) ?? "plain";

    /// <summary>A field as stored (LaTeX), for the text; <see cref="Fields"/> is the plain reading, for sorting and links.</summary>
    private static Dictionary<string, string> RawFields(BibliographyEntry e)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (e.Data?.RootElement.ValueKind == JsonValueKind.Object)
            foreach (var p in e.Data.RootElement.EnumerateObject())
                fields[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() ?? "" : p.Value.ToString();
        return fields;
    }

    private static Dictionary<string, string> Fields(BibliographyEntry e)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (e.Data?.RootElement.ValueKind == JsonValueKind.Object)
            foreach (var p in e.Data.RootElement.EnumerateObject())
                fields[p.Name] = BibTeXField.ToPlain(p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString());
        return fields;
    }

    private sealed record EpubV2WrittenEntry(string Html, IReadOnlyList<string> Properties, IReadOnlyList<string> Warnings, bool HasMath);

    private static async Task<EpubV2WrittenEntry> FormatEntryAsync(Dictionary<string, string> raw, Dictionary<string, string> plain,
        EpubV2BlockRenderer renderer)
    {
        string? F(params string[] names) => names.Select(n => raw.GetValueOrDefault(n)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
        string? P(params string[] names) => names.Select(n => plain.GetValueOrDefault(n)).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
        var sb = new StringBuilder();
        var properties = new HashSet<string>(StringComparer.Ordinal);
        var warnings = new List<string>();
        var hasMath = false;
        async Task Part(string? latex, bool italic = false)
        {
            if (string.IsNullOrWhiteSpace(latex)) return;
            var f = await renderer.InlineAsync(latex);
            foreach (var p in f.Properties) properties.Add(p);
            warnings.AddRange(f.Warnings);
            hasMath |= f.HasMath;
            var html = f.Xhtml.Trim().TrimEnd('.');
            if (html.Length == 0) return;
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(italic ? $"<em>{html}</em>" : html).Append('.');
        }
        await Part(F("author", "authors", "editor")?.Replace(" and ", ", "));
        await Part(F("title"));
        await Part(F("journal", "booktitle", "journaltitle"), italic: true);
        var vol = F("volume");
        var num = F("number", "issue");
        var pages = F("pages");
        var details = string.Join(", ", new[] { vol is null ? null : num is null ? vol : $"{vol}({num})", pages is null ? null : $"pp.~{pages}" }.Where(x => x is not null));
        await Part(details);
        await Part(F("publisher", "institution", "school", "organization"));
        await Part(F("year", "date"));
        await Part(F("note", "howpublished"));
        var doi = P("doi");
        var url = doi is not null ? (doi.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? doi : "https://doi.org/" + doi) : P("url");
        if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
            sb.Append(' ').Append("<a href=\"").Append(EpubV2Xml.Attr(u.AbsoluteUri)).Append("\">").Append(EpubV2Xml.Text(doi is not null ? "doi:" + doi : url)).Append("</a>");
        return new EpubV2WrittenEntry(sb.ToString(), properties.ToList(), warnings, hasMath);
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
        /// <summary>The heading levels the contents list, from the book's top level.</summary>
        public int TocDepth { get; init; } = 3;
        /// <summary>Formulas' alttext is their spoken description (13 Dec 2026), for the accessibility summary.</summary>
        public bool SpokenMath { get; init; }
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
        private readonly HashSet<string> _anchors = new(StringComparer.Ordinal);
        private Stream? _entryStream;
        private int _line;
        private readonly List<(int Block, Guid Id, string Type, string Variant, IReadOnlyList<(string, string)> Constructs)> _noteOwners = new();
        public List<EpubV2BlockSpan> Spans { get; } = new();
        /// <summary>The cover picture's manifest id (EPUB 2's meta name="cover").</summary>
        public string? CoverImageId { get; private set; }

        /// <summary>Writes into the open chapter, counting lines (each block's lines are kept for the checkers' findings).</summary>
        public async Task EmitAsync(string text)
        {
            await Writer!.WriteAsync(text);
            foreach (var c in text) if (c == '\n') _line++;
        }

        private static readonly System.Text.RegularExpressions.Regex IdAttr = new(@"\sid=""([^""]+)""", System.Text.RegularExpressions.RegexOptions.Compiled);

        // A block's text ends with its newline, so _line is then the NEXT block's first line: the span ends on the line
        // before it. It ended on it, so a one-line block's line was in two spans and a finding there went to the block
        // above (3 Dec 2026, the EPUB check e2e: an empty link's finding was placed on the paragraph before it).
        private void Span(int first, int block, Guid id, string type, string variant, IReadOnlyList<(string, string)> constructs, string text) =>
            Spans.Add(new EpubV2BlockSpan(Outline.FileName(CurrentFile), first, Math.Max(first, _line - 1), block, id, type, variant, constructs,
                IdAttr.Matches(text).Select(m => m.Groups[1].Value).Take(50).ToList()));

        public EpubV2WriteState(EpubV2Target target, EpubV2Outline outline, EpubV2SourceDocument doc, LanguageNames names, LanguageSpec language,
            List<EpubV2BibItem> bibliography, IEpubV2DocumentSource source)
        {
            Target = target; Outline = outline; Doc = doc; Names = names; Language = language; Bibliography = bibliography; Source = source;
            _bibByKey = bibliography.GroupBy(b => b.Key).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            _bibAnchors = _bibByKey.ToDictionary(b => b.Key, b => b.Value.Anchor, StringComparer.Ordinal);
            // The references' own warnings and maths (written by the inline reader before the book), counted once.
            foreach (var item in bibliography)
            {
                Warnings.AddRange(item.Warnings);
                HasMath |= item.HasMath;
            }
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
            var head = XhtmlHead(Title(file), "lilia.css") + "<body>\n";
            Writer.Write(head);
            _line = 1 + head.Count(c => c == '\n');
        }

        public string XhtmlHead(string title, string? css)
        {
            // EPUB 2.0.1 pages are XHTML 1.1 (its DOCTYPE, the http-equiv charset); EPUB 3 pages are HTML in XHTML syntax.
            var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n")
                .Append(Target.IsEpub2 ? "<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.1//EN\" \"http://www.w3.org/TR/xhtml11/DTD/xhtml11.dtd\">\n" : "<!DOCTYPE html>\n")
                .Append("<html xmlns=\"http://www.w3.org/1999/xhtml\"");
            if (Target.Attribute("epub:type")) sb.Append(" xmlns:epub=\"http://www.idpf.org/2007/ops\"");
            if (Target.Attribute("lang")) sb.Append(" lang=\"").Append(Language.Code).Append('"');
            if (Target.Attribute("xml:lang")) sb.Append(" xml:lang=\"").Append(Language.Code).Append('"');
            if (Language.Rtl && Target.Attribute("dir")) sb.Append(" dir=\"rtl\"");
            sb.Append(">\n<head>\n")
              .Append(Target.IsEpub2 ? "<meta http-equiv=\"Content-Type\" content=\"application/xhtml+xml; charset=utf-8\"/>\n" : "<meta charset=\"utf-8\"/>\n")
              .Append("<title>").Append(EpubV2Xml.Text(title)).Append("</title>\n");
            if (css is not null) sb.Append("<link rel=\"stylesheet\" type=\"text/css\" href=\"").Append(css).Append("\"/>\n");
            return sb.Append("</head>\n").ToString();
        }

        public async Task WriteBlockAsync(int block, EpubV2Fragment f, CancellationToken ct, Guid blockId = default, string type = "", string variant = "")
        {
            Absorb(f, writeWarnings: true);
            foreach (var p in f.Properties) _fileProperties.Add(p);
            var first = _line;
            if (Outline.PageBefore.TryGetValue(block, out var page)) await EmitAsync(PageMarker(page));
            if (f.SectionLevel is { } level && f.SectionOpen is not null && f.SectionClose is not null)
            {
                while (_sections.Count > 0 && _sections.Peek().Level >= level) await EmitAsync(_sections.Pop().Close);
                await EmitAsync(f.SectionOpen);
                _sections.Push((level, f.SectionClose));
            }
            var text = "";
            if (f.Xhtml.Length > 0)
            {
                text = await ResolveAsync(f.Xhtml, block, ct);
                await EmitAsync(text + "\n");
            }
            Span(first, block, blockId, type, variant, f.Constructs, (f.SectionOpen ?? "") + text);
            if (f.Notes.Length > 0)
            {
                _notes.Add((block, f.Notes));
                _noteOwners.Add((block, blockId, type, variant, f.Constructs));
            }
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
            while (_sections.Count > 0) await EmitAsync(_sections.Pop().Close);
            for (var i = 0; i < _notes.Count; i++)
            {
                var (block, notes) = _notes[i];
                var first = _line;
                var text = await ResolveAsync(notes, block, ct);
                await EmitAsync(text + "\n");
                var owner = _noteOwners[i];
                Span(first, owner.Block, owner.Id, owner.Type, owner.Variant, owner.Constructs, text);
            }
            _noteOwners.Clear();
            await EmitAsync("</body>\n</html>\n");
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
                // A drawn picture's SVG without its six-decimal coordinates and repeated colours (4 Dec 2026: 8.6 MB of SVG
                // in the tester's book), drawn the same (EpubV2SvgMinify).
                await s.WriteAsync(mime == "image/svg+xml" ? EpubV2SvgMinify.Minify(data) : data, ct);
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
                case "eqno": return NumberOf(block) is { } e ? $"<span class=\"eq-number\">{EpubV2Xml.Text(Outline.BareNumbers.Contains(block) ? e : $"({e})")}</span>" : "";
                // A display line's number (4 Dec 2026): its text alone, written inside MathML or a span by the writer.
                case "eqrow": return int.TryParse(arg, out var k) && Outline.RowNumbers.TryGetValue((block, k), out var r)
                    ? EpubV2Xml.Text(Outline.BareRows.Contains((block, k)) ? r : $"({r})") : "";
                case "num": return NumberOf(block) is { } n ? EpubV2Xml.Text(arg + n) : "";
                case "doctitle": return EpubV2Xml.Text(Doc.Title);
                case "fn":
                    if (!_noteNumbers.TryGetValue((block, arg), out var fn)) _noteNumbers[(block, arg)] = fn = _noteNumbers.Count + 1;
                    return fn.ToString();
                case "xref": return Xref(arg);
                case "cite": return Cite(arg);
                // The references' text may hold tokens of its own (a citation, a picture): resolved here, in this file.
                case "bib": return await ResolveAsync(BibliographyList(), block, ct);
                case "img": return await ImageAsync(arg, ct);
                // A label in text: its target, once, in the block the outline placed it in.
                case "anchor":
                    return Outline.Labels.TryGetValue(arg, out var at) && at.Kind == "page" && at.Block == block && at.Anchor is { } aid && _anchors.Add(aid)
                        ? $"<span id=\"{aid}\"></span>" : "";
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
            // Inside a link's text (4 Dec 2026): the number alone, no link inside the link.
            var plain = parts.Length > 3 && parts[3] == "plain";
            if (form == "range")
            {
                // A page range: each end as a reference, once when both name the same section (4 Dec 2026, the third pass:
                // "Table of Standard Forms–Table of Standard Forms").
                var ends = key.Split(EpubV2InlineParser.RangeSeparator)
                    .Select(k => (Key: k, Target: TargetOf(k)))
                    .DistinctBy(e => e.Target is { } t ? t.Number ?? t.Text ?? e.Key : e.Key).ToList();
                return string.Join("–", ends.Select(e => XrefText(e.Key, e.Target, "ref", null, plain)));
            }
            return XrefText(key, TargetOf(key), form, kind, plain);
        }

        private EpubV2OutlineTarget? TargetOf(string key)
        {
            if (Outline.Labels.TryGetValue(key, out var target)) return target;
            foreach (var p in BarePrefixes)
                if (Outline.Labels.TryGetValue(p + key, out target)) return target;
            return null;
        }

        /// <summary>The labels referred to that the document doesn't hold (a chapter imported on its own refers to the
        /// others): each written as plain text, all named in one line of the warnings (4 Dec 2026, the third reader pass).</summary>
        public SortedSet<string> LabelsElsewhere { get; } = new(StringComparer.Ordinal);

        private string XrefText(string key, EpubV2OutlineTarget? target, string form, string? kind, bool plain)
        {
            if (target is null)
            {
                LabelsElsewhere.Add(key);
                return EpubV2Xml.Text(kind is null ? key : $"{kind} {key}");
            }
            var number = target.Number ?? target.Text ?? key;
            var text = form == "eqref" ? $"({number})" : number;
            if (kind is not null) text = $"{kind} {text}";
            var href = $"{Outline.FileName(Outline.FileOf[target.Block])}#{target.Anchor ?? Outline.AnchorOf(target.Block)}";
            var link = plain ? null : LinkElement("xref");
            return link is { } l
                ? $"<{l.Element} href=\"{EpubV2Xml.Attr(href)}\"{l.Attrs}>{EpubV2Xml.Text(text)}</{l.Element}>"
                : EpubV2Xml.Text(text);
        }

        private string Cite(string arg)
        {
            var plain = arg.EndsWith("\u001Fplain", StringComparison.Ordinal);
            if (plain) arg = arg[..^"\u001Fplain".Length];
            var keys = arg.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var link = plain ? null : LinkElement("cite");
            var parts = new List<string>();
            foreach (var key in keys)
            {
                if (_bibByKey.TryGetValue(key, out var item) && BibliographyFile is { } bf && link is { } l)
                    parts.Add($"<{l.Element} href=\"{EpubV2Xml.Attr(Outline.FileName(bf))}#{item.Anchor}\"{l.Attrs}>{item.Number}</{l.Element}>");
                else if (item is not null && plain) parts.Add(item.Number.ToString());
                else
                {
                    Warnings.Add($"a citation of a reference the document doesn't have: {key}");
                    parts.Add(EpubV2Xml.Text(key));
                }
            }
            return "[" + string.Join(", ", parts) + "]";
        }

        /// <summary>The references for the file they close (the references file at the end, without a bibliography block).</summary>
        public Task<string> BibliographyListAsync(CancellationToken ct) => ResolveAsync(BibliographyList(), Outline.FileOf.Count, ct);

        /// <summary>
        /// The references as a list (class <c>references</c>): each item starts with its label, "[1]", as the PDF prints
        /// it. The list's own numbers are hidden by the stylesheet (12 Dec 2026, the tester's science EPUB read
        /// "1. [1] …"); the list stays an ol, so a reader's count and the label agree.
        /// </summary>
        public string BibliographyList()
        {
            if (Bibliography.Count == 0) return "<p class=\"no-references\">—</p>";
            foreach (var p in Bibliography.SelectMany(b => b.Properties)) _fileProperties.Add(p);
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
            var cls = EpubV2Json.Str(root, "cls");
            var style = EpubV2Json.Str(root, "style");
            var cover = root.TryGetProperty("cover", out var cv) && cv.ValueKind == JsonValueKind.True;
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
                // A drawn picture on white paper inside its SVG too (12 Dec 2026): dark themes, readers without CSS backgrounds.
                if (image is { MediaType: "image/svg+xml" } && cls.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains("drawn"))
                    image = image with { Data = EpubV2SvgPaper.White(image.Data) };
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
            if (cover) CoverImageId ??= Path.GetFileNameWithoutExtension(href);
            var sb = new StringBuilder("<img src=\"").Append(href).Append("\" alt=\"").Append(EpubV2Xml.Attr(alt)).Append('"');
            if (role.Length > 0) sb.Append(" role=\"").Append(EpubV2Xml.Attr(role)).Append('"');
            if (cls.Length > 0) sb.Append(" class=\"").Append(EpubV2Xml.Attr(cls)).Append('"');
            if (style.Length > 0) sb.Append(" style=\"").Append(EpubV2Xml.Attr(style)).Append('"');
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

    /// <summary>
    /// The contents, the same for the EPUB 3 navigation document and the EPUB 2 NCX (4 Dec 2026, the reader check: the NCX
    /// left out the references the nav listed): the headings to <see cref="EpubV2WriteState.TocDepth"/> levels below the
    /// book's top one, the references where they are (the bibliography block, or the references file at the end), in
    /// reading order. A book without headings lists its files. Level is relative (1 the top).
    /// </summary>
    private static List<(int Level, string Href, string Text, int Block)> TocEntries(EpubV2WriteState st)
    {
        var o = st.Outline;
        var top = o.Headings.Count > 0 ? o.Headings.Min(h => h.Level) : 1;
        var entries = o.Headings.Where(h => h.Level - top < st.TocDepth)
            .Select(h => (Level: h.Level - top + 1, Href: $"{o.FileName(h.File)}#{o.AnchorOf(h.Block)}", Text: h.Number is null ? h.Text : $"{h.Number} {h.Text}", h.Block))
            .ToList();
        if (entries.Count == 0)
            entries = o.Files.Select((f, i) => (1, f.Name, st.Title(i), int.MaxValue - o.Files.Count + i)).ToList();
        if (st.BibliographyFile is { } bf)
        {
            var bb = o.BibliographyBlock;
            // A heading right before the bibliography already names it ("References" as a section): not listed twice.
            var named = bb is { } b && o.Headings.Any(h => h.Block == b - 1);
            if (!named)
                entries.Add((1, bb is { } at ? $"{o.FileName(bf)}#{o.AnchorOf(at)}" : o.FileName(bf), st.Names.References, bb ?? int.MaxValue));
        }
        return entries.OrderBy(e => e.Block).ToList();
    }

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
        sb.Append(NestedList(TocEntries(st).Select(e => (e.Level, e.Href, e.Text)).ToList()));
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
        var entries = TocEntries(st);
        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<ncx xmlns=\"http://www.daisy.org/z3986/2005/ncx/\" version=\"2005-1\">\n<head>\n")
            .Append("<meta name=\"dtb:uid\" content=\"").Append(Identifier(st.Doc.Id)).Append("\"/>\n")
            .Append("<meta name=\"dtb:depth\" content=\"").Append(Math.Max(1, entries.Select(e => e.Level).DefaultIfEmpty(1).Max())).Append("\"/>\n")
            .Append("<meta name=\"dtb:totalPageCount\" content=\"0\"/>\n<meta name=\"dtb:maxPageNumber\" content=\"0\"/>\n</head>\n<docTitle><text>")
            .Append(EpubV2Xml.Text(string.IsNullOrWhiteSpace(o.TitleText) ? st.Doc.Title : o.TitleText)).Append("</text></docTitle>\n<navMap>\n");
        var depth = new Stack<int>();
        var order = 0;
        foreach (var (level, href, text, _) in entries)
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

    /// <summary>
    /// The EPUB 2.0.1 package (piece 2, 3 Dec 2026): OPF 2.0, from the catalog's 2.0.1 metadata rules, written with
    /// the OPF 2 attributes the catalog has for 2.0.1 (<c>opf:scheme</c>, <c>opf:role</c>, <c>opf:event</c>), the cover as
    /// <c>meta name="cover"</c>, the NCX in the spine, and a <c>guide</c> (EPUB 2's landmarks).
    /// </summary>
    private static void WritePackage2(ZipArchive zip, EpubV2WriteState st)
    {
        var t = st.Target;
        var o = st.Outline;
        var meta = new StringBuilder();
        foreach (var rule in t.MetadataRules())
        {
            var c = t.Catalog.Construct(rule.ConstructId);
            if (c is null || !t.Supports(c)) continue;
            var values = rule.Source == "document.cover_asset"
                ? (st.CoverImageId is { } coverId ? new List<string> { coverId } : new List<string>())
                : Source(rule.Source, st);
            if (values.Count == 0) continue;
            t.Written.Add((c.Kind, c.Name));
            switch (c.Name)
            {
                case "dc:identifier":
                    meta.Append("<dc:identifier id=\"pub-id\"");
                    if (t.Use("package-metadata", "opf:scheme")) meta.Append(" opf:scheme=\"uuid\"");
                    meta.Append('>').Append(EpubV2Xml.Text(values[0])).Append("</dc:identifier>\n");
                    break;
                case "dc:creator":
                    foreach (var v in values)
                    {
                        meta.Append("<dc:creator");
                        if (t.Use("package-metadata", "opf:role")) meta.Append(" opf:role=\"aut\"");
                        meta.Append('>').Append(EpubV2Xml.Text(v)).Append("</dc:creator>\n");
                    }
                    break;
                case "dc:date":
                    meta.Append("<dc:date");
                    if (rule.Source == "computed:export_time" && t.Use("package-metadata", "opf:event")) meta.Append(" opf:event=\"modification\"");
                    meta.Append('>').Append(EpubV2Xml.Text(values[0].Length >= 10 ? values[0][..10] : values[0])).Append("</dc:date>\n");
                    break;
                case "meta-name-cover":
                    meta.Append("<meta name=\"cover\" content=\"").Append(EpubV2Xml.Attr(values[0])).Append("\"/>\n");
                    break;
                case var name when name.StartsWith("dc:", StringComparison.Ordinal):
                    foreach (var v in values) meta.Append('<').Append(name).Append('>').Append(EpubV2Xml.Text(v)).Append("</").Append(name).Append(">\n");
                    break;
            }
        }

        var sb = new StringBuilder("<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<package xmlns=\"http://www.idpf.org/2007/opf\" version=\"")
            .Append(t.Spec.PackageVersion).Append("\" unique-identifier=\"pub-id\">\n")
            .Append("<metadata xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:opf=\"http://www.idpf.org/2007/opf\">\n").Append(meta).Append("</metadata>\n<manifest>\n");
        foreach (var item in st.Manifest)
            sb.Append("<item id=\"").Append(item.Id).Append("\" href=\"").Append(EpubV2Xml.Attr(item.Href)).Append("\" media-type=\"").Append(item.MediaType).Append("\"/>\n");
        sb.Append("</manifest>\n<spine");
        if (st.Manifest.Any(m => m.Id == "ncx") && t.Use("spine-property", "toc")) sb.Append(" toc=\"ncx\"");
        sb.Append(">\n");
        foreach (var id in st.Spine) sb.Append("<itemref idref=\"").Append(id).Append("\"/>\n");
        sb.Append("</spine>\n");

        // The guide: EPUB 2's landmarks (the catalog's EPUB 2 form of the landmarks navigation).
        if (t.Use("nav-type", "guide"))
        {
            var refs = new List<(string Type, string Title, string Href)>();
            if (o.CoverFile is { } cf) refs.Add(("cover", "Cover", o.FileName(cf)));
            var body = o.Headings.FirstOrDefault(h => h.Level == 1) ?? o.Headings.FirstOrDefault();
            refs.Add(("text", body?.Text ?? st.Title(0), body is null ? o.FileName(0) : $"{o.FileName(body.File)}#{o.AnchorOf(body.Block)}"));
            if (st.BibliographyFile is { } bib)
                refs.Add(("bibliography", st.Names.References, o.BibliographyBlock is { } bb ? $"{o.FileName(bib)}#{o.AnchorOf(bb)}" : $"{o.FileName(bib)}#references"));
            sb.Append("<guide>\n");
            foreach (var (type, title, href) in refs)
                sb.Append("<reference type=\"").Append(type).Append("\" title=\"").Append(EpubV2Xml.Attr(title)).Append("\" href=\"").Append(EpubV2Xml.Attr(href)).Append("\"/>\n");
            sb.Append("</guide>\n");
        }
        sb.Append("</package>\n");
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
                    .Select(a => EpubV2InlineParser.Plain(new EpubV2InlineParser(st.Target.Catalog).Parse(AuthorName(a)))).Where(a => a.Length > 0).ToList(),
            "document.published_on" => new() { PublicationDate(o.DateText, st.Language.Code, DateTime.UtcNow) },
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

    private static readonly Regex AuthorLineBreak = new(@"\\\\(?:\*?\s*\[[^\]]*\])?|\\newline\b|\\par\b|\\(?:cr|break)\b|\r?\n", RegexOptions.Compiled);
    private static readonly Regex AuthorNote = new(@"\\(?:thanks|footnote|footnotemark|inst|affil|affiliation|textsuperscript|orcid|email)\s*\*?\s*(?=[{\[])", RegexOptions.Compiled);
    private static readonly Regex AuthorSuperscript = new(@"\$\s*\^\s*(?:\{[^{}]*\}|\S)\s*\$|\^\{[^{}]*\}", RegexOptions.Compiled);

    /// <summary>
    /// One author's name for <c>dc:creator</c> (12 Dec 2026, Hassan's retest: "A. Researcher Department of Physics", from
    /// <c>\author{A. Researcher\\Department of Physics}</c>). The name is the author's first line: what follows a line break
    /// is the affiliation or an address, and a <c>\thanks</c>, <c>\inst</c> or superscript mark is a note. EPUB's package
    /// metadata has no field for an affiliation, so it is left out of the package; the title page still prints it.
    /// </summary>
    internal static string AuthorName(string author)
    {
        var s = author;
        // Notes and marks with their arguments ({…} or […], nested braces included).
        for (var m = AuthorNote.Match(s); m.Success; m = AuthorNote.Match(s))
        {
            var end = m.Index + m.Length;
            while (end < s.Length && (s[end] == '{' || s[end] == '['))
            {
                var (open, close) = s[end] == '{' ? ('{', '}') : ('[', ']');
                var depth = 0;
                var i = end;
                for (; i < s.Length; i++)
                {
                    if (s[i] == '\\') { i++; continue; }
                    if (s[i] == open) depth++;
                    else if (s[i] == close && --depth == 0) break;
                }
                end = Math.Min(i + 1, s.Length);
                while (end < s.Length && char.IsWhiteSpace(s[end]) && end + 1 < s.Length && (s[end + 1] == '{' || s[end + 1] == '[')) end++;
            }
            s = s[..m.Index] + s[end..];
        }
        s = AuthorSuperscript.Replace(s, "");
        var first = AuthorLineBreak.Split(s).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? "";
        return first.TrimEnd(',', ';').Trim();
    }

    private static readonly Regex YearOnly = new(@"\b(1[5-9]\d{2}|2\d{3})\b", RegexOptions.Compiled);

    /// <summary>
    /// The book's <c>dc:date</c> (12 Dec 2026, Hassan's retest: some books had none). The title page's date when it reads
    /// as one (in English or the document's language: "3 December 2026", "3 décembre 2026", "2026-12-03"; "December 2026"
    /// as 2026-12), its year alone when only that reads ("Winter 2026"), else <paramref name="today"/>: a date the package always has, in the form
    /// EPUB requires (W3CDTF: YYYY-MM-DD, YYYY-MM or YYYY).
    /// </summary>
    internal static string PublicationDate(string? dateText, string languageCode, DateTime today)
    {
        var text = (dateText ?? "").Trim();
        if (text.Length > 0 && !text.Contains('\\'))
        {
            if (Regex.IsMatch(text, @"^\d{4}(-\d{2})?$")) return text;
            // A month without a day ("December 2026") is that month (YYYY-MM), not its first day.
            var form = Regex.IsMatch(text, @"(?<![\d-])\d{1,2}(?![\d-])|^\d{4}-\d{2}-\d{2}") ? "yyyy-MM-dd" : "yyyy-MM";
            const System.Globalization.DateTimeStyles utc = System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal;
            if (DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, utc, out var date))
                return date.ToString(form, System.Globalization.CultureInfo.InvariantCulture);
            try
            {
                if (DateTime.TryParse(text, System.Globalization.CultureInfo.GetCultureInfo(languageCode), utc, out date))
                    return date.ToString(form, System.Globalization.CultureInfo.InvariantCulture);
            }
            catch (System.Globalization.CultureNotFoundException) { }
            if (YearOnly.Match(text) is { Success: true } year) return year.Value;
        }
        return today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static string Summary(EpubV2WriteState st)
    {
        var parts = new List<string> { "This publication has a navigable table of contents and headings in reading order." };
        if (st.Images > 0)
            parts.Add(st.ImagesWithoutAlt == 0 ? "Every image has a text alternative." : $"{st.ImagesWithoutAlt} of {st.Images} images have no text alternative.");
        // 13 Dec 2026: the alternative text is the formula in words when the speech engine ran.
        if (st.HasMath) parts.Add(st.SpokenMath
            ? "Mathematics is written as MathML, with a spoken description of each formula as alternative text and its LaTeX source as an annotation."
            : "Mathematics is written as MathML, with its LaTeX source as alternative text.");
        if (st.HasPageList) parts.Add("A page list follows the page numbers of the PDF edition.");
        return string.Join(" ", parts);
    }

    /// <summary>
    /// The book's stylesheet, the same for EPUB 3 and EPUB 2.0.1 (CSS 2 only). 12 Dec 2026 (the tester's science EPUB): the
    /// Contents page (the nav's <c>ol</c>, required by EPUB 3) and the references list hide their list numbers, which
    /// doubled the entries' own ("1. 1 Introduction", "2. 1.2 Scope", "1. [1] Einstein"); a reference hangs from its label.
    /// A short table header (<c>γ (s⁻¹)</c>) may still wrap at phone width: <c>white-space: nowrap</c> on header cells would
    /// make a table with several of them wider than the screen, so it is not set.
    /// <para>12 Dec 2026 (Hassan's retest, dark reading themes): a drawn picture (TikZ, raw LaTeX) is black ink on a
    /// transparent page and vanished on a dark page; it sits on white paper here, and in its own SVG
    /// (<see cref="EpubV2SvgPaper"/>) for readers that ignore a background on an image. Every rule that sets a background
    /// sets its text colour too: the header cells' light grey under a dark theme's white text could not be read.</para>
    /// </summary>
    internal const string Css = """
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
        th { background: #eee; color: #000; }
        pre { white-space: pre-wrap; font-size: 0.85em; background: #f4f4f4; color: #000; padding: 0.6em; }
        .equation { display: table; width: 100%; display: flex; align-items: center; margin: 1em 0; }
        .eq-body { display: table-cell; display: block; flex: 1 1 auto; min-width: 0; max-width: 100%; overflow-x: auto; overflow-y: hidden; text-align: center; }
        .eq-number { display: table-cell; display: block; flex: 0 0 auto; vertical-align: middle; padding-left: 1em; white-space: nowrap; text-align: right; }
        [dir="rtl"] .eq-number { padding-left: 0; padding-right: 1em; text-align: left; }
        .eq-numbers { line-height: 2; }
        math[display="block"] { margin: 0.4em 0; }
        .theorem, .proof { margin: 1em 0; }
        .thm-plain p { font-style: italic; }
        .thm-plain .theorem-head, .thm-plain .theorem-note, .thm-plain math { font-style: normal; }
        .theorem-head { margin-right: 0.3em; }
        .qed { text-align: right; margin-top: 0; }
        .verse, .verse-lines { white-space: pre-line; margin-left: 2em; }
        blockquote { margin: 1em 2em; }
        .attribution { text-align: right; font-style: italic; }
        .callout { border-left: 4px solid #888; padding: 0.4em 0.8em; margin: 1em 0; }
        .callout-title { font-weight: bold; margin-top: 0; }
        .noteref { vertical-align: super; font-size: 0.75em; }
        .footnote { font-size: 0.9em; }
        .references li { margin-bottom: 0.4em; }
        #toc ol, ol.references, ul.references { list-style: none; list-style-type: none; padding-left: 0; margin-left: 0; }
        #toc ol ol { padding-left: 1.5em; }
        .references li { padding-left: 2.2em; text-indent: -2.2em; }
        .lilia-unsupported { color: #a33; font-style: italic; }
        .lilia-missing-image { color: #555; border: 1px dashed #999; padding: 0.2em 0.5em; display: inline-block; font-size: 0.9em; }
        figure.inline-figure { margin: 0.8em 0; text-align: center; }
        .smallcaps { font-variant: small-caps; }
        img.math-image { max-width: 100%; }
        img.math-image.display { display: block; margin: 0.5em auto; }
        .equation img.math-image.display { display: inline-block; }
        .subfigure { display: inline-block; margin: 0.5em; vertical-align: top; max-width: 45%; }
        .table-notes { font-size: 0.85em; margin: -0.6em auto 1em auto; }
        .table-note { margin: 0.1em 0; }
        .tnote a { text-decoration: none; }
        .group-head th { border-bottom: 1px solid #444; }
        figure.embed img, img.drawn { max-width: 100%; height: auto; }
        img.drawn { background: #fff; padding: 0.25em; box-sizing: border-box; }
        code.tex { white-space: pre-wrap; overflow-wrap: anywhere; word-wrap: break-word; word-break: break-word; }
        code.tex.display, .eq-body code.tex { display: block; text-align: left; }
        .equation-split { display: block; }
        .intertext { display: block; margin: 0.4em 0; text-align: left; }
        """;
}
