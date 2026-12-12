using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Engines;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The tester's science EPUB (12 Dec 2026): a reference's <c>\newblock</c> read "newblock", <c>\emph{The {\TeX}book}</c>
/// "emphThe TeXbook" and <c>{\"U}ber</c> "\"Uber". The inline reader the references now go through, without a database.
/// </summary>
public class EpubV2BibliographyTextTests
{
    private const string Nbsp = " ";

    private static readonly EpubV2InlineParser Inline = new(new EpubV2Catalog([], [], [], [], [], []));

    private static string Text(string latex) =>
        string.Concat(Inline.Parse(latex).Select(n => n switch
        {
            EpubV2InlineText t => t.Text,
            EpubV2InlineMark m => "<" + m.MarkKey + ">" + string.Concat(m.Children.Select(c => c is EpubV2InlineText ct ? ct.Text : "?")) + "</" + m.MarkKey + ">",
            _ => "?",
        }));

    [Theory]
    [InlineData(@"A.~Einstein. \newblock Title. \newblock Publisher, 1905.", "A." + Nbsp + "Einstein. Title. Publisher, 1905.")]
    [InlineData(@"Knuth.\newblock Title.", "Knuth. Title.")]
    [InlineData(@"D.~E. Knuth. \newblock \emph{The {\TeX}book}. \newblock Addison-Wesley, 1984.",
        "D." + Nbsp + "E. Knuth. <italic>The TeXbook</italic>. Addison-Wesley, 1984.")]
    [InlineData(@"\textit{Classical Mechanics}, volume~1", "<italic>Classical Mechanics</italic>, volume" + Nbsp + "1")]
    [InlineData(@"17(6):132--148, 1905.", "17(6):132–148, 1905.")]
    public void A_reference_reads_as_the_PDF_prints_it(string latex, string text) =>
        Text(latex).Should().Be(text);

