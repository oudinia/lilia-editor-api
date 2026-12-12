using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Engines;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// Hassan's retest (12 Dec 2026), without a database: drawn pictures and table headers unreadable in a dark reading
/// theme, a French book's "References" heading, a book without <c>dc:date</c>, and <c>dc:creator</c> holding the
/// affiliation ("A. Researcher Department of Physics").
/// </summary>
public class EpubV2DarkThemesUnitTests
{
    private static string Rule(string selector)
    {
        var m = Regex.Match(EpubV2Exporter.Css, @"(?m)^\s*" + Regex.Escape(selector) + @"\s*\{(?<body>[^}]*)\}");
        m.Success.Should().BeTrue($"the stylesheet has a rule for {selector}");
        return m.Groups["body"].Value;
    }

    [Fact]
    public void A_drawn_picture_sits_on_white_paper()
    {
        Rule("img.drawn").Should().MatchRegex(@"background:\s*#fff\b");
    }

    [Fact]
    public void Every_rule_with_a_background_sets_its_text_colour()
    {
        Rule("th").Should().MatchRegex(@"background:\s*#eee").And.MatchRegex(@"(?<!-)color:\s*#000");
        Rule("pre").Should().MatchRegex(@"(?<!-)color:\s*#000");
        foreach (Match m in Regex.Matches(EpubV2Exporter.Css, @"(?<sel>[^{}\n]+)\{(?<body>[^}]*background[^}]*)\}"))
        {
            var sel = m.Groups["sel"].Value.Trim();
            if (sel == "img.drawn") continue; // a picture: no text to colour
            m.Groups["body"].Value.Should().MatchRegex(@"(?<!-)color:", $"{sel} sets a background, so a dark theme's light text would sit on it");
        }
    }

    [Fact]
    public void A_drawn_SVG_gets_a_white_rect_of_its_view_box_as_first_child()
    {
        var svg = "<?xml version=\"1.0\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"20pt\" height=\"10pt\" viewBox=\"-72 -70.5 20 10\"><path d=\"M0 0L1 1\"/></svg>";
        var white = EpubV2SvgPaper.White(svg);
        var root = XDocument.Parse(white).Root!;
        var first = root.Elements().First();
        first.Name.LocalName.Should().Be("rect");
        ((string?)first.Attribute("fill")).Should().Be("#fff");
        ((string?)first.Attribute("x")).Should().Be("-72");
        ((string?)first.Attribute("y")).Should().Be("-70.5");
        ((string?)first.Attribute("width")).Should().Be("20");
        ((string?)first.Attribute("height")).Should().Be("10");
        root.Elements().Skip(1).First().Name.LocalName.Should().Be("path");
        EpubV2SvgPaper.White(white).Should().Be(white, "a picture gets one paper, not two");
    }

    [Fact]
    public void An_SVG_without_a_view_box_gets_paper_over_its_whole_size_and_anything_else_is_left()
    {
        EpubV2SvgPaper.White("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"5\" height=\"5\"><g/></svg>")
            .Should().Contain("<rect class=\"lilia-paper\" width=\"100%\" height=\"100%\" fill=\"#fff\"/><g/>");
        EpubV2SvgPaper.White("<svg xmlns=\"http://www.w3.org/2000/svg\"/>").Should().NotContain("rect");
        EpubV2SvgPaper.White("not a picture").Should().Be("not a picture");
    }

    [Theory]
    [InlineData("References", "fr", "Références")]
    [InlineData("", "fr", "Références")]
    [InlineData("References", "es", "Referencias")]
    [InlineData("References", "ar", "المراجع")]
    [InlineData("References", "en", "References")]
    [InlineData("Bibliography", "fr", "Références")]
    [InlineData("Références", "en", "References")]
    [InlineData("Works Cited", "fr", "Works Cited")]
    public void The_references_heading_is_in_the_document_language(string title, string language, string heading) =>
        EpubV2BlockWriters.BibliographyTitle(title, DocumentLanguage.Names(DocumentLanguage.Specs[language])).Should().Be(heading);

    [Theory]
    [InlineData(@"A. Researcher\\Department of Physics", "A. Researcher")]
    [InlineData(@"A. Researcher \\ Department of Physics \\ University of Somewhere", "A. Researcher")]
    [InlineData(@"A. Researcher\\[2pt]Department of Physics", "A. Researcher")]
    [InlineData("A. Researcher\nDepartment of Physics", "A. Researcher")]
    [InlineData(@"Ada Lovelace\thanks{Supported by the {Analytical} Society.}", "Ada Lovelace")]
    [InlineData(@"Ada Lovelace\inst{1}", "Ada Lovelace")]
    [InlineData(@"Ada Lovelace$^{1}$", "Ada Lovelace")]
    [InlineData(@"Ada Lovelace\newline Department of Mathematics", "Ada Lovelace")]
    [InlineData("Ada Lovelace", "Ada Lovelace")]
    public void An_authors_name_is_their_first_line_without_notes(string author, string name) =>
        EpubV2Exporter.AuthorName(author).Should().Be(name);

