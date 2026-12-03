using System.Text.Json;
using FluentAssertions;
using Lilia.Core.Entities;
using Lilia.Engines;
using Microsoft.Extensions.Logging;
using Moq;

namespace Lilia.Api.Tests.Engines.Latex;

/// <summary>
/// A table whose header row is all empty (headers: ["", ""]) printed in the PDF as a blank row between two rules
/// (3 Dec 2026, the tester's table: <c>\liliaHeadRow \liliaTableHead{\textbf{}} &amp; …</c>). The row is dropped, with
/// its rule; the top rule stays and the rows are all data. A header with some empty cells stays as it was.
/// </summary>
public class EmptyHeaderRowTests
{
    private static Block Table(object content) => new()
    {
        Id = Guid.NewGuid(), DocumentId = Guid.NewGuid(), Type = "table", SortOrder = 1,
        Content = JsonDocument.Parse(JsonSerializer.Serialize(content)),
    };

    private static string Latex(object content) =>
        new RenderService(null!, new Mock<ILogger<RenderService>>().Object).RenderBlockToLatex(Table(content)).Replace("\r\n", "\n");

    [Fact]
    public void An_all_empty_header_row_is_dropped_with_its_rule_and_the_rows_are_data()
    {
        var tex = Latex(new { rows = new[] { new[] { "a", "b" }, new[] { "c", "d" } }, caption = "Empty headers", headers = new[] { "", "" } });
        tex.Should().NotContain(@"\liliaTableHead{").And.NotContain(@"\liliaHeadRow ").And.NotContain(@"\midrule");
        tex.Should().Contain("\\toprule\na & b \\\\\nc & d \\\\\n\\bottomrule", "the top rule stays; no row is promoted to a header");
    }

    [Fact]
    public void An_all_empty_header_row_of_cell_objects_is_dropped_too()
    {
        var tex = Latex(new { headers = new object[] { new { content = " " }, new { text = "" } }, rows = new[] { new[] { "a", "b" } } });
        tex.Should().NotContain(@"\liliaTableHead{").And.NotContain(@"\midrule").And.Contain("\\toprule\na & b \\\\");
    }

    [Fact]
    public void A_header_with_some_empty_cells_stays()
    {
        var tex = Latex(new { headers = new[] { "", "2024" }, rows = new[] { new[] { "Paris", "1" } } });
        tex.Should().Contain(@"\liliaTableHead{\textbf{2024}}").And.Contain(@"\midrule");
    }

    [Fact]
    public void An_empty_header_that_carries_a_column_unit_stays()
    {
        var tex = Latex(new { headers = new[] { "", "" }, columnUnit = new[] { "m", "" }, rows = new[] { new[] { "1.5", "x" }, new[] { "2.5", "y" } } });
        tex.Should().Contain(@"\liliaHeadRow").And.Contain(@"\midrule");
    }

    [Fact]
    public void A_table_without_a_headers_array_still_reads_its_first_row_as_the_header()
    {
        var tex = Latex(new { rows = new[] { new[] { "H1", "H2" }, new[] { "a", "b" } } });
        tex.Should().Contain("H1 & H2 \\\\\n\\midrule");
    }
}
