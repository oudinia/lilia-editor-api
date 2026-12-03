using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities.Epub;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>A picture renderer that draws nothing: it records what it was asked for and answers a small SVG or PNG.</summary>
public sealed class FakeEpubPictures : IEpubV2PictureRenderer
{
    public const string Svg = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"20pt\" height=\"10pt\" viewBox=\"0 0 20 10\"><rect width=\"20\" height=\"10\"/></svg>\n";
    public List<(string Tex, bool Png)> Formulas { get; } = new();
    public List<string> Sources { get; } = new();
    public bool Busy { get; set; }

    public Task<EpubV2PictureResult> MathAsync(string tex, bool display, IReadOnlyDictionary<string, string> macros, bool png, CancellationToken ct = default)
    {
        lock (Formulas) Formulas.Add((tex, png));
        if (Busy) return Task.FromResult(EpubV2PictureResult.Failed("busy", transient: true));
        var data = png ? Convert.FromBase64String(EpubV2Fixtures.Png().Split(',')[1]) : Encoding.UTF8.GetBytes(Svg.Replace("20pt", $"{20 + Formulas.Count}pt"));
        return Task.FromResult(new EpubV2PictureResult(new EpubV2Picture(data, png ? "image/png" : "image/svg+xml", 1.2)));
    }

    /// <summary>How many times the export asked for several formulas at once, and how many in all.</summary>
    public List<int> Batches { get; } = new();

    public async Task<IReadOnlyList<EpubV2PictureResult>> MathManyAsync(IReadOnlyList<(string Tex, bool Display)> formulas,
        IReadOnlyDictionary<string, string> macros, bool png, CancellationToken ct = default)
    {
        lock (Batches) Batches.Add(formulas.Count);
        var results = new List<EpubV2PictureResult>();
        foreach (var (tex, display) in formulas) results.Add(await MathAsync(tex, display, macros, png, ct));
        return results;
    }

    public Task<EpubV2PictureResult> LatexAsync(EpubV2SourceDocument doc, string source, CancellationToken ct = default)
    {
        lock (Sources) Sources.Add(source);
        if (Busy) return Task.FromResult(EpubV2PictureResult.Failed("busy", transient: true));
        return Task.FromResult(new EpubV2PictureResult(new EpubV2Picture(Encoding.UTF8.GetBytes(Svg.Replace("10pt", $"{10 + Sources.Count}pt")), "image/svg+xml")));
    }
}

