using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Engines;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Engines.Latex;

/// <summary>
/// The tester's linear-algebra EPUB (4 Dec 2026): its PDF stopped on "Unicode character ℒ (U+2112)", ℛ, ∕ and
/// "Missing delimiter (. inserted)" at <c>\left〈</c> (U+2329, the deprecated angle bracket its MathML used). The
/// characters are mapped in the shared preamble; the brackets also after <c>\left</c> and <c>\right</c>; and the MathML
/// import reads U+2329/U+232A as <c>\langle</c>/<c>\rangle</c>.
/// </summary>
public class LinearAlgebraSymbolsTests
{
    [Theory]
    [InlineData("ℒ"), InlineData("ℛ"), InlineData("ℰ"), InlineData("∕"), InlineData("⊠"), InlineData("〈"), InlineData("〉"), InlineData("⟨"), InlineData("■")]
    public void The_shared_preamble_maps_the_books_characters(string c) =>
        LaTeXPreamble.UnicodeShims.Should().Contain($"\\newunicodechar{{{c}}}{{");

    [Fact]
    public void The_shared_preamble_holds_no_CJK_character() =>
        // One (U+3008, a first try at the angle bracket) made every document Chinese to the engine choice: xeCJK, XeLaTeX.
        CjkText.Contains(LaTeXPreamble.UnicodeShims).Should().BeFalse();

    [Theory]
    [InlineData("pdflatex")]
    [InlineData("xelatex")]
    [InlineData("lualatex")]
    [Trait("Category", "RequiresTeX")]
    public async Task The_books_maths_compiles_with_no_problem(string engine)
    {
        var preamble = LaTeXPreamble.PackagesFor(engine switch { "xelatex" => LatexEngine.Xelatex, "lualatex" => LatexEngine.Lualatex, _ => LatexEngine.Pdflatex });
        var latex = "\\documentclass{article}\n" + preamble + "\\begin{document}\n"
            + "Theorem MRLS $ℒ(V) = ℛ$, the inner product $\\left〈 u, v \\right〉$ and $\\left⟨ x \\right⟩$, $A^{1∕2}$, $⊠$, ■ and ℰ in text, 〈text〉.\n"
            + "\\end{document}\n";
        var (pdf, _, problems) = await new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance)
            .RenderToPdfTolerantWithProblemsAsync(latex, timeout: 120, engine: engine);
        pdf.Should().NotBeEmpty();
        problems.Should().BeEmpty();
    }

    [Fact]
    public void A_failure_without_an_error_line_quotes_the_end_of_the_log()
    {
        LaTeXRenderService.LogTail("This is LuaHBTeX\n\n(./document.tex\n[1] [2]\n\nOutput written on document.pdf\n").Should()
            .Be("This is LuaHBTeX\n(./document.tex\n[1] [2]\nOutput written on document.pdf");
        LaTeXRenderService.LogTail("").Should().Be("(LaTeX wrote no log)");
    }

    [Theory]
    [InlineData(10_000, 60)]
    [InlineData(1_000_000, 100)]
    [InlineData(3_300_000, 192)]
    [InlineData(20_000_000, 300)]
    public void A_pass_has_more_time_for_a_longer_document(int chars, int seconds) =>
        DocumentExportService.PassTimeoutSeconds(chars).Should().Be(seconds);
}
