using FluentAssertions;
using Lilia.Core.Capabilities;
using Lilia.Engines;
using Lilia.Import.Models;
using Lilia.Import.Services;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// The tester's retest of a real Project Gutenberg LaTeX book (Calculus Made Easy, 4 Dec 2026), on synthetic text: the
/// proofreaders' team's macros (\DPtypo, \DPnote, \TNote, \phantomsection, \pdfbookmark), headings made by a macro that
/// wraps its argument in switches (\Section → \subsection*{\centering\normalfont\scshape #1}), and a publisher's mark
/// image nobody uploaded, which stopped the PDF. And the arXiv paper's \DeclareMathOperator\rad{rad}, its name unbraced,
/// which the editor's maths didn't know (\rad(n) showed red).
/// </summary>
public class GutenbergProofreadersTests
{
    [Fact]
    public void The_proofreaders_macros_read_as_their_text()
    {
        var body = GutenbergBook.ProofreadersMacros(
            "\\phantomsection\n\\pdfbookmark[0]{Prologue}{Prologue}\nA \\DPtypo{smal}{small} part.\\DPnote{** {No} change.}"
            + " Here.\\TNote{A word was {added}.}");

        body.Should().Be("A small part. Here.\\footnote{A word was {added}.}");
    }

    [Theory]
    [InlineData(@"\newcommand{\Section}[1]{\subsection*{\centering\normalfont\scshape #1}}", @"\Section{Of Small Things}", @"\subsection*{Of Small Things}")]
    [InlineData(@"\newcommand{\ChapHead}[1]{\section*{\centering\normalfont\large\MakeUppercase{#1}}}", @"\ChapHead{Preface}", @"\section*{Preface}")]
    [InlineData(@"\newcommand{\Paragraph}[1]{\paragraph*{#1}}", @"\Paragraph{A note.}", @"\paragraph*{A note.}")]
    public void A_heading_macro_wrapping_its_argument_is_the_heading(string definition, string use, string heading)
    {
        var source = $"\\documentclass{{book}}\n{definition}\n\\begin{{document}}\n{use}\n\\end{{document}}";
        GutenbergBook.ExpandHeadingMacros(use, source).Should().Be(heading);
    }

    [Fact]
    public void A_missing_image_in_raw_LaTeX_is_a_frame_not_a_stopped_PDF()
    {
        var guarded = FigureFile.GuardRawIncludes("\\begin{center}\n\\includegraphics[width=1in]{./images/pubmark.pdf}\n\\end{center}");

        guarded.Should().Contain(@"\IfFileExists{./images/pubmark.pdf}{\includegraphics[width=1in]{./images/pubmark.pdf}}")
            .And.Contain(@"\IfFileExists{figures/images/pubmark.pdf}")
            .And.Contain(@"[Missing figure: ./images/pubmark.pdf]");
        FigureFile.GuardRawIncludes(@"\includegraphics{example-image-a}").Should().Be(@"\includegraphics{example-image-a}");
        FigureFile.GuardRawIncludes(@"\includegraphics{fig_1}").Should().Contain(@"\IfFileExists{fig_1.png}").And.Contain(@"\IfFileExists{figures/fig_1.pdf}");
    }

    [Theory]
    [InlineData(@"\DeclareMathOperator\rad{rad}")]
    [InlineData(@"\DeclareMathOperator{\rad}{rad}")]
    public void A_math_operator_reaches_the_editor_braced_or_not(string preamble)
    {
        MathMacros.ForEditor(preamble).Should().Contain(@"\rad", @"\operatorname{rad}");
        Lilia.Api.Services.LatexPreambleExtractor.Extract($"\\documentclass{{amsart}}\n{preamble}\n\\begin{{document}}x\\end{{document}}")
            .CustomPreamble.Should().Contain(preamble);
    }

    [Fact]
    public async Task A_book_with_the_macros_imports_without_them_in_its_text()
    {
        var doc = await new LatexParser().ParseTextAsync(GutenbergAndAmsartImportTests.Fixture("gutenberg-dp-macros-2026-12-04.tex"));
        var texts = doc.Elements.OfType<ImportParagraph>().Select(p => p.Text).ToList();

        texts.Should().NotContain(t => t.Contains("phantomsection") || t.Contains("pdfbookmark") || t.Contains("DPtypo") || t.Contains("DPnote") || t.Contains("TNote"));
        doc.Elements.OfType<ImportLatexPassthrough>().Select(p => p.LatexCode).Should().NotContain(c => c.Contains("TNote") || c.Contains("phantomsection"));
        doc.Elements.OfType<ImportHeading>().Select(h => h.Text).Should().Contain(["Prologue", "Of Small Things", "A note."]);
        texts.Should().Contain(t => t.Contains("a small part."));
    }

    [Fact]
    public void A_papers_numberwithin_is_kept_in_its_preamble()
    {
        Lilia.Api.Services.LatexPreambleExtractor.Extract("\\documentclass{amsart}\n\\numberwithin{equation}{section}\n\\begin{document}x\\end{document}")
            .CustomPreamble.Should().Be(@"\numberwithin{equation}{section}");
    }
}
