using System.Text.Json;
using System.Xml.Linq;
using FluentAssertions;
using Lilia.Api.Features.EpubImport.Services;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Lilia.Api.Tests.Features.Export.Typst;
using Lilia.Core.Entities;
using Lilia.Engines;
using Lilia.Import.Converters;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// The tester's retest of 4 Dec 2026 (test copy, API 42abd4b9), the parts that need no database or TeX: a real Project
/// Gutenberg book's page separators, chapter macros and display wrapper; package dates and a per-chapter header left in the
/// kept preamble; an RTL file's engine switch; a quote holding structure; headings' maths in HTML; \operatorname in Word
/// and Typst; primes and wide tables from an EPUB's MathML; a loop calling a picture macro; drawn pictures made smaller.
/// </summary>
public class TesterRetest1204UnitTests
{
    private static string Fixture(string name) => StressImportTests.Fixture(name);

    // ── Gutenberg (Calculus Made Easy, the real file) ──

    [Fact]
    public async Task The_real_Gutenberg_book_reads_its_chapters_and_drops_its_page_separators()
    {
        var doc = await new LatexParser().ParseTextAsync(Fixture("gutenberg-33283-t-2026-12-04.tex"));
        var headings = doc.Elements.OfType<ImportHeading>().ToList();
        var texts = doc.Elements.OfType<ImportParagraph>().Select(p => p.Text)
            .Concat(doc.Elements.OfType<ImportLatexPassthrough>().Select(p => p.LatexCode))
            .Concat(doc.Elements.OfType<ImportEquation>().Select(e => e.LatexContent ?? "")).ToList();

        headings.Select(h => h.Text).Should().Contain(["I. To deliver you from the Preliminary Terrors", "XIX. On Finding Areas by Integrating",
            "XXI. Finding some Solutions", "Preface to the Second Edition", "Prologue"]);
        headings.Single(h => h.Text.StartsWith("XIX.")).Level.Should().Be(1, "a chapter of the book");
        texts.Should().NotContain(t => t.Contains("DPPageSep"), "a scanned page's separator is not text");
        texts.Should().NotContain(t => t.Contains("XIX{") || t.Contains(@"\Chapter"));
        texts.Should().NotContain(t => t.Contains(@"\BindMath"), "the display wrapper gives way to its displays");
    }

    [Fact]
    public void A_chapter_macro_writing_two_headings_is_one_chapter_with_its_label()
    {
        const string source = "\\documentclass{book}\n\\newcommand{\\Chapter}[3][]{%\n  \\label{chap:#2}%\n  \\section*{\\centering\\normalfont\\Large CHAPTER #2.}\n  \\subsection*{\\centering\\normalfont\\large\\MakeUppercase{#3}.}\n}\n\\begin{document}\nx\n\\end{document}";
        GutenbergBook.ExpandHeadingMacros("\\Chapter[AREAS]\n{XIX}{On Finding Areas by Integrating}", source)
            .Should().Be(@"\chapter*{XIX. On Finding Areas by Integrating}\label{chap:XIX}");
        GutenbergBook.ProofreadersMacros("Text.\n\\DPPageSep{014.png}{2}%\nMore.").Should().Be("Text.\nMore.");
    }

    [Fact]
    public void A_wrapper_around_displays_gives_way_to_them()
    {
        const string source = "\\documentclass{book}\n\\newcommand{\\BindMath}[1]{%\n{\\vspace{\\abovedisplayskip}%\n#1}\\vspace{\\belowdisplayskip}}%\n}\n\\begin{document}\n\\end{document}";
        var body = GutenbergBook.UnwrapBlockArguments("Find it.\n\\BindMath{\\begin{align*}a\\end{align*}\n\\begin{gather*}b\\end{gather*}}%\nNext.", source);
        body.Should().NotContain(@"\BindMath").And.Contain(@"\begin{align*}a\end{align*}").And.Contain(@"\begin{gather*}b\end{gather*}");
        GutenbergBook.UnwrapBlockArguments(@"\BindMath{$x$}", source).Should().Be(@"\BindMath{$x$}", "inline use stays as written");
    }

