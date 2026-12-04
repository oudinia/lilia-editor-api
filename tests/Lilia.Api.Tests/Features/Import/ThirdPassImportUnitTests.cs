using FluentAssertions;
using Lilia.Import.Interfaces;
using Lilia.Import.Models;
using Lilia.Import.Services;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// The LaTeX import, as the tester's third EPUB reader pass found it (4 Dec 2026, launch-bot #307): Calculus Made Easy's
/// (Project Gutenberg #33283, public domain) pictures placed by its own macros with an optional width were lost inside a
/// <c>wrapfigure</c> and a <c>\raisebox</c>, or left "022a{4}" in the text; its <c>\Section</c> labels from a counter were
/// lost; and an Arabic document's English paragraphs and phrases lost their language.
/// </summary>
public class ThirdPassImportUnitTests
{
    private const string Preamble = """
        \documentclass{book}
        \usepackage{ifthen}
        \usepackage{graphicx}
        \usepackage{wrapfig}
        % Illustrations
        \newcommand{\Graphic}[2][]{%
          \ifthenelse{\equal{#1}{}}{%
            \includegraphics{./images/#2.pdf}%
          }{%
            \includegraphics[width=#1]{./images/#2.pdf}%
          }%
        }

        % Usage: \Figure[optional width]{File name}{Fig number}
        \newcommand{\Figure}[3][2.25in]{%
          \begin{figure}[hbt]
            \centering%
            \Graphic[#1]{#2}%
            \phantomsection\label{fig:#3}%
          \end{figure}%
        }
        % Placeholder figures: the Gutenberg image assets were not bundled with this fixture.
        \renewcommand{\Graphic}[2][]{%
          \ifthenelse{\equal{#1}{}}{%
            \fbox{\rule{1.6em}{1.2em}}%
          }{%
            \fbox{\rule{#1}{0.75em}}%
          }%
        }
        """;

    private static async Task<ImportDocument> ParseAsync(string tex) =>
        await new LatexParser().ParseTextAsync(tex, new LatexImportOptions { ExtractDocumentTitle = true, ConvertEquationEnvironments = true, ConvertDisplayMath = true });

    private static string Texts(ImportDocument doc) => string.Join("\n", doc.Elements.Select(e => e switch
    {
        ImportParagraph p => p.Text, ImportHeading h => h.Text, ImportLatexPassthrough lp => lp.LatexCode, _ => "",
    }));

    [Fact]
    public async Task A_picture_macro_with_an_optional_width_is_a_figure_with_its_label()
    {
        var doc = await ParseAsync(Preamble + """

            \begin{document}
            Let $x$ and $y$ be the base and the height of a right-angled triangle, of which
            \Figure[2.5in]{022a}{4}
            the slope of the other side is fixed.
            \end{document}
            """);
        var image = doc.Elements.OfType<ImportImage>().Should().ContainSingle().Subject;
        image.Filename.Should().Be("./images/022a.pdf");
        image.Label.Should().Be("fig:4");
        Texts(doc).Should().NotContain("022a").And.NotContain(@"\Graphic").And.NotContain("{4}");
    }

