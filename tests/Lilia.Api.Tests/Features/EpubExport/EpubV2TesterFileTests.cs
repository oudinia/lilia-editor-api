using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Lilia.Api.Tests.Features.Compilation;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The tester's file of 3 Dec 2026, exported to EPUB: the figure of two TikZ sub-figures is a drawn picture, not the
/// placeholder "[Two shapes as sub-figures.]", and the table note reads "20 °C" (a thin space that never breaks before
/// the degree sign, none between it and the C), not "20 ° C".
/// </summary>
public class EpubV2TesterFileTests : IntegrationTestBase
{
    public EpubV2TesterFileTests(TestDatabaseFixture fixture) : base(fixture) { }

    private async Task<EpubV2Catalog> CatalogAsync()
    {
        await using var db = CreateDbContext();
        return await EpubV2CatalogProvider.LoadAsync(db);
    }

    private static async Task<InMemoryEpubSource> TesterSourceAsync()
    {
        var doc = await TikzFigureTests.ImportAsync(SubfiguresAndUnitsTesterFileTests.TesterFile);
        var source = new EpubV2SourceDocument(doc.Id, "EPUB constructs test", "en", doc.CustomPreamble, null, null, false, DateTime.UtcNow)
        {
            OwnerId = doc.OwnerId,
            LatexPackages = doc.LatexPackages,
        };
        return new InMemoryEpubSource(source, doc.Blocks.OrderBy(b => b.SortOrder)
            .Select(b => (b.Type, JsonSerializer.Serialize(b.Content.RootElement))).ToList());
    }

    private static string All(byte[] epub) =>
        string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.OrderBy(k => k).Select(k => EpubV2Fixtures.Entry(epub, k)));

    [Fact]
    public async Task The_table_note_reads_20_degrees_C_without_a_stray_space()
    {
        var (epub, _) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), await TesterSourceAsync(), "3.4", pictures: new FakeEpubPictures());
        var all = All(epub);
        all.Should().Contain("Measured at 20 °C.").And.NotContain("° C");
        all.Should().Contain("Error (%)");
    }

    [Trait("Category", "RequiresTeX")]
    [Fact]
    public async Task The_sub_figures_are_drawn_by_the_TikZ_compile_not_a_placeholder()
    {
        var pictures = new EpubV2LatexPictures(new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance), TikzFigureTests.Service(),
            NullLogger<EpubV2LatexPictures>.Instance);
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), await TesterSourceAsync(), "3.4", pictures: pictures);
        var all = All(epub);

        all.Should().NotContain("[Two shapes as sub-figures.]");
        result.Warnings.Should().NotContain(w => w.Contains("could not be drawn"), string.Join("; ", result.Warnings));
        all.Should().MatchRegex("<img src=\"images/img\\d+\\.svg\"[^>]*class=\"drawn\"");
    }
}

/// <summary>An Ace finding's CFI read as a line of its content document, so the gate places it on a block (3 Dec 2026).</summary>
public class EpubV2GateCfiTests
{
    private const string Xhtml = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<html xmlns=\"http://www.w3.org/1999/xhtml\">\n<head><title>T</title></head>\n<body>\n"
        + "<section><h1 id=\"b0\">Links</h1>\n<p>First <a href=\"https://example.com/\"> </a> here.</p>\n<p>Second <a href=\"https://example.org/\"> </a>.</p>\n</section></body>\n</html>";

    [Theory]
    [InlineData("/4/2/4/2", 6)]
    [InlineData("/4/2/6/2", 7)]
    [InlineData("epubcfi(/6/4!/4/2/6/2/1:3)", 7)]
    [InlineData("/4/2/2", 5)]
    [InlineData("/4/2/40", null)]
    public void A_CFI_is_the_line_of_the_element_it_points_at(string cfi, int? line) =>
        EpubV2Gate.CfiLine(Xhtml, cfi).Should().Be(line);
}