    [Fact]
    public void A_footnote_with_its_argument_on_the_next_line_and_a_measured_length_read_as_TeX_reads_them()
    {
        GutenbergBook.TexLineLayout("of smallness.\\footnote\n  {The mathematicians talk.}")
            .Should().Be("of smallness.\\footnote{The mathematicians talk.}");
        GutenbergBook.TexLineLayout("\\normalsize\\settowidth{\\TmpLen}{THOSE BEAUTIFUL METHODS }%\n\\SetBox{BEING}")
            .Should().Be("\\normalsize \n\\SetBox{BEING}");
    }

    [Fact]
    public void A_length_set_in_a_display_stays_there_one_in_a_centred_title_goes()
    {
        const string body = "\\begin{center}\n\\setlength{\\MySkip}{12pt}%\nTITLE\n\\end{center}\n\\[\n\\setlength{\\arraycolsep}{1.5em}\n\\begin{array}{cc}a&b\\end{array}\n\\]";
        var stripped = LatexDefinitions.Strip(body);
        stripped.Should().Contain(@"\setlength{\arraycolsep}{1.5em}").And.NotContain(@"\setlength{\MySkip}");
    }

    [Fact]
    public void A_box_around_a_table_and_a_hyperref_with_its_key_read_as_their_content()
    {
        const string source = "\\documentclass{book}\n\\begin{document}\n\\end{document}";
        var body = GutenbergBook.UnwrapBlockArguments("\\makebox[0pt][c]{\\begin{tabular}{c}x\\end{tabular}}\nNext.", source);
        body.Should().NotContain(@"\makebox").And.Contain(@"\begin{tabular}{c}x\end{tabular}");
        GutenbergBook.UnwrapBlockArguments(@"\makebox[2cm]{short}", source).Should().Be(@"\makebox[2cm]{short}");
        GutenbergBook.TexLineLayout(@"See \hyperref[Ex:X11]{Ex.~X. No.~11}.").Should().Be(@"See {Ex.~X. No.~11}.");
    }

    [Fact]
    public void An_image_macro_of_the_preamble_falls_back_to_a_frame()
    {
        var preamble = LatexPreambleExtractor.Extract("\\documentclass{book}\n\\usepackage{ifthen,graphicx}\n\\newcommand{\\Graphic}[2][]{%\n  \\ifthenelse{\\equal{#1}{}}{\\includegraphics{./images/#2.pdf}}{\\includegraphics[width=#1]{./images/#2.pdf}}%\n}\n\\begin{document}x\\end{document}").CustomPreamble!;
        preamble.Should().Contain(@"\IfFileExists{./images/#2.pdf}{\includegraphics{./images/#2.pdf}}").And.Contain(@"Missing figure: \detokenize{./images/#2.pdf}");
    }

    // ── The kept preamble ──

    [Fact]
    public void A_package_loaded_in_a_switch_leaves_no_date_or_paper_size_behind()
    {
        var preamble = LatexPreambleExtractor.Extract(
            "\\documentclass{book}\n\\usepackage{ifthen}\n\\newboolean{ForPrinting}\n\\IfFileExists{indentfirst.sty}{%\n  \\usepackage{indentfirst}[1995/11/23]\n}{}\n"
            + "\\ifthenelse{\\boolean{ForPrinting}}{%\n  \\setlength{\\paperwidth}{8.5in}%\n  \\usepackage[body={5in,7in}]{geometry}[2002/07/08]\n}{%\n  \\setlength{\\paperwidth}{6in}%\n  \\raggedbottom\n}\n"
            + "\\newcommand{\\ds}{\\displaystyle}\n\\renewcommand{\\contentsname}{%\n  \\protect\\Large\\protect\\centering%\n  CONTENTS.\\\\\n}\n\\begin{document}x\\end{document}").CustomPreamble!;

        preamble.Should().NotContain("1995/11/23").And.NotContain("2002/07/08").And.NotContain("paperwidth");
        preamble.Should().NotContain("contentsname", "a contents name with its own layout broke the running head (\\\\ in LR mode)");
        preamble.Should().Contain(@"\newcommand{\ds}{\displaystyle}");
    }

