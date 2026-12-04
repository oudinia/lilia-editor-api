using System.Text;
using FluentAssertions;
using Lilia.Api.Services;

namespace Lilia.Api.Tests.Features.Export.Typst;

/// <summary>
/// Inline maths in a title ("A note on $abc$ triples", the amsart note of 3 Dec 2026). The LaTeX export keeps it as
/// maths since API #751. Typst's PDF escaped the dollars and printed them (TypstExportService), and the .typ download
/// (TypstRenderService) passed the LaTeX through untranslated, which Typst can't compile ($abc$ is an unknown variable
/// there, and a lone "$5" opens maths that never closes). Both now write the formula in Typst's maths syntax, by the
/// rule #751 uses: a price, "$5" or "\$5", stays text.
/// </summary>
public class TypstTitleMathsTests
{
    private static string PdfTitle(string title)
    {
        var sb = new StringBuilder();
        TypstExportService.AppendTypstTitleBlock(sb, title, null, null);
        return sb.ToString();
    }

    private static string TypTitle(string title)
    {
        var sb = new StringBuilder();
        TypstRenderService.AppendTitleBlock(sb, title, null, null);
        return sb.ToString();
    }

    public static TheoryData<string> Maths => new() { "A note on $abc$ triples", @"A note on \(abc\) triples" };

    [Theory]
    [MemberData(nameof(Maths))]
    public void The_PDFs_title_keeps_its_maths_as_Typst_maths(string title)
    {
        var typst = PdfTitle(title);
        typst.Should().Contain("[A note on $a b c$ triples]").And.NotContain(@"\$");
    }

    [Theory]
    [MemberData(nameof(Maths))]
    public void The_typ_downloads_title_keeps_its_maths_as_Typst_maths(string title)
    {
        var typst = TypTitle(title);
        typst.Should().Contain("[A note on $a b c$ triples]").And.NotContain(@"\$");
    }

    [Theory]
    [InlineData("Costs $5")]
    [InlineData(@"Costs \$5")]
    public void A_price_stays_text(string title)
    {
        PdfTitle(title).Should().Contain(@"[Costs \$5]");
        TypTitle(title).Should().Contain(@"[Costs \$5]");
    }

    [Theory]
    [InlineData("On $x^2 + \\alpha$ and costs $5")]
    [InlineData("Costs \\$5 and $\\frac{1}{2}$")]
    public async Task Both_titles_compile(string title)
    {
        TypstEnvironment.Require();
        foreach (var source in new[] { PdfTitle(title), TypTitle(title) })
        {
            var result = await new TypstCompileService().CompileAsync(source, TypstOutputFormat.Pdf);
            result.Success.Should().BeTrue($"compile failed: {result.Error}\n{source}");
        }
    }
}