/// <summary>
/// The EPUB v2 export, piece 2 (3 Dec 2026): pictures for maths KaTeX can't write, TikZ and raw LaTeX; table notes,
/// group headers and row groups; sub-figures; the EPUB 2.0.1 build; the catalog's fixes; findings that make the
/// exporter avoid a construct; the check gate's placement of findings and its refusal without its tools. Everything
/// here runs without TeX or the checkers (a fake picture renderer); <see cref="EpubV2ValidationTests"/> runs the real
/// ones.
/// </summary>
public class EpubV2Piece2Tests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public EpubV2Piece2Tests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private async Task<EpubV2Catalog> CatalogAsync()
    {
        await using var db = CreateDbContext();
        return await EpubV2CatalogProvider.LoadAsync(db);
    }

    private static InMemoryEpubSource Pictures() => new(EpubV2Fixtures.Doc("Pictures and Tables"), EpubV2Fixtures.PicturesAndTables());

    private static string All(byte[] epub) =>
        string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.OrderBy(k => k).Select(k => EpubV2Fixtures.Entry(epub, k)));

    // ── Maths: the picture fallback ──

    [Fact]
    public async Task A_formula_KaTeX_refuses_is_a_picture_with_its_LaTeX_as_alt_text()
    {
        var pictures = new FakeEpubPictures();
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), Pictures(), "3.4", pictures: pictures);
        var all = All(epub);

        pictures.Formulas.Should().ContainSingle(f => f.Tex == @"\badmacro{x}" && !f.Png, "only the formula KaTeX can't write is drawn, as SVG in EPUB 3");
        all.Should().Contain("alt=\"\\badmacro{x}\" class=\"math-image\"").And.MatchRegex("<img src=\"images/img\\d+\\.svg\"");
        all.Should().Contain("<math", "the others are MathML");
        result.Warnings.Should().NotContain(w => w.Contains("badmacro"), "a drawn formula is not a stub");
        EpubV2Fixtures.Entry(epub, "EPUB/package.opf").Should().MatchRegex("media-type=\"image/svg\\+xml\"");
        result.Pictures.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task A_picture_that_fails_for_a_passing_reason_is_tried_again_on_the_next_export()
    {
        var catalog = await CatalogAsync();
        var cache = new EpubV2MemoryFragmentCache();
        var busy = new FakeEpubPictures { Busy = true };
        var first = await EpubV2ExportTests.ExportAsync(catalog, Pictures(), "3.4", cache, pictures: busy);
        first.Result.Warnings.Should().Contain(w => w.Contains("badmacro"), "no picture: the LaTeX stays as text, with a warning");

        var ok = new FakeEpubPictures();
        var second = await EpubV2ExportTests.ExportAsync(catalog, Pictures(), "3.4", cache, pictures: ok);
        ok.Formulas.Should().Contain(f => f.Tex == @"\badmacro{x}", "the fragment with the failed picture wasn't cached");
        second.Result.FragmentsFromCache.Should().BeGreaterThan(0, "every other block was");
    }

    /// <summary>
    /// The big-book timeout (3 Dec 2026): the formulas KaTeX refuses are gathered across the book by the pre-pass and
    /// asked for together, once, not one compile per formula as the blocks are written; each formula once, even when it
    /// appears twice.
    /// </summary>
    [Fact]
    public async Task The_formulas_KaTeX_refuses_are_drawn_together_once_for_the_whole_book()
    {
        var pictures = new FakeEpubPictures();
        var blocks = new List<(string, string)> { ("heading", """{"text":"Pictures","level":1}""") };
        for (var i = 0; i < 40; i++)
            blocks.Add(("paragraph", JsonSerializer.Serialize(new { text = $"Text {i} with $x^{i}$ and $\\badmacro{{{i % 10}}}$." })));
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), new InMemoryEpubSource(EpubV2Fixtures.Doc("Many"), blocks), "3.4", pictures: pictures);

        pictures.Batches.Should().Equal(new[] { 10 }, "one request for the ten distinct formulas of forty paragraphs");
        pictures.Formulas.Should().HaveCount(10);
        result.Pictures.Should().Be(40, "each paragraph shows its picture");
        result.Warnings.Should().NotContain(w => w.Contains("badmacro"));
        All(epub).Should().NotContain("gathered for drawing");
        result.Timings.Keys.Should().Contain(new[] { "outline", "prepass", "write", "package", "maths", "formulas", "pictures" });
        result.FragmentsWritten.Should().Be(41, "the pre-pass counts every block once");
    }

    /// <summary>
    /// Lilia's renderer draws a batch in one compile; a compile that fails (one formula LaTeX refuses too) is split in two
    /// until the bad formula is alone, which takes the single route and keeps its reason; the others are still drawn.
    /// </summary>
    [Fact]
    public async Task A_batch_with_one_formula_LaTeX_refuses_still_draws_the_others()
    {
        var tag = Guid.NewGuid().ToString("N")[..8];
        var latex = new Moq.Mock<Lilia.Api.Services.ILaTeXRenderService>();
        var batches = new List<int>();
        latex.Setup(l => l.RenderFormulasToSvgAsync(Moq.It.IsAny<IReadOnlyList<string>>(), Moq.It.IsAny<string?>()))
            .Returns((IReadOnlyList<string> f, string? _) =>
            {
                batches.Add(f.Count);
                if (f.Any(x => x.Contains("bad"))) throw new InvalidOperationException("LaTeX compilation failed");
                return Task.FromResult(f.Select(_ => "<svg xmlns=\"http://www.w3.org/2000/svg\" height='14pt'/>").ToArray());
            });
        latex.Setup(l => l.RenderToSvgAsync(Moq.It.IsAny<string>(), Moq.It.IsAny<bool>()))
            .Returns((string tex, bool _) => tex.Contains("bad")
                ? Task.FromException<string>(new InvalidOperationException("LaTeX compilation failed"))
                : Task.FromResult("<svg xmlns=\"http://www.w3.org/2000/svg\" height='14pt'/>"));
        var renderer = new EpubV2LatexPictures(latex.Object, new Moq.Mock<Lilia.Api.Services.ITikzFigureService>().Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<EpubV2LatexPictures>.Instance);
        var formulas = Enumerable.Range(0, 8).Select(i => (Tex: i == 5 ? $@"\bad{tag}" : $@"x_{{{i}}}^{tag.Length}{tag}", Display: i % 2 == 0)).ToList();

        var results = await renderer.MathManyAsync(formulas, new Dictionary<string, string>(), png: false);

        results.Where((r, i) => i != 5).Should().OnlyContain(r => r.Picture != null && r.Picture.HeightEm == 1.0);
        results[5].Picture.Should().BeNull();
        results[5].Error.Should().Be("the formula did not compile with LaTeX either");
        batches.First().Should().Be(8, "all in one compile first");
        batches.Count.Should().BeLessThan(8, "split in halves, not one compile per formula");
    }

    // ── TikZ and raw LaTeX ──

    [Fact]
    public async Task TikZ_figures_and_raw_LaTeX_are_drawn_with_their_caption_and_alt_text()
    {
        var pictures = new FakeEpubPictures();
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), Pictures(), "3.4", pictures: pictures);
        var all = All(epub);

        pictures.Sources.Should().Contain(s => s.Contains(@"\draw (0,0) -- (1,1);"), "the TikZ figure's own source");
        var embed = pictures.Sources.Single(s => s.Contains("circle"));
        embed.Should().NotContain(@"\begin{figure}").And.NotContain(@"\caption").And.NotContain(@"\label", "a float can't stand alone: its wrapper is taken off");
        all.Should().Contain("alt=\"A diagonal line\" class=\"drawn\"").And.Contain("<span class=\"caption-label\">Figure 1</span>");
        all.Should().MatchRegex("<figure id=\"b\\d+\" class=\"embed\">").And.Contain("alt=\"A circle\" class=\"drawn\"").And.Contain("<figcaption class=\"caption\">A circle</figcaption>");
        all.Should().Contain("[typst code: not available in the EPUB edition]");
        result.Warnings.Should().Contain(w => w.Contains("typst embed"));
    }

    [Fact]
    public async Task Without_a_picture_renderer_a_TikZ_figure_is_a_visible_placeholder()
    {
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), Pictures(), "3.4");
        All(epub).Should().Contain("[A diagonal line]");
        result.Warnings.Should().Contain(w => w.Contains("TikZ figure could not be drawn"));
    }

    // ── Tables and sub-figures, through the rows' slots ──

    [Fact]
    public async Task Table_notes_group_headers_row_groups_and_sub_figures_come_out_as_the_slots_say()
    {
        var (epub, _) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), Pictures(), "3.4", pictures: new FakeEpubPictures());
        var all = All(epub);

        all.Should().Contain("<tr class=\"group-head\"><td></td><th colspan=\"2\" scope=\"colgroup\">Range</th></tr>");
        all.Should().MatchRegex("<th scope=\"col\">Min<sup class=\"tnote\"><a href=\"#b\\d+-tn-a\">a</a></sup></th>");
        all.Should().MatchRegex("<div class=\"table-notes\"><p id=\"b\\d+-tn-a\" class=\"table-note\"><sup>a</sup> Measured at noon.</p><p id=\"b\\d+-tn-b\" class=\"table-note\"><sup>b</sup> Estimated.</p></div>");
        Regex.Matches(all, "<tbody>").Count.Should().Be(2, "row group 2 starts a second body");

        all.Should().MatchRegex("<figure id=\"b\\d+-sub2\" class=\"subfigure\"><img src=\"images/img\\d+\\.png\" alt=\"The right one\"/><figcaption class=\"subcaption\">\\(b\\) Right</figcaption></figure>");
        all.Should().MatchRegex("<a href=\"ch\\d+\\.xhtml#b\\d+-sub2\">2b</a>", "a sub-figure's label links to it, numbered after its figure");
    }

    // ── The catalog's fixes ──

    [Fact]
    public async Task A_page_break_writes_nothing_and_the_bibliography_entries_are_plain_list_items_in_3_3_and_3_4()
    {
        var catalog = await CatalogAsync();
        var source = () => new InMemoryEpubSource(EpubV2Fixtures.Doc(), new List<(string, string)>
        {
            ("paragraph", """{"text":"Before @cite{knuth84}."}"""), ("pageBreak", "{}"), ("paragraph", """{"text":"After."}"""), ("bibliography", "{}"),
        }, EpubV2Fixtures.Entries());
        foreach (var v in new[] { "3.4", "3.3" })
            All((await EpubV2ExportTests.ExportAsync(catalog, source(), v)).Epub).Should().NotContain("pagebreak").And.NotContain("biblioentry").And.Contain("<li id=\"bib-knuth84\">");
        All((await EpubV2ExportTests.ExportAsync(catalog, source(), "3.0")).Epub).Should().Contain("epub:type=\"biblioentry\"", "EPUB 3.0 had it");
    }

    [Fact]
    public async Task A_construct_a_finding_marks_avoid_is_no_longer_written_for_that_version()
    {
        await using var db = CreateDbContext();
        var chapter = await db.EpubConstructs.AsNoTracking().SingleAsync(c => c.Kind == "structural-semantic" && c.Name == "chapter");
        var catalog = await CatalogAsync();
        var avoided = new EpubV2Catalog(await db.EpubSpecVersions.AsNoTracking().ToListAsync(), await db.EpubConstructs.AsNoTracking().ToListAsync(),
            await db.EpubConstructSupport.AsNoTracking().ToListAsync(), await db.EpubBlockMappings.AsNoTracking().ToListAsync(),
            await db.EpubInlineMappings.AsNoTracking().ToListAsync(), await db.EpubMetadataRules.AsNoTracking().ToListAsync(),
            new[] { new EpubConstructFinding { ConstructId = chapter.Id, VersionSlug = "epub-3.4", Status = "avoid" } });

        avoided.Version.Should().NotBe(catalog.Version, "cached fragments written with the construct aren't served again");
        var source = () => new InMemoryEpubSource(EpubV2Fixtures.Doc(), new List<(string, string)> { ("heading", """{"text":"One","level":1}""") });
        EpubV2Fixtures.Entry((await EpubV2ExportTests.ExportAsync(catalog, source(), "3.4")).Epub, "EPUB/ch001.xhtml").Should().Contain("epub:type=\"chapter\"");
        EpubV2Fixtures.Entry((await EpubV2ExportTests.ExportAsync(avoided, source(), "3.4")).Epub, "EPUB/ch001.xhtml").Should().NotContain("epub:type=\"chapter\"");
        EpubV2Fixtures.Entry((await EpubV2ExportTests.ExportAsync(avoided, source(), "3.3")).Epub, "EPUB/ch001.xhtml").Should().Contain("epub:type=\"chapter\"", "only for 3.4");
    }

    // ── EPUB 2.0.1 ──

    [Fact]
    public async Task EPUB_2_is_an_OPF_2_package_with_an_NCX_and_XHTML_1_1_pages_and_maths_as_text_or_pictures()
    {
        var pictures = new FakeEpubPictures();
        var source = new InMemoryEpubSource(EpubV2Fixtures.Doc(labelNumbers: EpubV2Fixtures.LabelNumbersJson), EpubV2Fixtures.Academic(), EpubV2Fixtures.Entries());
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), source, "2.0.1", pictures: pictures);
        foreach (var w in result.Warnings) _out.WriteLine("warning: " + w);
        var opf = EpubV2Fixtures.Entry(epub, "EPUB/package.opf");
        var all = All(epub);

        opf.Should().Contain("version=\"2.0\"").And.Contain("<dc:identifier id=\"pub-id\" opf:scheme=\"uuid\">").And.Contain("<dc:creator opf:role=\"aut\">Ada Lovelace</dc:creator>")
            .And.Contain("opf:event=\"modification\"").And.Contain("<spine toc=\"ncx\">").And.Contain("<guide>").And.Contain("type=\"text\"")
            .And.NotContain("properties=").And.NotContain("schema:").And.NotContain("dcterms:modified").And.NotContain("nav.xhtml");
        EpubV2Fixtures.Xhtml(epub).Keys.Should().NotContain("EPUB/nav.xhtml");
        EpubV2Fixtures.Entry(epub, "EPUB/toc.ncx").Should().Contain(EpubV2Exporter.Identifier(EpubV2Fixtures.Doc().Id));

        all.Should().Contain("<!DOCTYPE html PUBLIC \"-//W3C//DTD XHTML 1.1//EN\"").And.Contain("http-equiv=\"Content-Type\"");
        all.Should().NotContain("epub:type").And.NotContain("role=\"").And.NotContain("<math").And.NotContain("<section")
            .And.NotContain("<figure").And.NotContain("<aside").And.NotContain(" lang=\"").And.NotContain("aria-").And.NotContain(" start=\"")
            .And.NotContain("<mark").And.NotContain("<u>").And.NotContain("<s>");
        all.Should().Contain("xml:lang=\"en\"").And.Contain("<span class=\"underline\">underline</span>").And.Contain("<del>strike</del>");

        // Maths: simple formulas as text, the others as PNG pictures (the catalog's EPUB 2 form of math).
        all.Should().Contain("<span class=\"math\"><i>α</i><sup>2</sup> + <i>β</i><sup>2</sup> = <i>γ</i><sup>2</sup></span>");
        pictures.Formulas.Should().OnlyContain(f => f.Png).And.Contain(f => f.Tex.Contains(@"\frac{a}{b}")).And.NotContain(f => f.Tex.Contains(@"\alpha^2"));
        all.Should().MatchRegex("<img src=\"images/img\\d+\\.png\" alt=\"\\\\frac\\{a\\}\\{b\\}\" class=\"math-image\" style=\"height:1.2em;vertical-align:middle\"/>");
    }

    // ── The gate ──

    [Fact]
    public async Task A_finding_is_placed_on_its_block_and_the_construct_it_names()
    {
        var target = EpubV2Target.Resolve(await CatalogAsync(), "2.0.1", out _)!;
        var id = Guid.NewGuid();
        var result = new EpubV2ExportResult("epub-2.0.1", 3, 1, 0, 3, Array.Empty<string>(), new[] { ("nav-type", "ncx") })
        {
            Spans = new[]
            {
                new EpubV2BlockSpan("ch001.xhtml", 10, 12, 0, Guid.NewGuid(), "paragraph", "", new[] { ("xhtml-element", "p") }, Array.Empty<string>()),
                new EpubV2BlockSpan("ch001.xhtml", 13, 20, 1, id, "figure", "", new[] { ("xhtml-element", "figure"), ("xhtml-element", "img") }, new[] { "fig-plot" }),
            },
        };
        var f = EpubV2Gate.Place("epubcheck", "error", "RSC-005", "Error while parsing file: element \"figure\" not allowed here", "EPUB/ch001.xhtml", 15, null, result, target);
        (f.Block, f.BlockId, f.BlockType, f.Construct, f.Blocks).Should().Be((1, id, "figure", "xhtml-element figure", true));

        var ace = EpubV2Gate.Place("ace", "serious", "image-alt", "Images must have alternate text", "EPUB/ch001.xhtml", null, "fig-plot", result, target);
        (ace.Block, ace.Blocks).Should().Be((1, true));
        EpubV2Gate.Place("epubcheck", "warning", "OPF-999", "Something about the package", "EPUB/package.opf", 3, null, result, target)
            .Should().Match<EpubV2Finding>(x => x.Block == null && !x.Blocks);
    }

    [Fact]
    public async Task Asked_for_a_check_without_the_checkers_the_file_is_not_offered_and_the_answer_says_why()
    {
        var owner = $"epubv2-check-{Guid.NewGuid():N}";
        await SeedUserAsync(owner);
        var doc = await SeedDocumentAsync(owner, "Checked Book");
        await SeedBlockAsync(doc.Id, "paragraph", """{"text":"Hello."}""", 0);
        await using var on = Fixture.Factory.WithWebHostBuilder(b => b
            .UseSetting("Features:EpubExportV2", "true")
            .UseSetting("EpubExport:JavaPath", "/nonexistent/java")
            .UseSetting("EpubExport:AcePath", "/nonexistent/ace"));
        using var client = on.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", owner);

        var response = await client.GetAsync($"/api/documents/{doc.Id}/export/epub?check=true");
        response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable, "never a file presented as checked when it wasn't");
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("error").GetString().Should().Be("epub_check_unavailable");
        body.GetProperty("message").GetString().Should().Contain("Java").And.Contain("not found");

        (await client.GetAsync($"/api/documents/{doc.Id}/export/epub")).Headers.GetValues("X-Lilia-Epub-Check").Single().Should().Be("not-run");
    }
}
