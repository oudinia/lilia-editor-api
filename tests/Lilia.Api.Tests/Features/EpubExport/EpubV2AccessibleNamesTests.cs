using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// The writer never writes a link or a column header without a name (3 Dec 2026, the tester's known-bad document): a
/// link whose text is empty or spaces (<c>\href{…}{ }</c>) shows its address, and an empty header cell is a plain cell,
/// each with a warning naming the block. EPUB 3.4 refused the link at the check (Ace "link-name"); EPUB 2.0.1, which Ace
/// doesn't check, let it through. The real checkers run on the same cases in <see cref="EpubV2ValidationTests"/>.
/// </summary>
public class EpubV2AccessibleNamesTests : IntegrationTestBase
{
    public EpubV2AccessibleNamesTests(TestDatabaseFixture fixture) : base(fixture) { }

    private async Task<EpubV2Catalog> CatalogAsync()
    {
        await using var db = CreateDbContext();
        return await EpubV2CatalogProvider.LoadAsync(db);
    }

    private async Task<(string Page, EpubV2ExportResult Result)> ExportAsync(string version, params (string Type, string Json)[] blocks)
    {
        var source = new InMemoryEpubSource(EpubV2Fixtures.Doc("Known bad cases"), blocks.ToList());
        var (epub, result) = await EpubV2ExportTests.ExportAsync(await CatalogAsync(), source, version);
        var page = string.Concat(EpubV2Fixtures.Xhtml(epub).Keys.Where(k => !k.EndsWith("nav.xhtml")).OrderBy(k => k).Select(k => EpubV2Fixtures.Entry(epub, k)));
        return (page, result);
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_link_with_only_a_space_shows_its_address_and_warns(string version)
    {
        var (page, result) = await ExportAsync(version,
            ("paragraph", """{"text":"Case 2, a link with no text: \\href{https://example.com/data}{ } (should block)."}"""));

        page.Should().MatchRegex(@"<a href=""https://example.com/data""[^>]*>https://example.com/data</a>");
        page.Should().NotMatchRegex(@"<a [^>]*>\s*</a>", "no link is written without text");
        result.Warnings.Should().ContainSingle(w => w.StartsWith("paragraph: a link without text") && w.Contains("https://example.com/data"));
    }

    [Theory]
    [InlineData("3.4", """\\href{https://example.com/a}{}""")]
    [InlineData("3.4", """\\href{https://example.com/a}{\\textbf{~}}""")]
    [InlineData("3.4", """\\href{https://example.com/a}{\\label{x}}""")]
    [InlineData("2.0.1", """\\href{https://example.com/a}{ \\\\ }""")]
    public async Task A_link_whose_text_is_only_markup_shows_its_address(string version, string link)
    {
        var (page, result) = await ExportAsync(version, ("paragraph", $$"""{"text":"See {{link}} here."}"""));
        page.Should().MatchRegex(@"<a href=""https://example.com/a""[^>]*>https://example.com/a</a>");
        result.Warnings.Should().Contain(w => w.Contains("a link without text"));
    }

    [Fact]
    public async Task A_link_with_words_is_unchanged_and_not_warned()
    {
        var (page, result) = await ExportAsync("3.4", ("paragraph", """{"text":"See \\href{https://example.com/a}{the data} and \\url{https://example.com/b}."}"""));
        page.Should().MatchRegex(@"<a href=""https://example.com/a""[^>]*>the data</a>").And.MatchRegex(@"<a href=""https://example.com/b""[^>]*>https://example.com/b</a>");
        result.Warnings.Should().BeEmpty();
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task A_header_row_of_empty_cells_is_not_a_header_and_warns(string version)
    {
        var (page, result) = await ExportAsync(version,
            ("table", """{"rows": [["a", "b"], ["c", "d"]], "caption": "Empty headers", "headers": ["", ""]}"""));

        page.Should().NotContain("<th").And.NotContain("<thead");
        Regex.Replace(page, @"\s+", "").Should().Contain("<tr><td>a</td><td>b</td></tr><tr><td>c</td><td>d</td></tr>",
            "the rows are data, as the editor and the PDF show them: the first row isn't promoted to headers");
        result.Warnings.Should().ContainSingle(w => w.StartsWith("table \"Empty headers\": the header row is empty"));
    }

    [Theory]
    [InlineData("3.4")]
    [InlineData("2.0.1")]
    public async Task An_empty_corner_header_is_a_plain_cell_and_warns(string version)
    {
        var (page, result) = await ExportAsync(version,
            ("table", """{"headers": ["", "2024", " "], "rows": [["Paris", "1", "2"]], "caption": "Visits"}"""));

        Regex.Replace(page, @"\s+", " ").Should().Contain("<thead><tr><td></td><th scope=\"col\">2024</th><td> </td></tr></thead>");
        page.Should().NotMatchRegex(@"<th[^>]*>\s*</th>", "no header cell is written empty");
        result.Warnings.Should().ContainSingle(w => w.StartsWith("table \"Visits\": columns 1, 3 have no header"));
    }

    [Fact]
    public async Task A_first_row_read_as_the_header_that_is_empty_is_a_data_row()
    {
        var (page, result) = await ExportAsync("3.4", ("table", """{"rows": [["", ""], ["c", "d"]]}"""));
        page.Should().NotContain("<th").And.NotContain("<thead");
        result.Warnings.Should().ContainSingle(w => w.StartsWith("table: the first row, read as the header, is empty"));
    }

    [Fact]
    public async Task A_table_with_named_columns_is_unchanged_and_not_warned()
    {
        var (page, result) = await ExportAsync("3.4", ("table", """{"headers": ["Name", "Value"], "rows": [["", "1"]]}"""));
        page.Should().Contain("<th scope=\"col\">Name</th>").And.Contain("<th scope=\"col\">Value</th>").And.Contain("<td></td>",
            "an empty data cell stays a data cell");
        result.Warnings.Should().BeEmpty();
    }
}

/// <summary>The text written for a link without any: its address, shortened past 60 characters.</summary>
public class EpubV2LinkLabelTests
{
    [Theory]
    [InlineData("https://example.com/data", "https://example.com/data")]
    [InlineData("mailto:someone@example.com", "someone@example.com")]
    [InlineData("https://data.example.org/datasets/2026/very-long-name?format=csv&download=true&token=abcdef", "data.example.org/datasets/2026/very-long-name…")]
    [InlineData("https://data.example.org/datasets/2026/a-really-very-long-dataset-name-that-goes-on", "data.example.org/datasets/2026/a-really-very-long-dataset-n…")]
    [InlineData("https://data.example.org/datasets/2026/abcdefghij-klmnopqrst-uvwxy", "data.example.org/datasets/2026/abcdefghij-klmnopqrst-uvwxy")]
    public void The_label_is_the_address_shortened_for_reading(string url, string label)
    {
        var shown = EpubV2InlineWriter.LinkLabel(url, new Uri(url));
        shown.Should().Be(label);
        shown.Length.Should().BeLessThanOrEqualTo(60);
    }
}
