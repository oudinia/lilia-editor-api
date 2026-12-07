using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Engines;
using Lilia.Import.Interfaces;
using Lilia.Import.Models;
using Lilia.Import.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// The 5 December 2026 TeX Stack Exchange tests (launch-bot #313 and the 5 Dec report), the parts that need no database
/// or TeX: biblatex-chicago with an embedded .bib (770389) and a preamble macro used in table cells (770375). Each source
/// goes the way the upload takes it: parsed, mapped to blocks, its preamble kept on the document, rendered to LaTeX.
/// </summary>
public class TexSe1205ImportTests(ITestOutputHelper output)
{
    // TeX SE 770389, the asker's MWE.
    internal const string ChicagoMwe = """
        \documentclass{article}

        \usepackage{filecontents}
        \usepackage[authordate,backend=biber]{biblatex-chicago}

        \addbibresource{refs-mwe.bib}

        \begin{filecontents}{refs-mwe.bib}
          @article{Other2021,
            author={A. N. Other and B. O. Extra},
            title={Some title},
            journal={Nature},
            volume={2},
            pages={4-5},
            year={2021}
          }
          @article{Bloggs2022,
            author={J. Bloggs},
            title={Some title},
            journal={Science},
            volume={3},
            pages={5-6},
            year={2022}
          }
          @article{Extra2023,
            author={B. O. Extra and A. N. Other and J. Bloggs},
            title={Some title},
            journal={Nature},
            volume={4},
            pages={6-7},
            year={2023}
          }
        \end{filecontents}

        \begin{document}
        \textcite{Other2021,Bloggs2022,Extra2023}
        \printbibliography
        \end{document}
        """;

    private static int _order;

    private static async Task<(ImportDocument Doc, Document Document)> ImportAsync(string tex)
    {
        var parsed = await new LatexParser().ParseTextAsync(tex, new LatexImportOptions
        {
            ExtractDocumentTitle = true,
            ConvertEquationEnvironments = true,
            ConvertDisplayMath = true,
        });
        var preamble = LatexPreambleExtractor.Extract(tex);
        var doc = new Document
        {
            Id = Guid.NewGuid(), Title = "TeX SE", OwnerId = "u", Language = "en", PaperSize = "a4",
            FontFamily = "serif", FontSize = 10, LatexDocumentClass = preamble.DocumentClass ?? "article",
            LatexPackages = preamble.PackagesJson, CustomPreamble = preamble.CustomPreamble,
            BibliographyEntries = new List<BibliographyEntry>(), CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow,
        };
        doc.Blocks = LatexImportJobExecutor.MapElements(parsed.Elements).Select(b => new Block
        {
            Id = Guid.NewGuid(), Type = b.type, SortOrder = _order++, Document = doc, DocumentId = doc.Id,
            Content = JsonDocument.Parse(JsonSerializer.Serialize(b.content)),
        }).ToList();
        return (parsed, doc);
    }

    private static string Render(Document doc) => new RenderService(null!, NullLogger<RenderService>.Instance).RenderToLatex(doc);

    // ── 770389: biblatex-chicago ──

    [Fact]
    public async Task Biblatex_chicago_is_biblatex_so_natbib_is_not_loaded_beside_it()
    {
        var (_, doc) = await ImportAsync(ChicagoMwe);
        var tex = Render(doc);
        output.WriteLine(tex);

        tex.Should().NotContain("biblatex-chicago", "it loads biblatex, which clashes with the natbib the export loads (\\bibhang already defined)");
        tex.Should().NotContain(@"\addbibresource");
    }

    [Fact]
    public async Task The_embedded_bib_becomes_the_documents_bibliography_and_prints()
    {
        var (parsed, doc) = await ImportAsync(ChicagoMwe);

        var bib = doc.Blocks.Single(b => b.Type == "bibliography");
        BibliographyBlocks.BibTeX(doc.Blocks).Select(e => e.CiteKey).Should().Equal("Other2021", "Bloggs2022", "Extra2023");
        bib.SortOrder.Should().Be(doc.Blocks.Max(b => b.SortOrder), "where \\printbibliography was, at the end");

        var tex = Render(doc);
        tex.Should().Contain(@"\citet{Other2021,Bloggs2022,Extra2023}", "Lilia keeps citations in the natbib form");
        tex.Should().Contain("Bloggs").And.Contain("Science", "the references print");
        tex.Should().NotContain(@"\begin{filecontents}").And.NotContain("@article", "the .bib is not text in the body");
        parsed.Elements.OfType<ImportParagraph>().Should().NotContain(p => p.Text.Contains("@article"));
    }