    [Theory]
    [InlineData(@"{\""U}ber", "Über")]
    [InlineData(@"\""{U}ber", "Über")]
    [InlineData(@"\""Uber", "Über")]
    [InlineData(@"Fej{\'e}r", "Fejér")]
    [InlineData(@"Erd\H{o}s", "Erdős")]
    [InlineData(@"Gar\c{c}on", "Garçon")]
    [InlineData(@"\v{S}koda", "Škoda")]
    [InlineData(@"na\""{\i}ve", "naïve")]
    [InlineData(@"\^{}", "^")]
    [InlineData(@"Stra\ss e", "Straße")]
    [InlineData(@"{\o}re and \ae ther", "øre and æther")]
    [InlineData(@"Espa\~na", "España")]
    [InlineData(@"{\c c} and {\u g}", "ç and ğ")]
    [InlineData(@"Caf\'e, \`a la carte, na\""ive", "Café, à la carte, naïve")]
    public void Accents_and_letter_commands_are_letters(string latex, string text) =>
        Text(latex).Should().Be(text);

    [Theory]
    [InlineData(@"\vec{v} stays a command's text", "v stays a command's text")]
    [InlineData(@"\b{bold words}", "bold words")]
    public void A_longer_command_or_argument_is_not_an_accent(string latex, string text) =>
        Text(latex).Should().Be(text);

    [Theory]
    [InlineData(null, null, "plain")]
    [InlineData("article", null, "plain")]
    [InlineData("IEEEtran", null, "IEEEtran")]
    public void The_style_is_the_one_the_PDF_writes(string? cls, string? profile, string style) =>
        EpubV2Exporter.BibliographyStyle(new EpubV2SourceDocument(Guid.NewGuid(), "T", "en", null, null, null, false, DateTime.UtcNow)
        {
            LatexDocumentClass = cls, PublisherProfile = profile,
        }).Should().Be(style);
}

/// <summary>
/// The tester's four documents (12 Dec 2026), through the whole export (the catalog from the database): the Contents page
/// and the references hide their list numbers, the references read as the PDF prints them and in its order.
/// </summary>
public class EpubV2BibliographyContentsTests : IntegrationTestBase
{
    public EpubV2BibliographyContentsTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static string J(object o) => JsonSerializer.Serialize(o);

    private async Task<(byte[] Epub, EpubV2ExportResult Result)> ExportAsync(string version, List<(string, string)> blocks,
        List<BibliographyEntry>? entries = null, string? cls = null)
    {
        await using var db = CreateDbContext();
        var catalog = await EpubV2CatalogProvider.LoadAsync(db);
        var doc = EpubV2Fixtures.Doc("Damped oscillations") with { LatexDocumentClass = cls };
        return await EpubV2ExportTests.ExportAsync(catalog, new InMemoryEpubSource(doc, blocks, entries), version);
    }

    private static string Pages(byte[] epub) =>
        string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.Where(k => !k.EndsWith("nav.xhtml")).OrderBy(k => k).Select(k => EpubV2Fixtures.Entry(epub, k)));

    private static List<string> References(string pages) =>
        Regex.Matches(pages, @"<li id=""bib-(?<k>[^""]+)""[^>]*><span class=""ref-number"">\[(?<n>\d+)\]</span>")
            .Select(m => $"{m.Groups["n"].Value}:{m.Groups["k"].Value}").ToList();

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task The_references_read_as_the_PDF_prints_them(string version)
    {
        var (epub, result) = await ExportAsync(version, EpubV2Fixtures.Science());
        var pages = Pages(epub);

        pages.Should().NotContain("newblock").And.NotContain("emph").And.NotContain("\"Uber").And.NotContain("{").And.NotContain("\\");
        pages.Should().Contain("<em>The TeXbook</em>").And.Contain("<em>Classical Mechanics</em>")
            .And.Contain("<em>Mechanics</em>, volume 1 of <em>Course of Theoretical Physics</em>")
            .And.Contain("A. Einstein. Über einen").And.Contain("17(6):132–148, 1905.");
        result.Warnings.Should().NotContain(w => w.Contains("bibliography"));
    }

    /// <summary>
    /// The PDF writes these \bibitem lines to references.bib and BibTeX's plain style sorts them by author, year and title:
    /// they have none, so they tie and print as first cited (checked on the test copy's PDF of the tester's document:
    /// [1] Goldstein, [2] Feynman, [3] Einstein, [4] Landau, [5] Knuth). The book numbers them the same, in the text too.
    /// </summary>
    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task Text_references_are_numbered_as_the_PDF_numbers_them(string version)
    {
        var (epub, _) = await ExportAsync(version, EpubV2Fixtures.Science());
        var pages = Pages(epub);

        References(pages).Should().Equal("1:goldstein2002", "2:feynman1963", "3:einstein1905", "4:landau1976", "5:knuth1984");
        var plain = Regex.Replace(pages, "<[^>]+>", "");
        plain.Should().Contain("Mechanics [1] and Feynman's lectures [2].").And.Contain("Radiation [3, 4]; computing [5].");
    }

    [Theory]
    [InlineData(null, "1:knuth84", "2:lamport94")]           // plain: by author
    [InlineData("IEEEtran", "1:lamport94", "2:knuth84")]     // IEEEtran keeps citation order, as in the PDF
    public async Task The_order_follows_the_style_the_PDF_uses(string? cls, string first, string second)
    {
        var blocks = new List<(string, string)>
        {
            ("paragraph", J(new { text = @"First Lamport~\cite{lamport94}, then Knuth~\cite{knuth84}." })),
            ("bibliography", J(new { })),
        };
        var (epub, _) = await ExportAsync("3.4", blocks, EpubV2Fixtures.Entries(), cls);
        var pages = Pages(epub);

        References(pages).Should().Equal(first, second);
        pages.Should().Contain("The TeXbook", "{\\TeX} in a BibTeX title reads TeX");
        var lamport = first == "1:lamport94" ? "1" : "2";
        Regex.Replace(pages, "<[^>]+>", "").Should().Contain($"First Lamport [{lamport}]");
    }

    [Fact]
    public async Task The_contents_and_the_references_hide_their_list_numbers()
    {
        var (epub, _) = await ExportAsync("3.4", EpubV2Fixtures.Science());
        var css = EpubV2Fixtures.Entry(epub, "EPUB/lilia.css");
        var nav = EpubV2Fixtures.Entry(epub, "EPUB/nav.xhtml");

        // The nav stays valid EPUB 3: a nav with epub:type toc whose first list is an ol.
        nav.Should().MatchRegex(@"<nav id=""toc"" epub:type=""toc""[^>]*>\s*<h1>Contents</h1>\s*<ol>");
        nav.Should().Contain(">1 Introduction</a>").And.Contain(">1.1 Scope</a>");
        Regex.Replace(css, @"\s+", " ").Should().Contain("#toc ol, ol.references, ul.references { list-style: none;")
            .And.Contain("#toc ol ol { padding-left: 1.5em; }");
        Pages(epub).Should().Contain("<ol class=\"references\">");
        css.Should().NotMatchRegex(@"\bth\b[^{}]*\{[^}]*white-space:\s*nowrap", "header cells may wrap: nowrap would widen tables past a phone's screen");
    }

    [Fact]
    public async Task EPUB_2_has_no_visible_contents_list_and_its_NCX_labels_carry_one_number()
    {
        var (epub, _) = await ExportAsync("2.0.1", EpubV2Fixtures.Science());
        EpubV2Fixtures.Xhtml(epub).Keys.Should().NotContain("EPUB/nav.xhtml");
        Pages(epub).Should().NotContain("id=\"toc\"");
        var ncx = XDocument.Parse(EpubV2Fixtures.Entry(epub, "EPUB/toc.ncx"));
        var labels = ncx.Descendants().Where(e => e.Name.LocalName == "navLabel").Select(e => e.Value.Trim()).ToList();
        labels.Should().Contain("1 Introduction").And.Contain("1.1 Scope");
        labels.Should().NotContain(l => Regex.IsMatch(l, @"^\d+\.\s+\d"));
        EpubV2Fixtures.Entry(epub, "EPUB/lilia.css").Should().Contain("list-style: none");
    }
}
