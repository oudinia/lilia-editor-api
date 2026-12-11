using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Xunit;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// The import review of a figure drawn in LaTeX (11 Dec 2026, Grok on the test copy after API #804): the review listed
/// <c>\rule</c> (3) and <c>\textcolor</c> (2) as "Unsupported" although the figure using them is kept and drawn, its source
/// passed to LaTeX as written; and a <c>\label</c> written inside the figure's caption was lost.
/// </summary>
public class ImportReviewDrawnFigureTests
{
    private static async Task<ImportDocument> Parse(string source) => await new LatexParser().ParseTextAsync(source);

    // Grok's figure: three bars drawn with rules, two of them coloured, and a paragraph's own \textcolor.
    internal const string Bars = """
        \documentclass{article}
        \usepackage{xcolor}
        \begin{document}
        \section{Bars}
        Figure~\ref{fig:bars} shows three bars, one \textcolor{red}{red}.
        \begin{figure}[h]
          \centering
          \textcolor{blue}{\rule{1cm}{2cm}}\hspace{4pt}%
          \textcolor{red}{\rule{1cm}{3cm}}\hspace{4pt}%
          \rule{1cm}{1cm}
          \caption{Three bars of heights $2$, $3$ and $1$~cm.}
          \label{fig:bars}
        \end{figure}
        \end{document}
        """;

    [Fact]
    public async Task Commands_inside_a_kept_drawn_figure_do_not_count_as_unsupported()
    {
        var doc = await Parse(Bars);
        var counts = LatexCatalogTokenScanner.Scan(Bars);
        counts[("rule", "command")].Should().Be(3);
        counts[("textcolor", "command")].Should().Be(3);

        // Nothing in the catalog covers them (as on the test copy, where the scanner had added them as unsupported).
        LatexCatalogTokenScanner.SubtractKept(counts, LatexImportJobExecutor.KeptSources(doc), _ => true);

        counts.Should().NotContainKey(("rule", "command"), "every \\rule is inside the kept drawing");
        counts[("textcolor", "command")].Should().Be(1, "the paragraph's own \\textcolor is still counted");
        counts.Should().ContainKey(("caption", "command"), "the figure's caption and label are the figure's fields, read by Lilia");
        counts.Should().ContainKey(("label", "command"));
    }

    [Fact]
    public async Task A_token_the_catalog_covers_keeps_its_uses_inside_a_drawing()
    {
        var doc = await Parse(Bars);
        var counts = LatexCatalogTokenScanner.Scan(Bars);

        LatexCatalogTokenScanner.SubtractKept(counts, LatexImportJobExecutor.KeptSources(doc), key => key.Name != "textcolor");

        counts[("textcolor", "command")].Should().Be(3);
        counts.Should().NotContainKey(("rule", "command"));
    }

    [Fact]
    public async Task A_tikz_figure_source_is_kept_too()
    {
        var source = """
            \documentclass{article}
            \usepackage{tikz}
            \begin{document}
            \begin{figure}
              \centering
              \begin{tikzpicture}\draw (0,0) -- (1,1); \mysterymacro\end{tikzpicture}
              \caption{A line.}\label{fig:line}
            \end{figure}
            \end{document}
            """;
        var doc = await Parse(source);
        var counts = LatexCatalogTokenScanner.Scan(source);

        LatexCatalogTokenScanner.SubtractKept(counts, LatexImportJobExecutor.KeptSources(doc), _ => true);

        counts.Should().NotContainKey(("mysterymacro", "command"));
        counts.Should().NotContainKey(("draw", "command"));
    }

    [Fact]
    public async Task A_drawn_figure_keeps_its_label_as_the_reviews_source_shows_it()
    {
        var figure = (await Parse(Bars)).Elements.OfType<ImportTikzFigure>().Single();

        figure.Label.Should().Be("fig:bars");
        figure.Caption.Should().Be("Three bars of heights $2$, $3$ and $1$~cm.");
        figure.Source.Should().NotContain(@"\label").And.NotContain(@"\caption");
    }

    [Theory]
    [InlineData(@"\textcolor{blue}{\rule{1cm}{2cm}}")]
    [InlineData(@"\begin{tikzpicture}\draw (0,0) -- (1,1);\end{tikzpicture}")]
    public async Task A_label_written_inside_the_caption_is_the_figures(string drawing)
    {
        var doc = await Parse($$$"""
            \documentclass{article}
            \usepackage{xcolor}
            \usepackage{tikz}
            \begin{document}
            See Figure~\ref{fig:bars}.
            \begin{figure}[htbp]
              \centering
              {{{drawing}}}
              \caption{Bars drawn with rules.\label{fig:bars}}
            \end{figure}
            \end{document}
            """);

        var figure = doc.Elements.OfType<ImportTikzFigure>().Single();
        figure.Label.Should().Be("fig:bars", "it was lost: the figure had no label and a reference to it printed ??");
        figure.Caption.Should().Be("Bars drawn with rules.");
        TikzFigureBlockContent.From(figure)["label"].Should().Be("fig:bars");
    }

    [Fact]
    public async Task A_label_of_its_own_wins_over_one_inside_the_caption()
    {
        var doc = await Parse("""
            \documentclass{article}
            \begin{document}
            \begin{figure}
              \rule{1cm}{1cm}
              \caption{A bar.\label{fig:inner}}
              \label{fig:own}
            \end{figure}
            \end{document}
            """);

        doc.Elements.OfType<ImportTikzFigure>().Single().Label.Should().Be("fig:own");
    }
}
