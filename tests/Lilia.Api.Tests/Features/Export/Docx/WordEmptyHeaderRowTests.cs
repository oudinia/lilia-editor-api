using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.Export.Docx;

/// <summary>
/// A table whose header row is all empty (headers: ["", ""]). The PDF and the EPUB drop that row and read every row as
/// data since API #749 (3 Dec 2026); Word dropped it and promoted the first row of data to the header (4 Dec 2026). Now
/// Word drops it the same way. A header with some empty cells stays a header, and a table with no headers array at all
/// still reads its first row as the header, as the PDF does.
/// </summary>
public class WordEmptyHeaderRowTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    private static DocumentExportService Service() => new(null!, null!, null!, null!, null!, null!, null!, NullLogger<DocumentExportService>.Instance);

    private static ExportBlock Convert(object content)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(content));
        return Service().ConvertTableBlock(json.RootElement.Clone());
    }

    /// <summary>The table's rows in Word, each with whether it is a header row (w:tblHeader) and its text.</summary>
    private static async Task<List<(bool Header, string Text)>> WordRows(object content)
    {
        var bytes = await new DocxExportService().ExportAsync(new ExportDocument { Title = "T", Blocks = [Convert(content)] });
        using var zip = new ZipArchive(new MemoryStream(bytes));
        using var s = zip.GetEntry("word/document.xml")!.Open();
        return XDocument.Load(s).Descendants(W + "tr")
            .Select(tr => (tr.Descendants(W + "tblHeader").Any(),
                string.Join("|", tr.Elements(W + "tc").Select(tc => string.Concat(tc.Descendants(W + "t").Select(t => t.Value))))))
            .ToList();
    }

    [Fact]
    public async Task An_all_empty_header_row_is_dropped_and_every_row_is_data()
    {
        var rows = await WordRows(new { headers = new[] { "", "" }, rows = new[] { new[] { "a", "b" }, new[] { "c", "d" } } });

        rows.Should().Equal((false, "a|b"), (false, "c|d"));
    }

    [Fact]
    public async Task An_all_empty_header_row_of_cell_objects_is_dropped_too()
    {
        var rows = await WordRows(new { headers = new object[] { new { content = " " }, new { text = "" } }, rows = new[] { new[] { "a", "b" } } });

        rows.Should().Equal((false, "a|b"));
    }

    [Fact]
    public async Task A_header_with_some_empty_cells_stays_a_header()
    {
        var rows = await WordRows(new { headers = new[] { "", "2024" }, rows = new[] { new[] { "Paris", "1" } } });

        rows.Should().Equal((true, "|2024"), (false, "Paris|1"));
    }

    [Fact]
    public async Task A_table_without_a_headers_array_still_reads_its_first_row_as_the_header()
    {
        var rows = await WordRows(new { rows = new[] { new[] { "H1", "H2" }, new[] { "a", "b" } } });

        rows.Should().Equal((true, "H1|H2"), (false, "a|b"));
    }
}
