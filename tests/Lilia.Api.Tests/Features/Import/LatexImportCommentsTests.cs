using FluentAssertions;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Xunit;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// <c>%</c> comments are not imported as text.
///
/// <para>Nothing removed them: "Visible text. % a hidden comment" imported as
/// paragraph text and exported as a printed "\% a hidden comment". Found by
/// the LaTeX feature-coverage e2e (text.comments).</para>
/// </summary>
public class LatexImportCommentsTests
{
    private static async Task<ImportDocument> Parse(string body) =>
        await new LatexParser().ParseTextAsync(
            "\\documentclass{article}\n% preamble note\n\\begin{document}\n" + body + "\n\\end{document}\n");

    [Fact]
    public async Task A_trailing_comment_is_dropped()
    {
        var doc = await Parse("Visible text. % a hidden comment\nMore visible text.");

        var text = doc.Elements.OfType<ImportParagraph>().Single().Text;
        text.Should().NotContain("hidden comment");
        text.Should().Contain("Visible text.").And.Contain("More visible text.");
    }

    [Fact]
    public async Task A_line_break_inside_a_paragraph_is_a_space()
    {
        // The newline used to stay in the block text, and the export (a newline is a new
        // paragraph there) split the paragraph in two on round-trip (coverage, 15 Oct).
        var doc = await Parse("Visible text. % a hidden comment\nMore visible text.\nAs in Section~\\ref{sec:setup}.");

        doc.Elements.OfType<ImportParagraph>().Single().Text
            .Should().Be("Visible text. More visible text. As in Section~\\ref{sec:setup}.");
    }

    [Fact]
    public async Task A_comment_line_does_not_split_a_paragraph()
    {
        var doc = await Parse("First half\n% between the lines\nsecond half.");

        doc.Elements.OfType<ImportParagraph>().Should().ContainSingle()
            .Which.Text.Should().NotContain("between");
    }

    [Fact]
    public async Task Escaped_percent_and_verbatim_percent_survive()
    {
        var doc = await Parse("Costs 5\\% more.\n\n\\begin{verbatim}\nx = 100% % literal\n\\end{verbatim}");

        doc.Elements.OfType<ImportParagraph>().Single().Text.Should().Be("Costs 5% more.");
        doc.Elements.OfType<ImportCodeBlock>().Single().Text.Should().Be("x = 100% % literal");
    }

    [Theory]
    [InlineData("a\\\\% comment after a line break", "a")]
    [InlineData("see \\url{https://example.org/a%20b} now", "https://example.org/a%20b")]
    public void Strip_comments_reads_backslash_runs_and_keeps_url_arguments(string input, string kept)
    {
        var stripped = LatexParser.StripComments(input);
        stripped.Should().Contain(kept);
        if (input.Contains("comment after")) stripped.Should().NotContain("comment after");
    }

    // A trailing % takes its newline and the next line's leading spaces, as TeX reads it. It went only up to the newline:
    // a drawn figure's "\hspace{4pt}%" then "\rule{1cm}{3cm}" was stored with an end-of-line space between the bars, a thin
    // extra gap in the PDF, and "word%" then "word" read as two words (tester's file, 11 Dec 2026).
    [Theory]
    [InlineData("a\\hspace{4pt}%\n  \\rule", "a\\hspace{4pt}\\rule")]
    [InlineData("word%\nword", "wordword")]
    [InlineData("text % note\nmore", "text more")]
    [InlineData("tab%c\n\t \tnext", "tabnext")]
    [InlineData("crlf%c\r\nnext", "crlfnext")]
    // A blank line after the comment is a paragraph break, and stays; a line of spaces is blank too.
    [InlineData("foo%c\n\nbar", "foo\n\nbar")]
    [InlineData("foo%c\n  \nbar", "foo\n  \nbar")]
    [InlineData("foo%c\r\n\r\nbar", "foo\r\n\r\nbar")]
    // The end of the text keeps its newline.
    [InlineData("end%c\n", "end\n")]
    [InlineData("end%c", "end")]
    // A comment-only line after a trailing comment goes whole, newline and all, as in TeX.
    [InlineData("a%1\n% 2\nb", "ab")]
    [InlineData("a%1\n% 2\n\nb", "a\n\nb")]
    // \% is a percent sign: nothing joins. \\% is a line break, then a comment.
    [InlineData("5\\%\nmore", "5\\%\nmore")]
    [InlineData("a\\\\%c\n  b", "a\\\\b")]
    // A control word ends before the comment: \item and Text stay two tokens (TeX skips the space after a control word).
    [InlineData("\\item%\nText", "\\item Text")]
    [InlineData("\\noindent%\n\\rule", "\\noindent\\rule")]
    [InlineData("a\\\\item%\nText", "a\\\\itemText")]
    // A comment before a protected argument on the next line joins it too.
    [InlineData("see%c\n\\url{https://example.org/a%20b}", "see\\url{https://example.org/a%20b}")]
    public void A_trailing_comment_takes_its_line_end_as_TeX_does(string input, string expected) =>
        LatexParser.StripComments(input).Should().Be(expected);

    [Fact]
    public async Task A_drawn_figure_keeps_its_bars_together()
    {
        var doc = await Parse("\\begin{figure}\n\\centering\n\\rule{1cm}{2cm}\\hspace{4pt}%\n\\rule{1cm}{3cm}\n\\caption{Bars}\n\\end{figure}");

        var figure = doc.Elements.OfType<ImportTikzFigure>().Single();
        figure.Source.Should().Be("\\rule{1cm}{2cm}\\hspace{4pt}\\rule{1cm}{3cm}");
        figure.LatexCode.Should().Contain("\\hspace{4pt}\\rule{1cm}{3cm}");
    }

    [Fact]
    public async Task A_comment_at_a_line_end_joins_the_words_of_a_paragraph()
    {
        var doc = await Parse("Hyphen%\nated word.");

        doc.Elements.OfType<ImportParagraph>().Single().Text.Should().Be("Hyphenated word.");
    }

    [Fact]
    public async Task A_comment_before_a_blank_line_keeps_the_paragraph_break()
    {
        var doc = await Parse("First paragraph.%c\n\nSecond paragraph.");

        doc.Elements.OfType<ImportParagraph>().Select(p => p.Text)
            .Should().Equal("First paragraph.", "Second paragraph.");
    }

    [Fact]
    public async Task A_TikZ_picture_keeps_its_comments_as_written()
    {
        var doc = await Parse("\\begin{figure}\n\\begin{tikzpicture}\n\\draw (0,0) -- (1,1);% a line\n\\end{tikzpicture}\n\\caption{A line}\n\\end{figure}");

        doc.Elements.OfType<ImportTikzFigure>().Single().Source.Should().Contain("\\draw (0,0) -- (1,1);% a line\n");
    }
}
