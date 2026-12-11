using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Xunit;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// What a LaTeX import lost without a word (11 Dec 2026, the blog's examples): a tie (Table~\ref{…}), a figure drawn in LaTeX,
/// \fbox, \medskip and \qquad in a paragraph, a group's local \let lifted into the preamble; and, after the import, the check
/// that called a thebibliography's citations missing and the export README's fixed list of five packages.
/// </summary>
public class ImportFidelityTests
{
    private static string Blog(string slug) => BlogExamples.Latex(BlogExamples.Find(slug)!);

    private static async Task<ImportDocument> Parse(string source) => await new LatexParser().ParseTextAsync(source);

    private static List<string> Paragraphs(ImportDocument doc) => doc.Elements.OfType<ImportParagraph>().Select(p => p.Text).ToList();

    // ── 1. Ties ──────────────────────────────────────────────────────────

    [Fact]
    public async Task A_tie_between_two_characters_stays_a_tie()
    {
        var doc = await Parse(Blog("prism-export-main"));

        var text = string.Join("\n", Paragraphs(doc));
        text.Should().Contain(@"Table~\ref{tab:errors}").And.Contain(@"Figure~\ref{fig:profile}")
            .And.Contain(@"Section~\ref{sec:methods}").And.Contain(@"Eq.~\eqref{eq:scheme}");
        doc.Elements.OfType<ImportTable>().Single().Caption.Should().Contain(@"solution~\eqref{eq:exact}");
    }

    [Fact]
    public async Task A_lone_tilde_is_a_space_and_a_tie_before_a_shorthand_is_a_no_break_space()
    {
        var doc = await Parse("""
            \documentclass{article}
            \title{Notes on Dr.~Smith}
            \author{J.~R. Taylor}
            \begin{document}
            It takes ~5 min. See Fig.~(b) and Eq.~(\ref{eq:a}).
            \section{Proof of Theorem~\ref{thm:a}}
            \end{document}
            """);

        doc.Title.Should().Be("Notes on Dr. Smith", "a plain-text title writes a tie as U+00A0, which LaTeX prints as ~");
        doc.Metadata.Author.Should().Be("J. R. Taylor");
        var text = Paragraphs(doc).Single();
        text.Should().StartWith("It takes 5 min.");
        // Fig.~(b) would read as Lilia's Kind~(label) shorthand, a reference to "b".
        text.Should().Contain("Fig. (b)").And.Contain(@"Eq.~(\ref{eq:a})");
        doc.Elements.OfType<ImportHeading>().Single().Text.Should().Be(@"Proof of Theorem~\ref{thm:a}");
    }

    // ── 2. A figure drawn in LaTeX ───────────────────────────────────────

    [Fact]
    public async Task A_figure_drawn_in_latex_keeps_its_drawing_caption_and_label()
    {
        var doc = await Parse("""
            \documentclass{article}
            \usepackage{xcolor}
            \begin{document}
            \begin{figure}[htbp]
              \centering
              \textcolor{gray!35}{\rule{0.6\textwidth}{4cm}}
              \caption{A placeholder drawn with a rule.}
              \label{fig:placeholder}
            \end{figure}
            \end{document}
            """);

        doc.Elements.OfType<ImportImage>().Should().BeEmpty("the figure has no image: it is not an empty image figure");
        var figure = doc.Elements.OfType<ImportTikzFigure>().Single();
        figure.Source.Should().Be(@"\textcolor{gray!35}{\rule{0.6\textwidth}{4cm}}");
        figure.Caption.Should().Be("A placeholder drawn with a rule.");
        figure.Label.Should().Be("fig:placeholder");
        figure.Placement.Should().Be("auto");
    }

    [Theory]
    [InlineData(@"\includegraphics[width=0.5\textwidth]{plot.png}")]
    [InlineData(@"\input{plot.tikz}")]
    [InlineData("")]
    public async Task A_figure_with_an_image_or_nothing_stays_an_image_figure(string body)
    {
        var doc = await Parse($$"""
            \documentclass{article}
            \begin{document}
            \begin{figure}
              \centering
              {{body}}
              \caption{The plot.}\label{fig:plot}
            \end{figure}
            \end{document}
            """);

        doc.Elements.OfType<ImportTikzFigure>().Should().BeEmpty();
        doc.Elements.OfType<ImportImage>().Single().Label.Should().Be("fig:plot");
    }

    // ── 3. \fbox, \medskip, \qquad ───────────────────────────────────────