    [Fact]
    public void A_header_set_inside_a_macro_is_not_the_documents_header()
    {
        var notes = new List<string>();
        LatexPageSetupExtractor.FindHeaderFooter("\\newcommand{\\SetOddHead}[1]{%\n  \\fancyhead[CO]{\\Heading{#1}}%\n}\n\\chead{Kept}", notes)
            .Should().Equal([("headerCenter", "Kept")]);
    }

    [Fact]
    public void An_engine_switchs_packages_and_language_setup_are_left_to_Lilia()
    {
        var r = LatexPreambleExtractor.Extract(Fixture("tester-rtl-arabic-2026-12-04.tex"));

        r.PackagesJson.Should().NotContain("polyglossia").And.NotContain("fontspec").And.NotContain("babel").And.Contain("hyperref");
        (r.CustomPreamble ?? "").Should().NotContain("setmainlanguage").And.NotContain("newfontfamily").And.NotContain(@"\ifPDFTeX");
        DocumentLanguage.OwnChoice(new Document { CustomPreamble = r.CustomPreamble, LatexPackages = r.PackagesJson }, null)
            .Should().BeFalse("Lilia sets up the Arabic itself");
    }

    // ── A quote holding structure ──

    [Fact]
    public async Task A_quote_holding_a_remark_minipage_list_and_align_is_kept_as_raw_LaTeX()
    {
        var doc = await new LatexParser().ParseTextAsync(Fixture("tester-deep-nesting-quote-2026-12-04.tex"));

        doc.Elements.OfType<ImportBlockquote>().Should().BeEmpty();
        doc.Elements.OfType<ImportLatexPassthrough>().Should().ContainSingle(p => p.LatexCode.StartsWith(@"\begin{quote}") && p.LatexCode.Contains(@"\begin{align}"));
    }

    // ── A loop calling a picture macro ──

    [Fact]
    public async Task A_loop_calling_a_picture_macro_is_a_TikZ_figure()
    {
        var doc = await new LatexParser().ParseTextAsync(Fixture("blog-foreach-macro-2026-12-04.tex"));

        doc.Elements.OfType<ImportLatexPassthrough>().Where(p => p is not ImportTikzFigure).Should().NotContain(p => p.LatexCode.Contains(@"\timeframe"));
        doc.Elements.OfType<ImportTikzFigure>().Should().Contain(f => f.Source.Contains(@"\foreach \tauval") && f.Source.Contains(@"\timeframe{\tauval}"));
    }

    // ── Titles and headings ──

    [Fact]
    public void A_headings_maths_is_maths_in_HTML_and_a_title_has_a_plain_form()
    {
        var html = new RenderService(null!, NullLogger<RenderService>.Instance).RenderBlockToHtml(TypstHarness.Block("heading", new { text = "The $abc$ conjecture", level = 1 }));
        html.Should().Contain("<span class=\"inline-math\" data-latex=\"abc\">$abc$</span>").And.Contain("The ").And.Contain(" conjecture");

        TitleMaths.Plain(@"A $200 \times 12$ table").Should().Be("A 200 × 12 table");
        TitleMaths.Plain("Costs $5").Should().Be("Costs $5");
        TitleMaths.Plain(@"On $x^2 + \alpha$").Should().Be("On x² + α");
    }

    // ── Operators in Word and Typst ──

