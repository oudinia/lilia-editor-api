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
    [InlineData(@"\newcommand{\ChapHead}[1]{\section*{\centering\normalfont\large\MakeUppercase{#1}}}", @"\ChapHead{Preface}", @"\chapter*{Preface}")]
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

    // The tester's slices of Calculus Made Easy (4 Dec 2026): "Missing \begin{document}. l.477 }{}", then "File ended while
    // scanning use of \BindMath": a definition cut short in the kept preamble, its "}{}" left over.
    [Theory]
    [InlineData(@"\newcommand{\BindMath}[1]{\mbox{$\displaystyle #1$}}")]
    [InlineData(@"\ifthenelse{\boolean{ForPrinting}}{\newcommand{\Xsep}{a}}{\newcommand{\Xsep}{b}}")]
    [InlineData(@"\providecommand{\Hint}[2][]{\ifthenelse{\equal{#1}{}}{\textit{#2}}{\textit{#1: #2}}}")]
    [InlineData(@"\newcommand{\Binding}[2]{\ifthenelse{\boolean{ForPrinting}}{\mbox{$#1$}}{\mbox{$#2$}}}")]
    [InlineData(@"\newcommand{\Deep}[1]{\ifthenelse{\boolean{ForPrinting}}{\mbox{\textbf{\emph{#1}}}}{#1}}")]
    [InlineData(@"\providecommand{\PadTo}[3][]{#2}")]
    public void A_definition_is_kept_whole(string definition)
    {
        var preamble = Lilia.Api.Services.LatexPreambleExtractor.Extract(
            "\\documentclass{book}\n\\usepackage{ifthen}\n\\newboolean{ForPrinting}\n" + definition + "\n\\begin{document}x\\end{document}").CustomPreamble!;

        preamble.Should().Contain(definition);
        var depth = 0;
        for (var k = 0; k < preamble.Length; k++)
        {
            if (preamble[k] == '\\') { k++; continue; }
            if (preamble[k] == '{') depth++;
            else if (preamble[k] == '}') depth--;
            depth.Should().BeGreaterThanOrEqualTo(0, $"no closing brace left over at {k} in:\n{preamble}");
        }
        depth.Should().Be(0, preamble);
        preamble.Split('\n').Count(l => l.Contains(definition.Split('{')[1])).Should().BeGreaterThan(0);
    }

    // ── The tester's retest of the Gutenberg slices (4 Dec 2026), in any document ──

    private static Task<ImportDocument> Parse(string preamble, string body) =>
        new LatexParser().ParseTextAsync($"\\documentclass{{book}}\n\\usepackage{{graphicx}}\n{preamble}\n\\begin{{document}}\n{body}\n\\end{{document}}");

    [Fact]
    public async Task An_iffalse_part_is_left_out_with_a_note()
    {
        var doc = await Parse("", "\\iffalse\n\\tableofcontents\n\\ifthenelse{\\boolean{x}}{a}{b}\nOld contents.\n\\ifx\\a\\b no\\fi\n\\fi\nKept.");

        doc.Elements.OfType<ImportParagraph>().Select(p => p.Text).Should().Equal("Kept.");
        doc.Elements.OfType<ImportLatexPassthrough>().Should().BeEmpty();
        doc.Warnings.Should().Contain(w => w.Message.Contains("\\iffalse"));
    }

    [Fact]
    public async Task A_headings_texorpdfstring_is_its_TeX()
    {
        var doc = await Parse("", "\\chapter{The \\texorpdfstring{$abc$}{abc} conjecture}\nText.");
        doc.Elements.OfType<ImportHeading>().Single().Text.Should().Be("The $abc$ conjecture");
    }

    [Fact]
    public async Task Bookmarks_and_an_image_macro_leave_no_text_behind()
    {
        var doc = await Parse(@"\newcommand{\Graphic}[2]{\includegraphics[width=#2]{images/#1}}",
            "\\phantomsection\\pdfbookmark[0]{Boilerplate}{Boilerplate}\nBefore.\n\n\\Graphic{010.png}{3in}\n\nAfter.");

        var texts = doc.Elements.OfType<ImportParagraph>().Select(p => p.Text).ToList();
        texts.Should().NotContain(t => t.Contains("Boilerplate") || t.Contains("010.png") || t.Contains("phantomsection"));
        texts.Should().Contain("Before.").And.Contain("After.");
        doc.Elements.Should().Contain(e => (e is ImportImage && ((ImportImage)e).Filename!.Contains("010.png"))
            || (e is ImportLatexPassthrough && ((ImportLatexPassthrough)e).LatexCode.Contains("010.png")));
    }

    [Fact]
    public async Task An_authors_escaped_ampersand_is_the_character_in_the_title_block()
    {
        var doc = await new LatexParser().ParseTextAsync("\\documentclass{article}\n\\title{T}\n\\author{A. Author \\& co-authors}\n\\begin{document}\n\\maketitle\nText.\n\\end{document}");
        var title = Lilia.Api.Services.LatexImportJobExecutor.TitleBlockFor(doc);
        ((Dictionary<string, object>)title!.Value.content)["author"].Should().Be("A. Author & co-authors");
        Lilia.Api.Services.LaTeXExportService.FormatTitleMetaLatex("A. Author & co-authors").Should().Be(@"A. Author \& co-authors");
    }

    [Fact]
    public void A_preamble_comment_naming_begin_document_does_not_end_the_preamble()
    {
        var preamble = Lilia.Api.Services.LatexPreambleExtractor.Extract(
            "\\documentclass{book}\n\\usepackage{ifthen}\n\\newboolean{ForPrinting}\n% Put the next line before \\begin{document} to print }{}\n"
            + "\\ifthenelse{\\boolean{ForPrinting}}{\\newcommand{\\Xsep}{a}}{\\newcommand{\\Xsep}{b}}\n\\begin{document}x\\end{document}").CustomPreamble!;

        preamble.Should().Contain(@"\ifthenelse{\boolean{ForPrinting}}{\newcommand{\Xsep}{a}}{\newcommand{\Xsep}{b}}");
        System.Text.RegularExpressions.Regex.Matches(preamble, @"\\newcommand\{\\Xsep\}").Count.Should().Be(2, "both branches, inside the one switch");
        preamble.Split('\n').Should().NotContain(l => l.StartsWith(@"\newcommand{\Xsep}"));
    }
}
