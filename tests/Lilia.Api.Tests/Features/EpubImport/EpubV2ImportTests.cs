using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Features.EpubImport.Contracts;
using Lilia.Api.Features.EpubImport.Services;
using Lilia.Api.Tests.Features.EpubExport;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.DTOs;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubImport;

/// <summary>
/// The EPUB import onto the catalog (piece 3, 3 Dec 2026; launch-bot #291): catalog-driven, streamed chapter by chapter,
/// MathML and inline marks kept, every unmapped construct in the diagnostics, behind <c>Features:EpubImportV2</c> (off by
/// default: the old importer runs). The catalog is the migrated test database's.
/// </summary>
public class EpubV2ImportTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public EpubV2ImportTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private async Task<EpubV2Catalog> CatalogAsync()
    {
        await using var db = CreateDbContext();
        return await EpubV2CatalogProvider.LoadAsync(db);
    }

    private static EpubV2ImportResult Import(EpubV2Catalog catalog, byte[] epub) => EpubV2Importer.Read(catalog, new MemoryStream(epub));

    private static string Text(EpubV2ImportedBlock b) => JsonSerializer.Serialize(b.Content);

    // ── A hand-made book ──

    /// <summary>An EPUB of the given chapter bodies (XHTML inside body), with optional extra files.</summary>
    public static byte[] Book(string version, IEnumerable<string> bodies, IDictionary<string, byte[]>? files = null, bool epub2Doctype = false)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            void Put(string name, string text)
            {
                using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false));
                w.Write(text);
            }
            Put("mimetype", "application/epub+zip");
            Put("META-INF/container.xml", """
                <?xml version="1.0"?>
                <container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
                  <rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
                </container>
                """);
            var list = bodies.ToList();
            var items = string.Join("\n", list.Select((_, i) => $"<item id=\"c{i}\" href=\"text/c{i}.xhtml\" media-type=\"application/xhtml+xml\"/>"));
            var images = string.Join("\n", (files ?? new Dictionary<string, byte[]>()).Keys.Select((k, i) => $"<item id=\"img{i}\" href=\"{k}\" media-type=\"image/png\"/>"));
            var refs = string.Join("", list.Select((_, i) => $"<itemref idref=\"c{i}\"/>"));
            Put("OEBPS/content.opf", $"""
                <?xml version="1.0"?>
                <package xmlns="http://www.idpf.org/2007/opf" version="{version}" unique-identifier="id">
                  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/"><dc:title>EPUB import test</dc:title><dc:language>en</dc:language><dc:identifier id="id">x</dc:identifier></metadata>
                  <manifest>{items}{images}</manifest>
                  <spine>{refs}</spine>
                </package>
                """);
            for (var i = 0; i < list.Count; i++)
                Put($"OEBPS/text/c{i}.xhtml", (epub2Doctype
                    ? "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.1//EN\" \"http://www.w3.org/TR/xhtml11/DTD/xhtml11.dtd\">\n"
                    : "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n")
                    + $"<html xmlns=\"http://www.w3.org/1999/xhtml\" xmlns:epub=\"http://www.idpf.org/2007/ops\"><head><title>c{i}</title></head><body>{list[i]}</body></html>");
            foreach (var (name, bytes) in files ?? new Dictionary<string, byte[]>())
                using (var s = zip.CreateEntry("OEBPS/" + name).Open()) s.Write(bytes);
        }
        return ms.ToArray();
    }

    /// <summary>The launch bot's #291 test book (25 Nov 2026): headings, a block and an inline formula, a bold word.</summary>
    public static byte[] Issue291Book() => Book("3.0", new[]
    {
        """
        <h1>Introduction</h1>
        <p>Some opening text.</p>
        <h2>Energy</h2>
        <p>Mass and energy are related.</p>
        <math xmlns="http://www.w3.org/1998/Math/MathML" display="block"><mi>E</mi><mo>=</mo><mi>m</mi><msup><mi>c</mi><mn>2</mn></msup></math>
        <p>Pythagoras: <math xmlns="http://www.w3.org/1998/Math/MathML"><msup><mi>a</mi><mn>2</mn></msup><mo>+</mo><msup><mi>b</mi><mn>2</mn></msup><mo>=</mo><msup><mi>c</mi><mn>2</mn></msup></math> is <strong>important</strong>.</p>
        """,
    });

    [Fact]
    public async Task Issue_291_maths_and_bold_survive_and_the_diagnostics_say_what_was_converted()
    {
        var result = Import(await CatalogAsync(), Issue291Book());
        result.Blocks.Select(b => b.Type).Should().Equal("heading", "paragraph", "heading", "paragraph", "equation", "paragraph");
        result.Blocks[0].Content["level"].Should().Be(1);
        result.Blocks[2].Content["level"].Should().Be(2);
        result.Blocks[4].Content["latex"].Should().Be("E=mc^2");
        result.Blocks[5].Content["text"].Should().Be("Pythagoras: $a^2+b^2=c^2$ is **important**.");
        result.Formulas.Should().Be(2);
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.MATHML_CONVERTED", "no annotation: the conversion is reported, not silent");
    }

    /// <summary>The tester's 12.6 MB book with 2,273 SVG formulas (3 Dec 2026), refused before: its shape reads in the v2 importer.</summary>
    [Fact]
    public async Task A_maths_book_with_2300_svg_pictures_reads_with_every_picture()
    {
        var result = Import(await CatalogAsync(), Lilia.Api.Tests.Shared.SafeZipTests.MathsBook(2_300));
        result.NotABook.Should().BeNull();
        result.Chapters.Should().Be(30);
        result.Blocks.Count(b => b.Type == "paragraph").Should().Be(2_300);
        result.Blocks.First(b => b.Type == "paragraph").Content["text"].Should().Be("Since $y = x^0$ we have the next step.",
            "a formula's picture inside a line reads as maths from its alt text");
    }

    [Fact]
    public async Task Inline_marks_links_and_nested_marks_come_back_as_marks()
    {
        var result = Import(await CatalogAsync(), Book("3.0", new[]
        {
            """
            <p>A <b>bold</b>, <em>italic <strong>both</strong></em>, <u>under</u>, <del>gone</del>, <code>x &lt; y</code>, x<sup>2</sup>, H<sub>2</sub>O,
            <a href="https://example.org/a?b=1">a link</a>, in<strong>side</strong>word, <span style="font-weight:bold">styled</span>, <kbd>Ctrl</kbd>.</p>
            <p>Costs $5 and {braces} and a \backslash.</p>
            """,
        }));
        var text = (string)result.Blocks.Single(b => b.Type == "paragraph" && Text(b).Contains("bold")).Content["text"]!;
        text.Should().Be(@"A **bold**, \emph{italic **both**}, __under__, ~~gone~~, `x < y`, x^2^, H%%2%%O, \href{https://example.org/a?b=1}{a link}, in\textbf{side}word, **styled**, `Ctrl`.");
        var escaped = (string)result.Blocks.Last().Content["text"]!;
        escaped.Should().Be(@"Costs \$5 and \{braces\} and a \textbackslash{}backslash.");
    }

    [Fact]
    public async Task Pictures_of_formulas_become_equations_and_other_pictures_figures_with_their_bytes()
    {
        var png = Convert.FromBase64String(EpubV2Fixtures.Png()[22..]);
        var result = Import(await CatalogAsync(), Book("3.0", new[]
        {
            """
            <p><img src="../images/eq1.png" alt="\int_0^1 x^2\,dx = \frac{1}{3}" class="math-image display"/></p>
            <figure><img src="../images/photo.png" alt="A blue rectangle"/><figcaption><span class="caption-label">Figure 1</span>: A plot.</figcaption></figure>
            <p>Inline <img src="../images/eq1.png" alt="x_i^2"/> maths, and <img src="../images/photo.png" alt="a little icon"/> a picture.</p>
            <figure><img src="../images/missing.png" alt="Gone"/></figure>
            """,
        }, new Dictionary<string, byte[]> { ["images/eq1.png"] = png, ["images/photo.png"] = png }));
        result.Blocks[0].Type.Should().Be("equation");
        result.Blocks[0].Content["latex"].Should().Be(@"\int_0^1 x^2\,dx = \frac{1}{3}");
        result.Blocks[1].Type.Should().Be("figure");
        ((string)result.Blocks[1].Content["src"]!).Should().StartWith("data:image/png;base64,");
        result.Blocks[1].Content["caption"].Should().Be("A plot.");
        result.Blocks[1].Content["alt"].Should().Be("A blue rectangle");
        result.Blocks[2].Content["text"].Should().Be("Inline $x_i^2$ maths, and [a little icon] a picture.");
        result.Blocks[3].Warnings.Should().ContainSingle(w => w.Contains("isn't in the book"));
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.IMAGE_MISSING" && d.Category == "missing_asset" && d.BlockId == result.Blocks[3].Id);
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.INLINE_IMAGE");
    }

    [Fact]
    public async Task What_no_row_maps_is_kept_and_counted_never_dropped()
    {
        var result = Import(await CatalogAsync(), Book("3.0", new[]
        {
            """
            <dl><dt>Term</dt><dd>Its meaning.</dd></dl>
            <details><summary>More</summary><p>Hidden text.</p></details>
            <div class="calibre">Loose text in a div <abbr>NASA</abbr>.</div>
            <script>alert(1)</script>
            <nav epub:type="landmarks"><ol><li><a href="#x">Start</a></li></ol></nav>
            <p>A <span epub:type="pagebreak" role="doc-pagebreak" title="12"/>page marker.</p>
            """,
        }));
        var all = string.Join("\n", result.Blocks.Select(Text));
        foreach (var words in new[] { "Term", "Its meaning.", "More", "Hidden text.", "Loose text in a div NASA." })
            all.Should().Contain(words);
        all.Should().NotContain("alert").And.NotContain("Start");
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.UNMAPPED_ELEMENT" && d.ElementPath!.Contains("<dl>"));
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.UNMAPPED_ELEMENT" && d.ElementPath!.Contains("<details>"));
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.UNMAPPED_INLINE" && d.ElementPath!.Contains("<abbr>"));
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.SKIPPED");
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.NAVIGATION_SKIPPED");
        result.Diagnostics.Should().Contain(d => d.Code == "EPUB.PAGE_MARKER");
        result.Diagnostics.Select(d => d.Category).Should().OnlyContain(c => AllowedCategories.Contains(c), "the column's CHECK constraint");
    }

    private static readonly HashSet<string> AllowedCategories = new()
    {
        "unsupported_class", "unsupported_package", "load_order", "unknown_macro", "missing_asset", "bibliography_unresolved",
        "preamble_conflict", "parse_ambiguity", "auto_shimmed", "size_truncated",
    };

    [Fact]
    public async Task An_EPUB_2_page_with_named_entities_is_read_whole_and_its_notes_reach_their_references()
    {
        var result = Import(await CatalogAsync(), Book("2.0", new[]
        {
            """
            <h1>Chapter&nbsp;One</h1>
            <p>Caf&eacute; &mdash; AT&T&hellip; a note<a href="#n1" class="noteref">1</a>.</p>
            <ul><li>One</li><li>Two<ul><li>Nested</li></ul></li></ul>
            <div class="footnote" id="n1"><p><a href="#r1">1</a>. The note's <em>text</em>.</p></div>
            """,
            "<p>Second file, a note in another file<a href=\"c0.xhtml#n1\" epub:type=\"noteref\">1</a>.</p>",
        }, epub2Doctype: true));
        result.PackageVersion.Should().Be("2.0");
        // A heading is one line: its no-break space is a space, not a tie the heading would show as "~" (4 Dec 2026).
        result.Blocks[0].Content["text"].Should().Be("Chapter One");
        result.Blocks[1].Content["text"].Should().Be(@"Café — AT&T… a note\footnote{The note's *text*.}.");
        var list = result.Blocks.Single(b => b.Type == "list");
        Text(list).Should().Contain("Nested").And.Contain("children");
        result.Blocks.Should().Contain(b => b.Type == "chapterBreak", "the second file doesn't open with a chapter heading");
        result.Blocks.Last().Content["text"].Should().Be(@"Second file, a note in another file\footnote{The note's *text*.}.");
        result.Diagnostics.Should().NotContain(d => d.Code == "EPUB.UNREADABLE_CHAPTER");
    }

    [Fact]
    public async Task Every_template_a_render_row_names_has_a_reader_or_a_visible_fallback()
    {
        var catalog = await CatalogAsync();
        var readers = EpubV2BlockReaders.ByTemplate.Keys.Append("file-break").ToHashSet();
        var missing = catalog.BlockMappings.Where(b => b.Disposition == "render" && !readers.Contains(b.TemplateKey!)).Select(b => $"{b.BlockType}/{b.TemplateKey}").ToList();
        _out.WriteLine("Rows without a reader (read as a paragraph with a warning): " + (missing.Count == 0 ? "none" : string.Join(", ", missing)));
        missing.Should().BeEmpty("each template the export writes has its reverse");
        var inline = catalog.Inlines.Values.Select(i => i.TemplateKey).Distinct();
        inline.Should().BeSubsetOf(new[] { "inline-mark", "inline-math", "link", "citation", "cross-reference", "noteref" });
    }

    // ── Round trip: export with the v2 exporter, import back ──

    /// <summary>The block types a round trip may change, each with why. Anything else is a failure.</summary>
    private static readonly Dictionary<string, string> KnownDifferences = new()
    {
        ["-pageBreak"] = "the catalog drops page breaks in a reflowable book (export row disposition drop)",
        ["-columnBreak"] = "dropped by the export (no columns in a reflowable book)",
        ["-chapterBreak"] = "a chapter break becomes the file boundary; the import writes one only where the next file doesn't open with a level-1 heading",
        ["+chapterBreak"] = "a file that doesn't open with a level-1 heading gets a chapter break",
        ["-footnote"] = "a footnote block comes back as a footnote mark in a paragraph when the note isn't on its own",
    };

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task Round_trip_through_the_v2_export_keeps_blocks_maths_and_marks(string version)
    {
        var catalog = await CatalogAsync();
        var original = EpubV2Fixtures.Academic();
        var (epub, _) = await EpubV2ExportTests.ExportAsync(catalog,
            new InMemoryEpubSource(EpubV2Fixtures.Doc(labelNumbers: EpubV2Fixtures.LabelNumbersJson), original, EpubV2Fixtures.Entries()), version);
        var result = Import(catalog, epub);

        var before = original.Select(b => b.Item1).Where(t => t != "tableOfContents" || version != "2.0.1").ToList();
        var after = result.Blocks.Select(b => b.Type).ToList();
        var diff = Diff(before, after);
        _out.WriteLine($"EPUB {version}: {before.Count} blocks out, {after.Count} back. Differences:");
        foreach (var d in diff) _out.WriteLine("  " + d);
        _out.WriteLine("Imported: " + string.Join(", ", after));
        foreach (var b in result.Blocks) _out.WriteLine($"  {b.Type}: {Text(b)[..Math.Min(160, Text(b).Length)]}");
        foreach (var d in result.Diagnostics) _out.WriteLine($"  diag {d.Severity} {d.Code} {d.Message}");

        var unexplained = diff.Where(d => !KnownDifferences.ContainsKey(d.Split(' ')[0]) && !Epub2Explained(version, d)).ToList();
        unexplained.Should().BeEmpty("every change a round trip makes is a known, documented one");

        // Maths: every display formula comes back (labels aside: they become the block's label).
        var eqBefore = original.Where(b => b.Item1 == "equation").Select(b => JsonDocument.Parse(b.Item2).RootElement)
            .Select(e => Norm(e.TryGetProperty("latex", out var l) ? l.GetString()! : e.GetProperty("source").GetString()!)).ToList();
        var eqAfter = result.Blocks.Where(b => b.Type == "equation").Select(b => Norm((string)b.Content["latex"]!)).ToList();
        _out.WriteLine("Equations out: " + string.Join(" | ", eqBefore));
        _out.WriteLine("Equations in:  " + string.Join(" | ", eqAfter));
        if (version == "3.4") eqAfter.Should().BeEquivalentTo(eqBefore, "the LaTeX travels in the MathML's annotation");
        else eqAfter.Count.Should().BeGreaterThanOrEqualTo(eqBefore.Count - 1, "EPUB 2 maths are pictures with the LaTeX as alt text (a refused formula is text)");

        // Marks: the first paragraph's bold, italic, code, sup/sub, link, maths, citation and note all come back as marks.
        var para = (string)result.Blocks.First(b => b.Type == "paragraph" && Text(b).Contains("bold")).Content["text"]!;
        _out.WriteLine("Paragraph back: " + para);
        para.Should().Contain("**bold**").And.Contain("*italic*").And.Contain("`code`").And.Contain(@"\href{https://example.org/a?b=1&c=2}{Example}");
        para.Should().Contain("@cite{knuth84}").And.Contain(@"\footnote{");
        if (version == "3.4")
        {
            para.Should().Contain("__underline__").And.Contain("~~strike~~").And.Contain("==marked==").And.Contain("x^2^").And.Contain("H%%2%%O");
            para.Should().Contain(@"$\alpha^2 + \beta^2 = \gamma^2$");
        }
        var bib = result.Blocks.Single(b => b.Type == "bibliography");
        ((string)bib.Content["text"]!).Should().Contain("@cite[knuth84]").And.Contain("@cite[lamport94]");
    }

    private static bool Epub2Explained(string version, string diff) =>
        version == "2.0.1" && Epub2Differences.Any(k => diff.StartsWith(k, StringComparison.Ordinal));

    /// <summary>EPUB 2 has no epub:type or roles: blocks known only by them read as their parts.</summary>
    private static readonly string[] Epub2Differences =
    {
        "-tableOfContents",                   // the NCX replaces it (the row's epub2_template_key is drop)
        "-figure", "+paragraph",              // a figure whose picture wasn't packed is a bare div: its caption, as text
    };

    private static string Norm(string tex) =>
        System.Text.RegularExpressions.Regex.Replace(System.Text.RegularExpressions.Regex.Replace(tex, @"\\label\s*\{[^{}]*\}", ""), @"\s+", "");

    /// <summary>The added (+) and removed (−) block types between two sequences (a longest-common-subsequence diff).</summary>
    private static List<string> Diff(List<string> a, List<string> b)
    {
        var lcs = new int[a.Count + 1, b.Count + 1];
        for (var i = a.Count - 1; i >= 0; i--)
            for (var j = b.Count - 1; j >= 0; j--)
                lcs[i, j] = a[i] == b[j] ? lcs[i + 1, j + 1] + 1 : Math.Max(lcs[i + 1, j], lcs[i, j + 1]);
        var diff = new List<string>();
        int x = 0, y = 0;
        while (x < a.Count && y < b.Count)
        {
            if (a[x] == b[y]) { x++; y++; }
            else if (lcs[x + 1, y] >= lcs[x, y + 1]) diff.Add($"-{a[x++]} (at {x})");
            else diff.Add($"+{b[y++]} (at {y})");
        }
        while (x < a.Count) diff.Add($"-{a[x++]} (at {x})");
        while (y < b.Count) diff.Add($"+{b[y++]} (at {y})");
        return diff;
    }

    // ── Streaming: linear in the book ──

    /// <summary>Math for the large books: MathML with the LaTeX annotation, without starting KaTeX (this test measures the import).</summary>
    private sealed class AnnotatedMath : IEpubV2MathConverter
    {
        public Task<string?> ToMathMLAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, CancellationToken ct = default) =>
            Task.FromResult<string?>($"<math xmlns=\"http://www.w3.org/1998/Math/MathML\"{(display ? " display=\"block\"" : "")}><semantics><mrow><mi>x</mi></mrow>" +
                                     $"<annotation encoding=\"application/x-tex\">{EpubV2Xml.Text(tex)}</annotation></semantics></math>");
    }

    /// <summary>
    /// The owner's 2,000-block requirement: a book made by the v2 exporter from 500, 1,000 and 2,000 blocks is read back
    /// with time and memory per block about the same, one chapter file at a time (the largest file read is a small part of
    /// the book).
    /// </summary>
    [Fact]
    // A measure, not a behaviour (3 Dec 2026): the process's allocations include other tests' when the suite runs in
    // parallel (1.62 against 1.5 in the full run; it passes alone), so it runs with the nightly ones, like the export's.
    [Trait("Category", "Nightly")]
    public async Task A_2000_block_book_imports_in_linear_time_and_memory()
    {
        var catalog = await CatalogAsync();
        var books = new Dictionary<int, byte[]>();
        foreach (var n in new[] { 200, 500, 1000, 2000 })
            books[n] = (await EpubV2ExportTests.ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc(), EpubV2Fixtures.Large(n)), math: new AnnotatedMath())).Epub;
        Import(catalog, books[200]); // warm-up (JIT)

        var rows = new List<(int Blocks, double Ms, long Bytes, int Back, long Largest, long Size)>();
        foreach (var n in new[] { 500, 1000, 2000 })
        {
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            var result = Import(catalog, books[n]);
            sw.Stop();
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            var uncompressed = new ZipArchive(new MemoryStream(books[n])).Entries.Where(e => e.FullName.EndsWith(".xhtml")).Sum(e => e.Length);
            rows.Add((n, sw.Elapsed.TotalMilliseconds, allocated, result.Blocks.Count, result.LargestChapterBytes, uncompressed));
            _out.WriteLine($"{n} blocks: {sw.Elapsed.TotalMilliseconds:F0} ms, {allocated / 1024 / 1024} MB allocated ({allocated / n / 1024} KB a block), " +
                           $"{result.Blocks.Count} blocks back, {result.Chapters} chapter files, largest {result.LargestChapterBytes / 1024} KB of {uncompressed / 1024} KB XHTML, " +
                           $"{books[n].Length / 1024} KB file, {result.Formulas} formulas");
            result.Blocks.Count(b => b.Type != "chapterBreak").Should().BeInRange(n - 5, n + 5, "every block comes back (the contents block aside)");
            result.Blocks.Count(b => b.Type == "equation").Should().Be(EpubV2Fixtures.Large(n).Count(b => b.Item1 == "equation"));
        }
        var perBlock = rows.Select(r => r.Ms / r.Blocks).ToList();
        var bytesPerBlock = rows.Select(r => (double)r.Bytes / r.Blocks).ToList();
        (bytesPerBlock[2] / bytesPerBlock[0]).Should().BeLessThan(1.5, "memory per block stays the same from 500 to 2,000 blocks");
        (perBlock[2] / perBlock[0]).Should().BeLessThan(3, "time per block stays about the same");
        (rows[2].Largest * 5).Should().BeLessThan(rows[2].Size, "the book is read a chapter file at a time, never as one page");
    }

    // ── Production safety: the setting ──

    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, byte[] bytes, string name)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("application/epub+zip");
        form.Add(file, "file", name);
        return await client.PostAsync("/api/lilia/imports/epub", form);
    }

    [Fact]
    public async Task Off_by_default_the_old_importer_runs_and_on_the_catalog_importer_stages_the_review()
    {
        var owner = $"epubv2-import-{Guid.NewGuid():N}";
        await SeedUserAsync(owner);

        // Off (the default): the old parser, exactly as before (#291's flattened maths and all).
        var off = await UploadAsync(CreateClientAs(owner), Issue291Book(), "issue291.epub");
        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        var offIds = (await off.Content.ReadFromJsonAsync<LatexImportUploadResponseDto>())!;
        await using (var db = CreateDbContext())
        {
            (await db.ImportDiagnostics.AnyAsync(d => d.SessionId == offIds.SessionId && d.Code == "EPUB.IMPORTER_V2")).Should().BeFalse();
            (await db.ImportBlockReviews.AnyAsync(b => b.SessionId == offIds.SessionId && b.OriginalType == "equation")).Should().BeFalse("the old importer flattens it (#291)");
        }

        // On: the catalog importer, through the same job, review session and diagnostics.
        await using var on = Fixture.Factory.WithWebHostBuilder(b => b.UseSetting("Features:EpubImportV2", "true"));
        using var client = on.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", owner);
        var res = await UploadAsync(client, Issue291Book(), "issue291.epub");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var ids = (await res.Content.ReadFromJsonAsync<LatexImportUploadResponseDto>())!;
        await using (var db = CreateDbContext())
        {
            var session = await db.ImportReviewSessions.SingleAsync(s => s.Id == ids.SessionId);
            session.SourceFormat.Should().Be("epub");
            session.DocumentTitle.Should().Be("EPUB import test");
            var blocks = await db.ImportBlockReviews.Where(b => b.SessionId == ids.SessionId).OrderBy(b => b.SortOrder).ToListAsync();
            blocks.Select(b => b.OriginalType).Should().Equal("heading", "paragraph", "heading", "paragraph", "equation", "paragraph");
            blocks[4].OriginalContent.RootElement.GetProperty("latex").GetString().Should().Be("E=mc^2");
            blocks[5].OriginalContent.RootElement.GetProperty("text").GetString().Should().Contain("**important**").And.Contain("$a^2+b^2=c^2$");
            var diags = await db.ImportDiagnostics.Where(d => d.SessionId == ids.SessionId).ToListAsync();
            diags.Should().Contain(d => d.Code == "EPUB.IMPORTER_V2");
            diags.Should().Contain(d => d.Code == "EPUB.MATHML_CONVERTED");
        }

        // The older endpoint that answers blocks without staging them reads the same way when the setting is on.
        var form = new MultipartFormDataContent();
        var book = new ByteArrayContent(Issue291Book());
        book.Headers.ContentType = MediaTypeHeaderValue.Parse("application/epub+zip");
        form.Add(book, "file", "issue291.epub");
        var direct = await client.PostAsync("/api/lilia/epub/import", form);
        direct.StatusCode.Should().Be(HttpStatusCode.OK, await direct.Content.ReadAsStringAsync());
        using (var json = JsonDocument.Parse(await direct.Content.ReadAsStringAsync()))
            json.RootElement.GetProperty("blocks").EnumerateArray().Select(b => b.GetProperty("type").GetString())
                .Should().Equal("heading", "paragraph", "heading", "paragraph", "equation", "paragraph");

        // Not a book: a 400 that writes nothing, as before.
        var bad = await UploadAsync(client, Book("3.0", new[] { "<p>x</p>" })[..100], "broken.epub");
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