    [Fact]
    public void An_operatorname_is_an_upright_function_in_Word()
    {
        var (omml, ok, _) = new LatexToOmmlConverter().Convert(@"\operatorname{rad}(n)");
        ok.Should().BeTrue();
        var x = XElement.Parse(omml);
        XNamespace m = "http://schemas.openxmlformats.org/officeDocument/2006/math";
        string.Concat(x.Descendants(m + "t").Select(t => t.Value)).Should().NotContain("operatorname").And.Contain("rad");
        x.Descendants(m + "func").Should().ContainSingle();
    }

    [Fact]
    public void A_declared_operator_is_op_in_Typst()
    {
        var doc = TypstHarness.Doc();
        doc.CustomPreamble = @"\DeclareMathOperator\rad{rad}";
        var typst = new TypstExportService().BuildTypstDocument(doc, [TypstHarness.Para(@"Let $\rad(n)$ be the radical.")], null);
        typst.Should().Contain("op(\"rad\")").And.NotContain("r a d");
    }

    // ── An EPUB's MathML ──

    private static string Mml(string inner) =>
        EpubV2MathMLToLatex.Read(XElement.Parse($"<math xmlns=\"http://www.w3.org/1998/Math/MathML\">{inner}</math>")).Latex;

    [Fact]
    public void A_prime_is_written_after_its_base()
    {
        Mml("<msup><mi>r</mi><mo>′</mo></msup>").Should().Be("r'");
        Mml("<msubsup><mi>d</mi><mn>3</mn><mo>′</mo></msubsup>").Should().Be("d_3'");
        Mml("<msup><mi>x</mi><mn>2</mn></msup>").Should().Be("x^2");
    }

    [Fact]
    public void A_command_never_glues_to_the_next_letter_and_a_marks_text_is_escaped_in_its_command()
    {
        Mml("<mrow><msup><mi>B</mi><mo>∗</mo></msup><msup><mi>A</mi><mo>∗</mo></msup></mrow>").Should().Be(@"B^\ast A^\ast");
        EpubV2InlineReader.InCommand("_ and 50% & #1 but $x_1$").Should().Be(@"\_ and 50\% \& \#1 but $x_1$");
        EpubV2InlineReader.Escape("U is ____. a_b").Should().Be(@"U is \_\_\_\_. a_b", "a blank to fill in is not an underline");
    }

    [Fact]
    public void A_table_wider_than_ten_columns_is_an_array()
    {
        var cells = string.Concat(Enumerable.Range(1, 12).Select(i => $"<mtd><mn>{i}</mn></mtd>"));
        Mml($"<mtable><mtr>{cells}</mtr><mtr>{cells}</mtr></mtable>").Should().StartWith(@"\begin{array}{cccccccccccc}");
    }

    // ── Drawn pictures in the EPUB ──

    [Fact]
    public void A_pictures_SVG_is_smaller_and_draws_the_same()
    {
        const string svg = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"347.696\" height=\"614.72\">\n<g fill=\"rgb(0%, 0%, 0%)\" fill-opacity=\"1\">\n<use xlink:href=\"#glyph-0-0\" x=\"-2.986389\" y=\"7.486188\"/>\n</g>\n<path d=\"M 3.296875 2.390625 C 3.296875 2.359375 3.125 2.171875 Z M 3.296875 2.390625 \"/>\n</svg>";
        var small = EpubV2SvgMinify.Minify(svg);

        small.Length.Should().BeLessThan(svg.Length);
        small.Should().Contain("x=\"-2.986\"").And.Contain("y=\"7.486\"").And.Contain("fill=\"#000\"").And.NotContain("fill-opacity")
            .And.Contain("d=\"M 3.297 2.391 C 3.297 2.359 3.125 2.172 Z\"").And.Contain("width=\"347.696\"").And.Contain("#glyph-0-0");
        EpubV2SvgMinify.Minify("<svg><text x=\"1.123456\">3.14159</text></svg>").Should().Contain("3.14159", "text drawn as text is left alone");
    }
}
