using FluentAssertions;
using Lilia.Engines;
using Lilia.Import.Services;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>The tester's stress batch (4 Dec 2026), the parts read without a database.</summary>
public class StressImportUnitTests
{
    [Theory]
    [InlineData("x́", true)]
    [InlineData("o̱", true)]
    [InlineData("ọ", true)]
    [InlineData("é", false)]
    [InlineData("é ǎ ḍ", false)]
    public void A_mark_pdflatex_cant_print_sends_the_document_to_LuaLaTeX(string text, bool lua) =>
        UnicodeFacesText.Contains(text).Should().Be(lua);

    [Fact]
    public void Language_switches_keep_their_text()
    {
        LatexParser.LanguageSwitches(@"A \textenglish{phrase} and \foreignlanguage{arabic}{كلمة}. \selectlanguage{english}Then
\begin{english}English.\end{english} \begin{otherlanguage}{french}Français.\end{otherlanguage}")
            .Should().Be("A phrase and كلمة. Then\nEnglish. Français.");
    }

    [Fact]
    public async Task A_conditional_named_in_a_comment_is_not_read_from_there()
    {
        var doc = await new LatexParser().ParseTextAsync("% uses \\ifPDFTeX here\n\\documentclass{article}\n\\usepackage{iftex}\n\\begin{document}\n\\ifPDFTeX\nLatin.\n\\else\n你好.\n\\fi\n\\end{document}");
        var text = string.Join("\n", doc.Elements.OfType<Lilia.Import.Models.ImportParagraph>().Select(p => p.Text));
        text.Should().Be("你好.");
    }

    [Fact]
    public void A_title_s_maths_stays_in_the_documents_name() =>
        Lilia.Api.Services.LatexImportJobExecutor.DocumentName(@"A $200 \times 12$ table").Should().Be("A 200 × 12 table");
}