    private static readonly DateTime Today = new(2026, 12, 12, 23, 30, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData("2026-12-03", "en", "2026-12-03")]
    [InlineData("3 December 2026", "en", "2026-12-03")]
    [InlineData("3 décembre 2026", "fr", "2026-12-03")]
    [InlineData("December 2026", "en", "2026-12")]
    [InlineData("2026", "en", "2026")]
    [InlineData("Winter 2026", "en", "2026")]
    [InlineData("", "en", "2026-12-12")]
    [InlineData(null, "fr", "2026-12-12")]
    [InlineData(@"\today", "en", "2026-12-12")]
    [InlineData("someday", "en", "2026-12-12")]
    public void The_publication_date_is_the_documents_else_today(string? text, string language, string date) =>
        EpubV2Exporter.PublicationDate(text, language, Today).Should().Be(date);
}

/// <summary>Hassan's retest (12 Dec 2026) through the whole export (the catalog from the database), EPUB 3 and 2.</summary>
public class EpubV2DarkThemesTests : IntegrationTestBase
{
    public EpubV2DarkThemesTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static List<(string, string)> Sample(object? date = null) => EpubV2Fixtures.PrismFrench(date);

    private async Task<byte[]> ExportAsync(string version, List<(string, string)> blocks)
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        var source = new InMemoryEpubSource(EpubV2Fixtures.Doc("Diffusion de la chaleur", "fr"), blocks, EpubV2Fixtures.Entries());
        var (epub, _) = await EpubV2ExportTests.ExportAsync(catalog, source, version, pictures: new FakeEpubPictures());
        return epub;
    }

    private static string Pages(byte[] epub) =>
        string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.Where(k => !k.EndsWith("nav.xhtml")).OrderBy(k => k).Select(k => EpubV2Fixtures.Entry(epub, k)));

    private static XElement Metadata(byte[] epub) =>
        XDocument.Parse(EpubV2Fixtures.Entry(epub, "EPUB/package.opf")).Descendants().First(e => e.Name.LocalName == "metadata");

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_French_books_references_heading_is_French(string version)
    {
        var pages = Pages(await ExportAsync(version, Sample()));
        pages.Should().MatchRegex(@"<h2[^>]*>Références</h2>").And.NotMatch("*>References</h2>*");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task The_package_always_has_a_date(string version)
    {
        var date = Metadata(await ExportAsync(version, Sample())).Elements().Where(e => e.Name.LocalName == "date").Select(e => e.Value).ToList();
        date.Should().ContainSingle().Which.Should().MatchRegex(@"^\d{4}(-\d{2}(-\d{2})?)?$");
    }

    [Fact]
    public async Task The_title_pages_date_is_the_books_date()
    {
        var date = Metadata(await ExportAsync("3.4", Sample("2026-12-03"))).Elements().Single(e => e.Name.LocalName == "date").Value;
        date.Should().Be("2026-12-03");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task The_creators_are_names_without_affiliation(string version)
    {
        var creators = Metadata(await ExportAsync(version, Sample())).Elements().Where(e => e.Name.LocalName == "creator").Select(e => e.Value).ToList();
        creators.Should().Equal("A. Researcher", "B. Autre");
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_drawn_picture_is_on_white_paper_in_the_stylesheet_and_its_SVG(string version)
    {
        var epub = await ExportAsync(version, Sample());
        var pages = Pages(epub);
        var img = Regex.Match(pages, @"<img [^>]*class=""drawn""[^>]*/>").Value;
        img.Should().Contain("alt=\"Une droite en diagonale\"", "the alt text is unchanged");
        var href = Regex.Match(img, @"src=""(?<h>[^""]+)""").Groups["h"].Value;
        var svg = XDocument.Parse(EpubV2Fixtures.Entry(epub, "EPUB/" + href)).Root!;
        var paper = svg.Elements().First();
        paper.Name.LocalName.Should().Be("rect");
        ((string?)paper.Attribute("fill")).Should().Be("#fff");
        Regex.Replace(EpubV2Fixtures.Entry(epub, "EPUB/lilia.css"), @"\s+", " ").Should().Contain("img.drawn { background: #fff;")
            .And.Contain("th { background: #eee; color: #000; }");
    }
}
