using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Engines;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Engines.Latex;

/// <summary>
/// Two import bugs the blog's examples found (3 Dec 2026). A <c>\foreach</c> loop in the body calling a macro of the
/// preamble became a paragraph without its braces or the call ("\foreach \tauval in 0.05, …{ \tauval }"), and a picture
/// written in a loop was taken out of it. A Beamer item's own label (<c>\item[$\blacksquare$]</c>) and the deck's
/// <c>\setbeamertemplate{itemize item}</c> were dropped.
/// </summary>
public class ForeachAndItemLabelImportTests
{
    private static Task<ImportDocument> Parse(string body, string preamble = "") =>
        new LatexParser().ParseTextAsync($"\\documentclass{{article}}\n\\usepackage{{tikz}}\n{preamble}\n\\begin{{document}}\n{body}\n\\end{{document}}");

    [Fact]
    public async Task A_loop_calling_a_macro_is_raw_LaTeX_kept_whole()
    {
        var doc = await Parse("Before.\n\n\\foreach \\tauval in {0.05,0.12,0.25}{\\diffusionframe{\\tauval}}\n\nAfter.",
            @"\newcommand{\diffusionframe}[1]{\begin{tikzpicture}\node {$#1$};\end{tikzpicture}}");

        doc.Elements.OfType<ImportLatexPassthrough>().Should().ContainSingle()
            .Which.LatexCode.Should().Be(@"\foreach \tauval in {0.05,0.12,0.25}{\diffusionframe{\tauval}}");
        doc.Elements.OfType<ImportParagraph>().Select(p => p.Text).Should().Equal("Before.", "After.");
    }

    [Fact]
    public async Task A_picture_written_in_a_loop_stays_in_it()
    {
        var doc = await Parse("\\foreach \\t in {1,2}{%\n  \\begin{tikzpicture}\\node {$\\t$};\\end{tikzpicture}\\quad\n}");

        doc.Elements.OfType<ImportTikzFigure>().Should().ContainSingle()
            .Which.Source.Should().StartWith(@"\foreach \t in {1,2}{%").And.Contain(@"\begin{tikzpicture}\node {$\t$};\end{tikzpicture}\quad");
    }

    [Fact]
    public async Task A_loop_inside_a_picture_is_the_pictures_own()
    {
        var doc = await Parse("\\begin{tikzpicture}\n\\foreach \\x in {0,1,2}{\\draw (\\x,0) circle (0.2);}\n\\end{tikzpicture}");

        var figure = doc.Elements.OfType<ImportTikzFigure>().Should().ContainSingle().Subject;
        figure.Source.Should().StartWith(@"\begin{tikzpicture}");
        doc.Elements.OfType<ImportLatexPassthrough>().Where(p => p is not ImportTikzFigure).Should().BeEmpty();
    }

    [Fact]
    public async Task A_loop_inside_a_definition_in_the_body_is_left_to_it()
    {
        var doc = await Parse("\\newcommand{\\mydots}{\\foreach \\x in {1,2}{\\x}}\nText.");

        doc.Elements.OfType<ImportLatexPassthrough>().Should().NotContain(p => p.LatexCode.StartsWith(@"\foreach"));
    }

    [Fact]
    public async Task An_items_own_label_is_kept()
    {
        var doc = await new LatexParser().ParseTextAsync("\\documentclass{beamer}\n\\begin{document}\n\\begin{frame}{F}\n\\begin{itemize}\n\\item[$\\blacksquare$] one\n\\item two\n\\end{itemize}\n\\end{frame}\n\\end{document}");

        var items = doc.Elements.OfType<ImportListItem>().ToList();
        items.Select(i => i.ListMarker).Should().Equal("$\\blacksquare$", null);
    }

    [Fact]
    public void The_list_block_carries_the_label_and_LaTeX_writes_it()
    {
        var mapped = LatexImportJobExecutor.MapElements([
            new ImportListItem { Order = 0, Text = "one", ListMarker = "$\\blacksquare$", ListGroup = 1 },
            new ImportListItem { Order = 1, Text = "two", ListGroup = 1 },
        ]).Single();
        var json = JsonSerializer.Serialize(mapped.content);
        json.Should().Contain("\"label\":\"$\\\\blacksquare$\"");

        var latex = new RenderService(null!, NullLogger<RenderService>.Instance).RenderBlockToLatex(new Block
        {
            Id = Guid.NewGuid(), DocumentId = Guid.NewGuid(), Type = "list", SortOrder = 1, Content = JsonDocument.Parse(json),
        }).Replace("\r\n", "\n");
        latex.Should().Contain("\\item[$\\blacksquare$] one\n\\item two");
    }

    [Fact]
    public void A_label_holding_a_bracket_is_braced()
    {
        var latex = new RenderService(null!, NullLogger<RenderService>.Instance).RenderBlockToLatex(new Block
        {
            Id = Guid.NewGuid(), DocumentId = Guid.NewGuid(), Type = "list", SortOrder = 1,
            Content = JsonDocument.Parse("""{"items":[{"text":"x","label":"[a]"}]}"""),
        });
        latex.Should().Contain("\\item[{[a]}] x");
    }

    [Theory]
    [InlineData(@"\setbeamertemplate{itemize item}{$\blacktriangleright$}", @"\ifdefined\setbeamertemplate\setbeamertemplate{itemize item}{$\blacktriangleright$}\fi")]
    [InlineData(@"\setbeamertemplate{navigation symbols}{}", @"\ifdefined\setbeamertemplate\setbeamertemplate{navigation symbols}{}\fi")]
    [InlineData(@"\setbeamertemplate{itemize items}[circle]", @"\ifdefined\setbeamertemplate\setbeamertemplate{itemize items}[circle]\fi")]
    [InlineData(@"\setbeamercolor{structure}{fg=teal}", @"\ifdefined\setbeamercolor\setbeamercolor{structure}{fg=teal}\fi")]
    public void A_decks_look_in_its_preamble_is_kept(string line, string kept)
    {
        var result = LatexPreambleExtractor.Extract($"\\documentclass{{beamer}}\n{line}\n% \\setbeamercolor{{alerted text}}{{fg=red}}\n\\begin{{document}}\n\\begin{{frame}}\\setbeamertemplate{{footline}}{{}}x\\end{{frame}}\n\\end{{document}}");

        result.CustomPreamble.Should().Be(kept, "the commented one and the frame's own stay out");
    }
}
