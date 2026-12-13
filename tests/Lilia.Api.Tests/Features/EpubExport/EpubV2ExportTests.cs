using System.Diagnostics;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Core.Entities.Epub;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The EPUB v2 export, piece 1 (3 Dec 2026): data-driven from the #671 catalog (on the migrated database), block by
/// block with a per-block cache, and off by default. The EPUBCheck and Ace runs are in <see cref="EpubV2ValidationTests"/>.
/// </summary>
public class EpubV2ExportTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public EpubV2ExportTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private static readonly XNamespace Xhtml = "http://www.w3.org/1999/xhtml";
    private static readonly XNamespace Ops = "http://www.idpf.org/2007/ops";
    private static readonly XNamespace MathMl = "http://www.w3.org/1998/Math/MathML";

    private async Task<EpubV2Catalog> CatalogAsync()
    {
        await using var db = CreateDbContext();
        return await EpubV2CatalogProvider.LoadAsync(db);
    }

    internal static async Task<(byte[] Epub, EpubV2ExportResult Result)> ExportAsync(EpubV2Catalog catalog, IEpubV2DocumentSource source,
        string? version = null, IEpubV2FragmentCache? cache = null, IEpubV2MathConverter? math = null, IEpubV2PictureRenderer? pictures = null,
        Lilia.Api.Services.IMathSpeech? speech = null)
    {
        var target = EpubV2Target.Resolve(catalog, version, out var error) ?? throw new InvalidOperationException(error);
        var exporter = new EpubV2Exporter(null!, math ?? SharedMath, cache ?? new EpubV2MemoryFragmentCache(), NullLogger<EpubV2Exporter>.Instance, pictures, speech: speech);
        using var ms = new MemoryStream();
        var result = await exporter.ExportAsync(source, target, ms);
        return (ms.ToArray(), result);
    }

    internal static readonly EpubV2KatexMath SharedMath = new(NullLogger<EpubV2KatexMath>.Instance, new ConfigurationBuilder().Build());

    private static InMemoryEpubSource Academic() =>
        new(EpubV2Fixtures.Doc(labelNumbers: EpubV2Fixtures.LabelNumbersJson), EpubV2Fixtures.Academic(), EpubV2Fixtures.Entries());

    // ── Production safety: the route is off by default ──

    [Fact]
    public async Task With_the_setting_off_the_route_does_not_exist_and_the_old_export_is_still_there()
    {
        var owner = $"epubv2-off-{Guid.NewGuid():N}";
        await SeedUserAsync(owner);
        var doc = await SeedDocumentAsync(owner);
        using var client = CreateClientAs(owner);

        (await client.GetAsync($"/api/documents/{doc.Id}/export/epub")).StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await CreateAnonymousClient().GetAsync($"/api/documents/{doc.Id}/export/epub")).StatusCode.Should().Be(HttpStatusCode.NotFound,
            "off, the route doesn't exist: no sign-in challenge either");
        // The old export is where it was (anonymous: asked to sign in, so the route exists).
        (await CreateAnonymousClient().PostAsync("/api/lilia/epub/export", new StringContent("{}", System.Text.Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task With_the_setting_on_a_document_exports_as_an_epub_for_someone_who_can_read_it()
    {
        var owner = $"epubv2-on-{Guid.NewGuid():N}";
        await SeedUserAsync(owner);
        var doc = await SeedDocumentAsync(owner, "My Book");
        await SeedBlockAsync(doc.Id, "heading", """{"text":"Hello","level":1}""", 0);
        await SeedBlockAsync(doc.Id, "paragraph", """{"text":"With **bold** and $x^2$."}""", 1);

        await using var on = Fixture.Factory.WithWebHostBuilder(b => b.UseSetting("Features:EpubExportV2", "true"));
        using var client = on.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", owner);

        var response = await client.GetAsync($"/api/documents/{doc.Id}/export/epub");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("application/epub+zip");
        response.Headers.GetValues("X-Lilia-Epub-Version").Single().Should().Be("epub-3.4");
        var bytes = await response.Content.ReadAsByteArrayAsync();
        EpubV2Fixtures.Entry(bytes, "mimetype").Should().Be("application/epub+zip");
        EpubV2Fixtures.Entry(bytes, "EPUB/ch001.xhtml").Should().Contain("<strong>bold</strong>").And.Contain("<math");

        response.Headers.GetValues("X-Lilia-Epub-Check").Single().Should().Be("not-run", "a file sent unchecked says so");
        (await client.GetAsync($"/api/documents/{doc.Id}/export/epub?version=9.9")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var epub2 = await client.GetAsync($"/api/documents/{doc.Id}/export/epub?version=2.0.1");
        epub2.StatusCode.Should().Be(HttpStatusCode.OK, "piece 2 writes EPUB 2.0.1");
        epub2.Headers.GetValues("X-Lilia-Epub-Version").Single().Should().Be("epub-2.0.1");
        var stranger = on.CreateClient();
        stranger.DefaultRequestHeaders.Add("X-Test-UserId", $"stranger-{Guid.NewGuid():N}");
        (await stranger.GetAsync($"/api/documents/{doc.Id}/export/epub")).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);
    }

    /// <summary>
    /// The big-book timeout (3 Dec 2026): an export not ready within <c>EpubExport:WaitSeconds</c> answers 202 with
    /// Retry-After instead of holding the request past Cloudflare's 100 s; the same URL asked again gives the book once
    /// it is made, and the job is gone after (a third ask starts a new one).
    /// </summary>
    [Fact]
    public async Task A_book_not_ready_in_time_is_answered_202_and_the_same_url_gives_it_when_ready()
    {
        var owner = $"epubv2-job-{Guid.NewGuid():N}";
        await SeedUserAsync(owner);
        var doc = await SeedDocumentAsync(owner, "A Long Book");
        await SeedBlockAsync(doc.Id, "heading", """{"text":"Hello","level":1}""", 0);
        await SeedBlockAsync(doc.Id, "paragraph", """{"text":"With $x^2$."}""", 1);

        await using var on = Fixture.Factory.WithWebHostBuilder(b => b
            .UseSetting("Features:EpubExportV2", "true").UseSetting("EpubExport:WaitSeconds", "0"));
        using var client = on.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", owner);
        var url = $"/api/documents/{doc.Id}/export/epub?version=3.4&check=false";

        var first = await client.GetAsync(url);
        first.StatusCode.Should().Be(HttpStatusCode.Accepted, "with no wait allowed the first answer is 'still preparing'");
        first.Headers.RetryAfter!.Delta.Should().Be(TimeSpan.FromSeconds(Lilia.Api.Features.EpubExport.Services.EpubV2ExportJobs.RetryAfterSeconds));
        (await first.Content.ReadAsStringAsync()).Should().Contain("\"status\":\"preparing\"");

        HttpResponseMessage ready = first;
        for (var i = 0; i < 100 && ready.StatusCode == HttpStatusCode.Accepted; i++)
        {
            await Task.Delay(200);
            ready = await client.GetAsync(url);
        }
        ready.StatusCode.Should().Be(HttpStatusCode.OK, "the same URL gives the book once the job is done");
        ready.Content.Headers.ContentType!.MediaType.Should().Be("application/epub+zip");
        ready.Headers.GetValues("X-Lilia-Epub-Check").Single().Should().Be("not-run");
        EpubV2Fixtures.Entry(await ready.Content.ReadAsByteArrayAsync(), "EPUB/ch001.xhtml").Should().Contain("<math");

        (await client.GetAsync(url)).StatusCode.Should().Be(HttpStatusCode.Accepted, "a book is handed out once: asking again starts a new export");
    }

    // ── Data-driven: the catalog decides ──

    [Fact]
    public async Task Every_row_names_a_registered_writer_and_every_writer_is_used_by_a_row()
    {
        var catalog = await CatalogAsync();
        var keys = catalog.BlockMappings.Where(b => b.Disposition == "render").Select(b => b.TemplateKey!).ToHashSet();
        keys.Except(EpubV2BlockWriters.ByTemplate.Keys).Should().BeEmpty("a rendered row names a writer the exporter has");
        EpubV2BlockWriters.ByTemplate.Keys.Except(keys).Should().BeEmpty("a writer no row uses is dead code");

        var inlineKeys = catalog.Inlines.Values.Select(i => i.TemplateKey).ToHashSet();
        inlineKeys.Should().BeSubsetOf(new[] { "inline-mark", "inline-math", "link", "citation", "cross-reference", "noteref" },
            "the inline writer handles each of these");
        foreach (var t in BlockTypes.All) catalog.Mapping(t, "").Should().NotBeNull($"{t} needs a row");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("3.3")]
    [InlineData("3.0")]
    [InlineData("2.0.1")]
    public async Task Every_construct_the_exporter_writes_exists_and_is_supported_in_the_target(string version)
    {
        var catalog = await CatalogAsync();
        foreach (var source in new[] { Academic(), new InMemoryEpubSource(EpubV2Fixtures.Doc(), EpubV2Fixtures.EveryBlockType()) })
        {
            var (epub, result) = await ExportAsync(catalog, source, version);
            var slug = "epub-" + version;
            var problems = new List<string>();

            // What the exporter recorded writing…
            foreach (var (kind, name) in result.Constructs)
                if (catalog.Find(kind, name) is not { } c || catalog.Status(c.Id, slug) != "supported")
                    problems.Add($"recorded {kind} {name}: {(catalog.Find(kind, name) is { } cc ? catalog.Status(cc.Id, slug) ?? "absent" : "not in the catalog")}");

            // …and what is actually in the files.
            var skeleton = new HashSet<string> { "html", "head", "body", "title", "meta", "link" };
            foreach (var (file, xml) in EpubV2Fixtures.Xhtml(epub))
                foreach (var el in xml.Descendants())
                {
                    if (el.Name.Namespace == Xhtml && !skeleton.Contains(el.Name.LocalName) && Status(catalog, "xhtml-element", el.Name.LocalName, slug) != "supported")
                        problems.Add($"{file}: element {el.Name.LocalName} is {Status(catalog, "xhtml-element", el.Name.LocalName, slug) ?? "absent"}");
                    if (el.Name.Namespace == MathMl && el.Name.LocalName == "math" && Status(catalog, "xhtml-element", "math", slug) != "supported")
                        problems.Add($"{file}: MathML in {slug}");
                    foreach (var type in ((string?)el.Attribute(Ops + "type") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        if (Status(catalog, "structural-semantic", type, slug) != "supported") problems.Add($"{file}: epub:type {type}");
                    foreach (var role in ((string?)el.Attribute("role") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        if (Status(catalog, "aria-role", role, slug) != "supported") problems.Add($"{file}: role {role}");
                }
            problems.Distinct().Should().BeEmpty($"the {slug} file writes only what the catalog allows there");
        }
    }

    private static string? Status(EpubV2Catalog catalog, string kind, string name, string slug) =>
        catalog.Find(kind, name) is { } c ? catalog.Status(c.Id, slug) : null;

    [Fact]
    public async Task A_changed_mapping_is_a_data_change()
    {
        var catalog = await CatalogAsync();
        var source = () => new InMemoryEpubSource(EpubV2Fixtures.Doc(), new List<(string, string)> { ("paragraph", """{"text":"Some **bold** text."}""") });
        EpubV2Fixtures.Entry((await ExportAsync(catalog, source())).Epub, "EPUB/ch001.xhtml").Should().Contain("<strong>bold</strong>");

        // The same rows, with bold pointed at <b> and paragraphs given a class: no code changed.
        await using var db = CreateDbContext();
        var constructs = await db.EpubConstructs.AsNoTracking().ToListAsync();
        var b = constructs.Single(c => c.Kind == "xhtml-element" && c.Name == "b");
        var inlines = await db.EpubInlineMappings.AsNoTracking().ToListAsync();
        inlines.Single(i => i.MarkKey == "bold").ElementId = b.Id;
        var blocks = await db.EpubBlockMappings.AsNoTracking().ToListAsync();
        blocks.Single(m => m.BlockType == "paragraph" && m.Variant == "").CssClass = "para";
        var changed = new EpubV2Catalog(await db.EpubSpecVersions.AsNoTracking().ToListAsync(), constructs,
            await db.EpubConstructSupport.AsNoTracking().ToListAsync(), blocks, inlines, await db.EpubMetadataRules.AsNoTracking().ToListAsync());

        changed.Version.Should().NotBe(catalog.Version, "the catalog version keys the fragment cache");
        EpubV2Fixtures.Entry((await ExportAsync(changed, source())).Epub, "EPUB/ch001.xhtml")
            .Should().Contain("<p class=\"para\">Some <b>bold</b> text.</p>");
    }

    [Fact]
    public async Task Each_target_writes_what_its_version_has()
    {
        var catalog = await CatalogAsync();
        var (e34, _) = await ExportAsync(catalog, Academic(), "3.4");
        var (e30, _) = await ExportAsync(catalog, Academic(), "3.0");
        var opf34 = EpubV2Fixtures.Entry(e34, "EPUB/package.opf");
        var opf30 = EpubV2Fixtures.Entry(e30, "EPUB/package.opf");

        opf34.Should().Contain("version=\"3.0\"", "a 3.4 book still says 3.0").And.Contain("schema:accessModeSufficient").And.NotContain("toc.ncx",
            "the NCX is outdated in 3.4");
        opf30.Should().Contain("toc.ncx", "EPUB 3.0 readers may still want the NCX").And.NotContain("schema:accessMode",
            "the catalog has no accessibility metadata for 3.0");
        EpubV2Fixtures.Entry(e34, "EPUB/ch002.xhtml").Should().Contain("role=\"doc-chapter\"");
        EpubV2Fixtures.Entry(e30, "EPUB/ch002.xhtml").Should().NotContain("role=\"doc-", "DPUB-ARIA roles are from 3.3").And.Contain("epub:type=\"chapter\"");
        var ncx = EpubV2Fixtures.Entry(e30, "EPUB/toc.ncx");
        ncx.Should().Contain(Regex.Match(opf30, "<dc:identifier id=\"pub-id\">([^<]+)<").Groups[1].Value, "NCX-001: the NCX names the book's own identifier");
    }

    // ── What the book holds ──

    [Fact]
    public async Task The_academic_sample_comes_out_with_its_structure_marks_maths_notes_and_references()
    {
        var catalog = await CatalogAsync();
        var (epub, result) = await ExportAsync(catalog, Academic());
        foreach (var w in result.Warnings) _out.WriteLine("warning: " + w);
        var files = EpubV2Fixtures.Xhtml(epub);
        var all = string.Concat(files.Keys.OrderBy(k => k).Select(k => EpubV2Fixtures.Entry(epub, k)));
        var opf = EpubV2Fixtures.Entry(epub, "EPUB/package.opf");
        var nav = EpubV2Fixtures.Entry(epub, "EPUB/nav.xhtml");

        // Metadata, per the catalog's rules.
        opf.Should().Contain("<dc:title>A Study of Exported Books</dc:title>").And.Contain("<dc:language>en</dc:language>")
            .And.Contain("<dc:creator id=\"creator-1\">Ada Lovelace</dc:creator>").And.Contain("<dc:creator id=\"creator-2\">Alan Turing</dc:creator>")
            .And.Contain("<dc:date>2026-12-03</dc:date>").And.Contain("property=\"dcterms:modified\"")
            .And.Contain(EpubV2Exporter.Identifier(EpubV2Fixtures.Doc().Id)).And.Contain("<meta property=\"schema:accessibilityFeature\">MathML</meta>")
            .And.Contain("<meta property=\"schema:accessibilityHazard\">none</meta>").And.NotContain("dcterms:conformsTo");
        EpubV2Exporter.Identifier(EpubV2Fixtures.Doc().Id).Should().Be(EpubV2Exporter.Identifier(EpubV2Fixtures.Doc().Id), "stable across exports");

        // Chapters split at the top level: title page, contents (the nav, in the reading order), chapters.
        files.Keys.Should().Contain(new[] { "EPUB/ch001.xhtml", "EPUB/ch002.xhtml", "EPUB/ch003.xhtml", "EPUB/nav.xhtml" });
        opf.Should().MatchRegex("<itemref idref=\"ch001\"/>\\s*<itemref idref=\"nav\"/>\\s*<itemref idref=\"ch002\"/>");
        EpubV2Fixtures.Entry(epub, "EPUB/ch001.xhtml").Should().Contain("epub:type=\"titlepage\"").And.Contain("epub:type=\"abstract\"");

        // Inline marks through the inline rows.
        all.Should().Contain("<strong>bold</strong>").And.Contain("<em>italic</em>").And.Contain("<u>underline</u>").And.Contain("<s>strike</s>")
            .And.Contain("<code translate=\"no\">code</code>").And.Contain("<mark>marked</mark>").And.Contain("<sup>2</sup>").And.Contain("<sub>2</sub>")
            .And.Contain("href=\"https://example.org/a?b=1&amp;c=2\">Example</a>")
            .And.Contain("Prices like $5 and $10 stay text").And.Contain("&lt;angle&gt; &amp; ampersand");
        all.Should().NotContain("**").And.NotContain("\\href").And.NotContain("@cite").And.NotContain("\\footnote");

        // Maths as MathML, the LaTeX kept as alttext; a formula KaTeX refuses stays as text, with a warning.
        all.Should().Contain("<math xmlns=\"http://www.w3.org/1998/Math/MathML\" alttext=\"\\alpha^2 + \\beta^2 = \\gamma^2\"");
        all.Should().Contain("display=\"block\"").And.Contain("<mi>ℝ</mi>", "a styled letter is the Unicode letter (4 Dec 2026)");
        result.Warnings.Should().Contain(w => w.Contains("\\badmacro"));
        opf.Should().MatchRegex("id=\"ch002\" href=\"ch002.xhtml\" media-type=\"application/xhtml\\+xml\" properties=\"mathml\"");

        // References, citations and notes link.
        all.Should().Contain("href=\"ch003.xhtml#eq-energy\">(1)</a>", "\\eqref links to the equation with its compiled number")
            .And.Contain("Equation\u00A0(1)").And.Contain("href=\"ch003.xhtml#fig-plot\">1</a>");
        all.Should().MatchRegex("<a href=\"ch005.xhtml#bib-knuth84\" role=\"doc-biblioref\">1</a>");
        all.Should().Contain("epub:type=\"noteref\"").And.Contain("<aside class=\"footnote\" id=\"b4-fn1\" epub:type=\"footnote\" role=\"doc-footnote\">");
        all.Should().Contain("epub:type=\"bibliography\"").And.Contain("<li id=\"bib-lamport94\">").And.NotContain("biblioentry",
                "epub:type biblioentry is deprecated in 3.3/3.4 (the catalog, piece 2): the entry is a list item")
            .And.NotContain("Never cited").And.Contain("https://doi.org/10.5555/123");

        // Tables, figures, theorems, verse, code.
        all.Should().Contain("<th scope=\"col\">Name</th>").And.Contain("<caption>").And.Contain("<td colspan=\"2\">a</td>")
            .And.Contain("<figcaption class=\"caption\"><span class=\"caption-label\">Figure 1</span>")
            .And.Contain("<img src=\"images/img001.png\" alt=\"A blue rectangle\"/>")
            .And.Contain("alt=\"No alt text, the caption describes it\"")
            .And.Contain("<strong>Theorem 1</strong> (<span class=\"theorem-note\">Main</span>).").And.Contain("<em>Proof</em>.").And.Contain("∎")
            .And.Contain("Line one<br/>Line two").And.Contain("class=\"language-c\"");
        result.Warnings.Should().Contain(w => w.Contains("remote images are never fetched"));

        // Navigation from the headings, nested; landmarks; the page list from the compiled pages of the labelled headings.
        nav.Should().Contain("<a href=\"ch002.xhtml#sec-intro\">1 Introduction</a>").And.Contain("2.1 The Equations")
            .And.Contain("epub:type=\"landmarks\"").And.Contain("epub:type=\"page-list\"").And.Contain("href=\"ch003.xhtml#page-3\"");

        // Dropped and unsupported blocks: nothing, never an empty paragraph.
        all.Should().NotContain("<p></p>");
    }

    [Fact]
    public async Task An_arabic_document_reads_right_to_left()
    {
        var catalog = await CatalogAsync();
        var (epub, _) = await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc("كتاب", language: "auto"), EpubV2Fixtures.Arabic()));
        EpubV2Fixtures.Entry(epub, "EPUB/package.opf").Should().Contain("<dc:language>ar</dc:language>").And.Contain("page-progression-direction=\"rtl\"");
        EpubV2Fixtures.Entry(epub, "EPUB/ch001.xhtml").Should().Contain("lang=\"ar\"").And.Contain("dir=\"rtl\"");
    }

    [Theory]
    // The accessible-maths audit (12 Dec 2026): a Persian book was labelled Arabic (lang="ar"), its setting saved as "auto".
    [InlineData("auto")]
    [InlineData("fa")]
    public async Task A_persian_document_is_labelled_persian_and_reads_right_to_left(string language)
    {
        var catalog = await CatalogAsync();
        var (epub, _) = await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc("کتاب", language: language), EpubV2Fixtures.Persian()));
        EpubV2Fixtures.Entry(epub, "EPUB/package.opf").Should().Contain("<dc:language>fa</dc:language>").And.Contain("xml:lang=\"fa\"")
            .And.Contain("page-progression-direction=\"rtl\"").And.NotContain("<dc:language>ar</dc:language>");
        EpubV2Fixtures.Entry(epub, "EPUB/ch001.xhtml").Should().Contain("lang=\"fa\"").And.Contain("dir=\"rtl\"");
        var all = string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.OrderBy(k => k).Select(k => EpubV2Fixtures.Entry(epub, k)));
        all.Should().NotContain("lang=\"ar\"").And.Contain("<math", "the maths stays MathML");
    }

    [Fact]
    public async Task One_broken_block_never_sinks_the_book()
    {
        var catalog = await CatalogAsync();
        var blocks = new List<(string, string)>
        {
            ("list", """{"items":[{"text":"nested","children":[{"text":"deep"}]}],"ordered":"true"}"""),
            ("table", """{"rows":"not an array","caption":"odd"}"""),
            ("inv-note", """{"text":"An invoice note"}"""),
            ("weird-type", """{"text":"?"}"""),
            ("heading", """{"text":"Level as text","level":"2"}"""),
        };
        var (epub, result) = await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc(), blocks));
        var page = EpubV2Fixtures.Entry(epub, "EPUB/ch001.xhtml");
        page.Should().Contain("<li>nested<ul><li>deep</li></ul></li>").And.Contain("<h2").And.Contain("lilia-unsupported");
        result.Warnings.Should().Contain(w => w.StartsWith("inv-note")).And.Contain(w => w.StartsWith("weird-type"));
    }

    // ── Block by block: the fragment cache ──

    [Fact]
    public async Task A_re_export_reuses_every_fragment_and_an_edit_rewrites_only_its_block()
    {
        var catalog = await CatalogAsync();
        var cache = new EpubV2MemoryFragmentCache();
        var blocks = EpubV2Fixtures.Academic();
        var first = await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc(labelNumbers: EpubV2Fixtures.LabelNumbersJson), blocks, EpubV2Fixtures.Entries()), cache: cache);
        var again = await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc(labelNumbers: EpubV2Fixtures.LabelNumbersJson), blocks, EpubV2Fixtures.Entries()), cache: cache);

        again.Result.FragmentsWritten.Should().Be(0);
        again.Result.FragmentsFromCache.Should().Be(first.Result.FragmentsWritten + first.Result.FragmentsFromCache);
        // Same blocks, same book (but for the modification time).
        string Body(byte[] e) => string.Concat(EpubV2Fixtures.Xhtml(e).OrderBy(x => x.Key).Select(x => x.Value.ToString()));
        Body(again.Epub).Should().Be(Body(first.Epub));

        var edited = blocks.ToList();
        edited[4] = ("paragraph", """{"text":"An edited paragraph that cites @cite{knuth84}."}""");
        var third = await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc(labelNumbers: EpubV2Fixtures.LabelNumbersJson), edited, EpubV2Fixtures.Entries()), cache: cache);
        third.Result.FragmentsWritten.Should().Be(1);
        EpubV2Fixtures.Entry(third.Epub, "EPUB/ch002.xhtml").Should().Contain("An edited paragraph");

        // Another target is another fragment.
        (await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc(), blocks), "3.3", cache)).Result.FragmentsFromCache.Should().Be(0);
    }

    /// <summary>
    /// The owner's 2,000-block test: time and memory per block stay about the same as the document grows. Measured, so
    /// it runs nightly (Category=Nightly, as ci-local.sh's other measures); the result is in the PR.
    /// </summary>
    [Fact]
    [Trait("Category", "Nightly")]
    public async Task Time_and_memory_grow_about_linearly_up_to_2000_blocks()
    {
        var catalog = await CatalogAsync();
        await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc(), EpubV2Fixtures.Large(200)));   // warm-up (KaTeX, JIT)
        var rows = new List<(int Blocks, double Ms, long Bytes, double MsCached)>();
        foreach (var n in new[] { 500, 1000, 2000 })
        {
            var blocks = EpubV2Fixtures.Large(n);
            var cache = new EpubV2MemoryFragmentCache();
            GC.Collect();
            var before = GC.GetTotalAllocatedBytes(precise: true);
            var sw = Stopwatch.StartNew();
            var (epub, result) = await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc(), blocks), cache: cache);
            sw.Stop();
            var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
            var cached = Stopwatch.StartNew();
            await ExportAsync(catalog, new InMemoryEpubSource(EpubV2Fixtures.Doc(), blocks), cache: cache);
            cached.Stop();
            result.Blocks.Should().Be(n);
            rows.Add((n, sw.Elapsed.TotalMilliseconds, allocated, cached.Elapsed.TotalMilliseconds));
            _out.WriteLine($"{n} blocks: {sw.Elapsed.TotalMilliseconds:F0} ms cold, {cached.Elapsed.TotalMilliseconds:F0} ms from cache, " +
                           $"{allocated / 1024 / 1024} MB allocated, {epub.Length / 1024} KB file, {result.Files} files");
        }
        var perBlock = rows.Select(r => r.Ms / r.Blocks).ToList();
        var bytesPerBlock = rows.Select(r => (double)r.Bytes / r.Blocks).ToList();
        (perBlock[2] / perBlock[0]).Should().BeLessThan(2.5, "time per block at 2,000 blocks stays close to time per block at 500");
        (bytesPerBlock[2] / bytesPerBlock[0]).Should().BeLessThan(2.0, "memory per block stays about the same");
    }
}
