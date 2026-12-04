using System.IO.Compression;
using System.Text.Json;
using System.Xml.Linq;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Validation;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Import.Converters;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.Export.Docx;

/// <summary>
/// Inline maths in a title ("A note on $abc$ triples", the amsart note of 3 Dec 2026). The LaTeX export keeps it as
/// maths since API #751; Word printed the dollar signs (4 Dec 2026). It is now a Word equation in the title, by the rule
/// #751 uses (<see cref="Lilia.Engines.TitleMaths"/>): a price, "$5" or "\$5", stays text.
/// </summary>
public class WordTitleMathsTests
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace M = "http://schemas.openxmlformats.org/officeDocument/2006/math";

    private static ExportBlock Title(string title)
    {
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(new { title }));
        return new DocumentExportService(null!, null!, null!, null!, null!, null!, null!, NullLogger<DocumentExportService>.Instance)
            .ConvertTitleBlock(json.RootElement.Clone());
    }

    private static async Task<byte[]> Docx(string title) =>
        await new DocxExportService(new LatexToOmmlConverter()).ExportAsync(new ExportDocument { Title = "T", Blocks = [Title(title)] });

    /// <summary>The title paragraph (style Title).</summary>
    private static XElement TitleParagraph(byte[] docx)
    {
        using var zip = new ZipArchive(new MemoryStream(docx));
        using var s = zip.GetEntry("word/document.xml")!.Open();
        return XDocument.Load(s).Descendants(W + "p")
            .Single(p => p.Descendants(W + "pStyle").Any(st => (string?)st.Attribute(W + "val") == "Title"));
    }

    private static string Text(XElement p) => string.Concat(p.Descendants(W + "t").Select(t => t.Value));
    private static string Maths(XElement p) => string.Concat(p.Descendants(M + "t").Select(t => t.Value));

    [Theory]
    [InlineData("A note on $abc$ triples")]
    [InlineData(@"A note on \(abc\) triples")]
    public async Task Inline_maths_in_a_title_is_a_Word_equation(string title)
    {
        var p = TitleParagraph(await Docx(title));

        p.Descendants(M + "oMath").Should().ContainSingle();
        Maths(p).Should().Be("abc");
        Text(p).Should().Be("A note on  triples").And.NotContain("$");
        p.Descendants(W + "r").Where(r => r.Descendants(W + "t").Any())
            .Should().OnlyContain(r => r.Descendants(W + "b").Any() && r.Descendants(W + "sz").Any(sz => (string?)sz.Attribute(W + "val") == "40"),
                "the words around the formula keep the title's look");
    }

    [Fact]
    public async Task The_title_with_maths_is_valid_against_Words_schema()
    {
        using var ms = new MemoryStream(await Docx("On $x^2 + y^2 = z^2$ and $\\alpha$"));
        using var word = WordprocessingDocument.Open(ms, false);
        new OpenXmlValidator().Validate(word).Should().BeEmpty();
    }

    [Theory]
    [InlineData("Costs $5", "Costs $5")]
    [InlineData(@"Costs \$5 and \$10", "Costs $5 and $10")]
    [InlineData("A plain title", "A plain title")]
    public async Task A_price_or_a_plain_title_stays_text(string title, string shown)
    {
        var p = TitleParagraph(await Docx(title));

        p.Descendants(M + "oMath").Should().BeEmpty();
        Text(p).Should().Be(shown);
    }
}