    [Fact]
    public async Task Pictures_in_a_wrapfigure_and_in_a_raisebox_are_imported()
    {
        var doc = await ParseAsync(Preamble + """

            \begin{document}
            Now think of any one of the strips. It
            \begin{wrapfigure}[7]{r}{0.5in}
              \hfill\smash[t]{\raisebox{-1.375in}{\Graphic[0.375in]{219a}}}
            \end{wrapfigure}
            will be like this.

            \begin{figure}[hbt]
              \centering%
              \makebox[0pt][c]{%
                \raisebox{5pt}{\Graphic[2.5in]{040a}}\qquad\Graphic[2.5in]{040b}%
              }%
              \phantomsection\label{fig:6}\label{fig:6a}%
            \end{figure}%

            Now plot these values.
            \end{document}
            """);
        var images = doc.Elements.OfType<ImportImage>().ToList();
        var files = images.Select(i => i.Filename).Concat(images.SelectMany(i => i.Subfigures.Select(s => s.Filename))).ToList();
        files.Should().Contain("./images/219a.pdf").And.Contain("./images/040a.pdf").And.Contain("./images/040b.pdf");
        Texts(doc).Should().NotContain("219a").And.NotContain("040a").And.NotContain(@"\Graphic");
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r\n")]
    public async Task The_publishers_mark_on_its_own_line_is_a_figure_not_its_file_name(string newline)
    {
        // The Gutenberg file has Windows line ends.
        var doc = await ParseAsync((Preamble + """

            \newlength{\MySkip}
            \begin{document}
            \begin{center}
            \setlength{\MySkip}{4pt}%
            \Graphic[2in]{pubmark} \\[3\MySkip]
            %
            \small MACMILLAN AND CO., \textsc{Limited} \\[\MySkip]
            \scriptsize LONDON : BOMBAY : CALCUTTA \\[\MySkip]
            \end{center}
            \end{document}
            """).ReplaceLineEndings(newline));
        doc.Elements.OfType<ImportImage>().Should().ContainSingle().Which.Filename.Should().Be("./images/pubmark.pdf");
        Texts(doc).Should().Contain("MACMILLAN AND CO.").And.NotContain("pubmark");
    }

    [Fact]
    public async Task A_heading_macro_numbered_by_its_own_counter_labels_each_heading()
    {
        var doc = await ParseAsync("""
            \documentclass{book}
            \usepackage{ifthen}
            \newcounter{SectionNo}
            \setcounter{SectionNo}{0}
            \newcommand\Section[2][]{%
              \section*{\centering\normalfont\normalsize\bfseries#2}%
              \refstepcounter{SectionNo}%
              \phantomsection\pdfbookmark[1]{#2}{#2}\label{section:\theSectionNo}%
              \ifthenelse{\not\equal{#1}{}}{\SetOddHead{#1}}{}%
            }
            \newcommand\Note[1]{\section*{\centering\normalfont\normalsize #1}}
            \begin{document}
            \chapter*{XIII. Other Useful Dodges}
            \Note{NOTE TO CHAPTER III.}
            Text.
            \Section{Partial Fractions.}
            Text.
            \Section[Double Integrals]{On Double and Triple Integrals.}
            Text.
            \end{document}
            """);
        var headings = doc.Elements.OfType<ImportHeading>().ToList();
        headings.Single(h => h.Text.StartsWith("Partial")).Label.Should().Be("section:1");
        headings.Single(h => h.Text.StartsWith("On Double")).Label.Should().Be("section:2");
        headings.Single(h => h.Text.StartsWith("NOTE")).Label.Should().BeNull();
    }

    [Fact]
    public async Task An_English_paragraph_and_phrase_in_an_Arabic_document_keep_their_language()
    {
        var doc = await ParseAsync("""
            \documentclass{article}
            \usepackage{polyglossia}
            \setmainlanguage{arabic}
            \setotherlanguage{english}
            \begin{document}
            \section{مقدمة}
            هذا نص عربي قصير \textenglish{with an English phrase} في وسطه.

            \begin{english}
            An English paragraph inside the Arabic document.
            \end{english}

            \begin{english}First English paragraph.

            Second English paragraph.\end{english}

            نهاية \foreignlanguage{french}{la fin}.
            \end{document}
            """);
        var paragraphs = doc.Elements.OfType<ImportParagraph>().ToList();
        paragraphs.Select(p => p.Text).Should().NotContain(t => t.IndexOfAny(new[] { '', '', '' }) >= 0);
        var phrase = paragraphs.Single(p => p.Text.Contains("with an English phrase"));
        (phrase.Language, phrase.SpanLanguage).Should().Be(((string?)null, "en"));
        paragraphs.Single(p => p.Text.Contains("An English paragraph inside")).Language.Should().Be("en");
        paragraphs.Single(p => p.Text.Contains("First English")).Language.Should().Be("en");
        paragraphs.Single(p => p.Text.Contains("Second English")).Language.Should().Be("en");
        var end = paragraphs.Single(p => p.Text.Contains("la fin"));
        (end.Language, end.SpanLanguage).Should().Be(((string?)null, "fr"));
        doc.Elements.OfType<ImportHeading>().Single().Language.Should().BeNull();

        var blocks = Lilia.Api.Services.LatexImportJobExecutor.MapElements(doc.Elements)
            .Select(b => System.Text.Json.JsonSerializer.Serialize(b.content)).ToList();
        blocks.Should().Contain(b => b.Contains("An English paragraph inside") && b.Contains("\"lang\":\"en\""));
        blocks.Should().Contain(b => b.Contains("with an English phrase") && b.Contains("\"spanLang\":\"en\""));
    }
}