    [Fact]
    public async Task A_paragraphs_boxes_and_spacing_are_kept()
    {
        var doc = await Parse(Blog("xrightarrow-spacing-fix"));

        var text = string.Join("\n", Paragraphs(doc));
        text.Should().Contain(@"\fbox{$\Longrightarrow$} \fbox{$=$}");
        text.Should().Contain(@"\medskip Default: \fbox{$x \xRightarrow[ABCDE]{FGHIJ} y$}\qquad Lower label raised:");
        text.Should().Contain(@"\fbox{$x \xRightarrow[{\raisebox{0.13ex}[\dimeval{\height-0.13ex}]{$\scriptstyle ABCDE$}}]{FGHIJ} y$}");
        // A heading is one line of text: its spacing goes, as before.
        (await Parse("\\documentclass{article}\\begin{document}\\section{A\\qquad B}\\end{document}"))
            .Elements.OfType<ImportHeading>().Single().Text.Should().Be("A B");
    }

    [Fact]
    public void The_box_settings_at_the_top_of_the_body_reach_the_preamble()
    {
        LatexPreambleExtractor.Extract(Blog("xrightarrow-spacing-fix")).CustomPreamble
            .Should().Contain(@"\setlength{\fboxsep}{0pt}").And.Contain(@"\setlength{\fboxrule}{0.1pt}");
    }

    // ── 4. A group's local definition ────────────────────────────────────

    private const string BcancelGroup = """
        \documentclass{article}
        \usepackage{siunitx}
        \usepackage{cancel}
        \let\oldcancel\cancel
        \begin{document}
        Forward stroke: \qty[per-mode=power]{2}{\cancel\metre\per\second}

        Back stroke, power form kept:
        {\let\cancel\bcancel \qty[per-mode=power]{2}{\cancel\metre\per\second}}

        {\def\unit{cm} A length in \unit.}
        \end{document}
        """;

    [Fact]
    public async Task A_group_with_a_local_let_stays_in_the_body_braces_and_all()
    {
        var doc = await Parse(BcancelGroup);

        var paragraphs = Paragraphs(doc);
        paragraphs.Should().Contain(p => p.EndsWith(@"{\let\cancel\bcancel \qty[per-mode=power]{2}{\cancel\metre\per\second}}"));
        paragraphs.Should().Contain(@"{\def\unit{cm} A length in \unit.}");
        paragraphs[0].Should().Be(@"Forward stroke: \qty[per-mode=power]{2}{\cancel\metre\per\second}");
    }

    [Fact]
    public void A_group_with_a_local_let_is_not_lifted_into_the_preamble()
    {
        var preamble = LatexPreambleExtractor.Extract(BcancelGroup).CustomPreamble ?? "";

        preamble.Should().NotContain(@"\let\cancel\bcancel").And.NotContain(@"\def\unit");
        preamble.Should().Contain(@"\let\oldcancel\cancel", "a \\let of the preamble is still the preamble's");
    }

    // ── 5. The check and a thebibliography ───────────────────────────────

    private static Block NewBlock(string type, object content, int order) => new()
    {
        Id = Guid.NewGuid(), Type = type, SortOrder = order,
        Content = JsonDocument.Parse(JsonSerializer.Serialize(content)),
    };

    [Fact]
    public void Citations_of_an_inline_thebibliography_are_not_missing()
    {
        var doc = new Document
        {
            Id = Guid.NewGuid(),
            Blocks =
            [
                NewBlock("paragraph", new { text = @"Heat \cite{carslaw1959,strang2007} and \citep{nobody2020}." }, 0),
                NewBlock("bibliography", new { title = "References", text = "@cite[carslaw1959] H. S. Carslaw.\n@cite[strang2007] G. Strang." }, 1),
            ],
        };

        Lilia.Api.Controllers.LaTeXRenderController.MissingCitations(doc).Select(m => m.Key).Should().Equal("nobody2020");
    }

    // ── 6. The export README ─────────────────────────────────────────────

    [Fact]
    public void The_readme_lists_the_packages_the_export_loads()
    {
        const string main = """
            \documentclass{article}
            \usepackage[utf8]{inputenc}
            \usepackage{amsmath,amssymb}
            % \usepackage{commented}
            \usepackage{siunitx}
            \usepackage{amsmath}
            \begin{document}
            \end{document}
            """;

        var readme = LaTeXExportService.GenerateReadme("Article", hasBibliography: false, preambleLatex: main);

        readme.Should().Contain("Packages loaded by main.tex (4): inputenc, amsmath, amssymb, siunitx");
        readme.Should().NotContain("booktabs").And.NotContain("commented");
    }
}