    /// <summary>The document compiled as the preview compiles it: LaTeX's error lines, and the PDF's text.</summary>
    private async Task<(IReadOnlyList<string> Problems, string Text)> CompileAsync(Document doc)
    {
        var (pdf, _, problems) = await new LaTeXRenderService(NullLogger<LaTeXRenderService>.Instance)
            .RenderToPdfTolerantWithProblemsAsync(Render(doc), timeout: 120);
        var path = Path.Combine(Path.GetTempPath(), $"texse1205-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(path, pdf);
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("pdftotext", $"{path} -") { RedirectStandardOutput = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            output.WriteLine(string.Join("\n", problems) + "\n---\n" + text);
            return (problems, text);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_imported_document_compiles_with_its_citations_and_references()
    {
        var (_, doc) = await ImportAsync(ChicagoMwe);
        var (problems, text) = await CompileAsync(doc);

        problems.Should().NotContain(l => l.StartsWith('!'), "no \\bibhang or natbib clash");
        text.Should().Contain("Bloggs").And.Contain("Science").And.NotContain("?", "the citation and the references print");
    }

    [Fact]
    public async Task Diagnostics_say_what_changes_instead_of_a_clean_parse()
    {
        var (parsed, _) = await ImportAsync(ChicagoMwe);

        parsed.Warnings.Should().Contain(w => w.Message.Contains("biblatex-chicago") && w.Message.Contains("BibTeX"),
            "the PDF's citations and references are not in biblatex-chicago's style");
    }

    [Fact]
    public async Task A_plain_biblatex_import_with_filecontents_keeps_its_references_too()
    {
        var tex = ChicagoMwe.Replace(@"\usepackage[authordate,backend=biber]{biblatex-chicago}", @"\usepackage[backend=biber,style=authoryear]{biblatex}");
        var (_, doc) = await ImportAsync(tex);

        BibliographyBlocks.BibTeX(doc.Blocks).Should().HaveCount(3);
        Render(doc).Should().NotContain(@"{biblatex}");
    }

    [Fact]
    public async Task A_filecontents_that_is_not_a_bib_is_left_as_it_was()
    {
        var tex = "\\documentclass{article}\n\\begin{filecontents*}{data.csv}\na,b\n1,2\n\\end{filecontents*}\n\\begin{document}\nText.\n\\end{document}";
        var (_, doc) = await ImportAsync(tex);

        doc.Blocks.Should().NotContain(b => b.Type == "bibliography");
    }

    [Theory]
    [InlineData("biblatex", true)]
    [InlineData("biblatex-chicago", true)]
    [InlineData("natbib", true)]
    [InlineData("biblatex2", false)]
    [InlineData("hyperref", false)]
    public void A_biblatex_wrapper_is_a_citation_package(string name, bool expected)
        => LaTeXPreamble.IsCitationPackage(name).Should().Be(expected);

    // ── 770375: a preamble macro in a table cell ──

    private const string MacroTable = """
        \documentclass{article}
        \newcommand{\colvalue}[2][]{\textbf{#2}\,(#1)}
        \newcommand{\unitcell}{kg}
        \edef\tmp{seven}
        \begin{document}
        Before \colvalue[query=foo]{one}.

        \begin{tabular}{ll}
        Name & Value \\
        A & \colvalue[query=qux]{two} \\
        B & 3 \unitcell \\
        C & \tmp \\
        \end{tabular}
        \end{document}
        """;

    [Fact]
    public async Task A_preamble_macro_in_a_table_cell_stays_LaTeX_as_in_a_paragraph()
    {
        var (_, doc) = await ImportAsync(MacroTable);
        var tex = Render(doc);
        output.WriteLine(tex);

        tex.Should().Contain(@"Before \colvalue[query=foo]{one}.", "a paragraph keeps it");
        tex.Should().Contain(@"\colvalue[query=qux]{two}", "a cell keeps it too");
        tex.Should().Contain(@"\unitcell");
        tex.Should().Contain(@"C & \tmp", "an \\edef'd macro too");
        tex.Should().Contain(@"\edef\tmp{seven}", "its definition is kept");
        tex.Should().NotContain(@"\textbackslash{}colvalue").And.NotContain(@"\textbackslash{}unitcell");
    }

    [Fact]
    public void A_cell_keeps_only_the_documents_own_commands_and_only_with_safe_arguments()
    {
        var own = LatexText.CommandsDefinedIn("\\newcommand{\\colvalue}[2][]{#2}\n\\edef\\tmp{x}\n\\NewDocumentCommand\\pair{mm}{#1,#2}");
        own.Should().BeEquivalentTo(["colvalue", "tmp", "pair"]);

        LatexText.EscapeCell(@"\colvalue[query=qux]{two} and \tmp", own).Should().Be(@"\colvalue[query=qux]{two} and \tmp");
        LatexText.EscapeCell(@"\pair{$x$}{\textbf{y}}", own).Should().Be(@"\pair{$x$}{\textbf{y}}");
        LatexText.EscapeCell(@"\colvalue{a & b}", own).Should().StartWith(@"\textbackslash{}colvalue", "an argument that would break the row is text");
        LatexText.EscapeCell(@"\colvalue{\def\x{1}}", own).Should().StartWith(@"\textbackslash{}colvalue");
        LatexText.EscapeCell(@"\other{two}", own).Should().StartWith(@"\textbackslash{}other", "only what the document defines");
        LatexText.EscapeCell(@"\colvalue[query=qux]{two}").Should().StartWith(@"\textbackslash{}", "without the document, as before");
        LatexText.HeaderCell(@"\tmp", own).Should().Be(@"\textbf{\tmp}");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_table_with_the_preamble_macros_compiles_to_what_they_print()
    {
        var (_, doc) = await ImportAsync(MacroTable);
        var (problems, text) = await CompileAsync(doc);

        problems.Should().NotContain(l => l.StartsWith('!'));
        text.Should().Contain("two").And.Contain("(query=qux)").And.Contain("3 kg").And.Contain("seven").And.NotContain("colvalue");
    }
}
