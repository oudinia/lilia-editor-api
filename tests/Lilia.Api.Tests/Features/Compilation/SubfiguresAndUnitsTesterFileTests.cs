using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Services;
using Lilia.Core.Blocks;
using Lilia.Core.Entities;
using Lilia.Engines;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.Compilation;

/// <summary>
/// The tester's file of 3 Dec 2026 (Fixtures/tester-files/epub-constructs-2026-12-03.tex): a figure of two TikZ
/// sub-figures, each with its \caption, didn't draw ("Environment subfigure undefined" in the editor, a placeholder in
/// the EPUB), because the picture's own compile never loaded subcaption; and a threeparttable's note
/// "Measured at 20\,\textdegree C." printed its backslashes in the PDF and "20 ° C" in the EPUB.
/// </summary>
public class SubfiguresAndUnitsTesterFileTests
{
    internal static string TesterFile =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tester-files", "epub-constructs-2026-12-03.tex"));

    internal static Block SubfigureFigure(Document doc) =>
        doc.Blocks.Single(b => b.Type == "figure" && TikzFigure.Source(b.Content.RootElement)!.Contains(@"\begin{subfigure}"));

    private static Block Table(Document doc) => doc.Blocks.Single(b => b.Type == "table");

    // ── import ──

    [Fact]
    public async Task The_sub_figures_import_as_one_tikz_figure_whose_source_keeps_both_subfigures()
    {
        var doc = await TikzFigureTests.ImportAsync(TesterFile);
        var c = SubfigureFigure(doc).Content.RootElement;
        c.GetProperty("kind").GetString().Should().Be("tikz");
        c.GetProperty("caption").GetString().Should().Be("Two shapes as sub-figures.");
        var source = c.GetProperty("source").GetString()!;
        source.Should().Contain(@"\caption{A square.}").And.Contain(@"\caption{A circle.}").And.Contain(@"\hfill");
        source.Should().NotContain("Two shapes");
    }

    [Fact]
    public async Task The_table_keeps_its_numbers_and_its_notes_LaTeX()
    {
        var doc = await TikzFigureTests.ImportAsync(TesterFile);
        var c = Table(doc).Content.RootElement;
        c.GetProperty("rows")[0].EnumerateArray().Select(e => e.GetString()).Should().Equal("A", "1.20", "0.5");
        var headers = c.GetProperty("headers");
        headers[1].GetProperty("note").GetString().Should().Be(@"Measured at 20\,\textdegree C.");
        headers[2].GetProperty("content").GetString().Should().Be(@"Error (\%)");
    }

    // ── the picture's own compile ──

    [Fact]
    public void A_source_with_sub_figures_is_compiled_with_subcaption_as_a_figure()
    {
        var source = "\\begin{subfigure}{0.45\\textwidth}\n\\begin{tikzpicture}\\draw (0,0) rectangle (1,1);\\end{tikzpicture}\n\\caption{A square.}\n\\end{subfigure}";
        var full = TikzFigureService.BuildStandalone(new Document { Id = Guid.NewGuid(), Title = "T" }, source, true, out var start);

        full.Should().Contain(@"\usepackage{subcaption}").And.Contain(@"\captionsetup{type=figure}").And.Contain("{standalone}");
        TikzFigureService.DumpPart(full).Should().Contain(@"\usepackage{subcaption}", "it is part of the precompiled format's preamble");
        full.Split('\n')[start - 1].Should().Be(@"\begin{subfigure}{0.45\textwidth}", "an error's line still points into the figure's own source");

        var plain = TikzFigureService.BuildStandalone(new Document { Id = Guid.NewGuid(), Title = "T" },
            @"\begin{tikzpicture}\draw (0,0) -- (1,1);\end{tikzpicture}", true, out _);
        plain.Should().NotContain("subcaption").And.NotContain("captionsetup").And.Contain("varwidth", "a picture without sub-figures compiles as before");
    }

    [Theory]
    [InlineData(@"\begin{subtable}{0.4\linewidth}x\end{subtable}", "table")]
    [InlineData(@"\subcaptionbox{A}{x}", "figure")]
    [InlineData(@"\begin{tikzpicture}\end{tikzpicture}", null)]
    public void The_sub_caption_type_is_the_float_its_sub_captions_belong_to(string source, string? type) =>
        TikzFigureService.SubCaptionType(source).Should().Be(type);

    [Trait("Category", "RequiresTeX")]
    [Fact]
    public async Task The_sub_figures_draw_as_one_svg()
    {
        var doc = await TikzFigureTests.ImportAsync(TesterFile);
        var r = await TikzFigureTests.Service().RenderAsync(doc, SubfigureFigure(doc), "tests");
        r.Error.Should().BeNull(r.Error?.Message);
        var svg = Encoding.UTF8.GetString(r.Svg!);
        svg.Should().Contain("<svg").And.Contain("</svg>");
    }

    // ── the PDF ──

    [Fact]
    public void A_cell_keeps_its_thin_spaces_and_text_symbols()
    {
        LatexText.EscapeCell(@"Measured at 20\,\textdegree C.").Should().Be(@"Measured at 20\,\textdegree C.");
        LatexText.EscapeCell(@"5\;\textmu m, \textpm 2\,\%").Should().Be(@"5\;\textmu m, \textpm 2\,\%");
        LatexText.EscapeCell(@"\textdegree{}C").Should().Be(@"\textdegree{}C", "the empty group is the symbol's, not braces to print");
        LatexText.EscapeCell(@"\textdegreeC \nosuch{x}").Should().Be(@"\textbackslash{}textdegreeC \textbackslash{}nosuch\{x\}", "anything else is still printed as written");
    }

    [Fact]
    public async Task The_table_note_is_written_as_LaTeX_not_as_its_backslashes()
    {
        var doc = await TikzFigureTests.ImportAsync(TesterFile);
        var tex = new LaTeXExportService(context: null!, storageService: null!, logger: NullLogger<LaTeXExportService>.Instance)
            .BuildSingleFileLatex(doc, doc.Blocks.ToList(), [], new LaTeXExportOptions());
        tex.Should().Contain(@"\item[a] Measured at 20\,\textdegree C.").And.NotContain(@"20\textbackslash{}");
    }

    [Trait("Category", "RequiresTeX")]
    [Fact]
    public async Task The_whole_file_compiles_to_a_pdf()
    {
        var doc = await TikzFigureTests.ImportAsync(TesterFile);
        var tex = new LaTeXExportService(context: null!, storageService: null!, logger: NullLogger<LaTeXExportService>.Instance)
            .BuildSingleFileLatex(doc, doc.Blocks.ToList(), [], new LaTeXExportOptions());
        var pdf = await new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance).RenderToPdfAsync(tex);
        Encoding.ASCII.GetString(pdf, 0, 4).Should().Be("%PDF");
    }

    // ── the EPUB's text ──

    private static readonly EpubV2InlineParser Inline = new(new EpubV2Catalog([], [], [], [], [], []));

    private static string Text(string latex) =>
        string.Concat(Inline.Parse(latex).Select(n => n is EpubV2InlineText t ? t.Text : "?"));

    [Theory]
    [InlineData(@"Measured at 20\,\textdegree C.", "Measured at 20 °C.")]
    [InlineData(@"20\textdegree{} C", "20° C")]
    [InlineData(@"5\,\textmu m and \S 2", "5 µm and §2")]
    [InlineData(@"\LaTeX is", "LaTeX is")]
    public void A_symbol_swallows_the_space_after_it_as_TeX_does(string latex, string text) =>
        Text(latex).Should().Be(text);
}
