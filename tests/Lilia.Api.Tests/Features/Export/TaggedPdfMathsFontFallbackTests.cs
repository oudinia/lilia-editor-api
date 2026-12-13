using System.IO.Compression;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Interfaces;
using Lilia.Engines;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Lilia.Api.Tests.Features.Export;

/// <summary>
/// The accessible PDF's Unicode maths font (Latin Modern Math, 13 Dec 2026, Mohammed's screen-reader test) never costs a
/// document its PDF. A document that doesn't compile with it is compiled again without it, and
/// <c>Export:UnicodeMathFont=false</c> leaves it out. On real Postgres, with the LaTeX compile mocked.
/// </summary>
public class TaggedPdfMathsFontFallbackTests(TestDatabaseFixture fixture) : IntegrationTestBase(fixture)
{
    private const string MainTex = "\\documentclass{article}\n\\usepackage{amsmath}\n\\begin{document}\n\\[ \\sum_{n=1}^{\\infty} \\frac{1}{n^2} \\]\n\\end{document}\n";
    private static readonly byte[] Pdf = "%PDF-2.0 tagged"u8.ToArray();

    private static Stream Zip()
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        using (var w = new StreamWriter(zip.CreateEntry("main.tex").Open()))
            w.Write(MainTex);
        ms.Position = 0;
        return ms;
    }

    private (DocumentExportService Export, List<string> Compiled) Service(Func<string, (byte[], string?, IReadOnlyList<string>)> compile, IConfiguration? config = null)
    {
        var compiled = new List<string>();
        var latex = new Mock<ILaTeXExportService>();
        latex.Setup(l => l.ExportToZipAsync(It.IsAny<Guid>(), It.IsAny<LaTeXExportOptions>())).ReturnsAsync(Zip);
        var render = new Mock<ILaTeXRenderService>();
        render.Setup(r => r.RenderToPdfTolerantWithProblemsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<Func<string, Task>?>()))
            .Returns((string source, int _, string _, Func<string, Task>? _) => { compiled.Add(source); return Task.FromResult(compile(source)); });
        var export = new DocumentExportService(
            CreateDbContext(),
            new Mock<Lilia.Import.Interfaces.IDocxExportService>().Object,
            new Mock<IRenderService>().Object,
            latex.Object,
            render.Object,
            new Mock<IPreviewRenderService>().Object,
            new Mock<IStorageService>().Object,
            NullLogger<DocumentExportService>.Instance,
            config: config);
        return (export, compiled);
    }

    private async Task<Guid> AnEquation()
    {
        var owner = $"user-{Guid.NewGuid():N}";
        await SeedUserAsync(owner);
        var id = (await SeedDocumentAsync(owner, "Sums")).Id;
        await SeedBlockAsync(id, "equation", """{"source":"\\sum_{n=1}^{\\infty} \\frac{1}{n^2}","displayMode":true}""", 1);
        return id;
    }

    [Fact]
    public async Task The_accessible_PDF_sets_its_maths_in_Latin_Modern_Math()
    {
        var (export, compiled) = Service(_ => (Pdf, null, []));

        var (pdf, _, problems) = await export.ExportToPdfWithProblemsAsync(await AnEquation(), "tagged", null, false);

        pdf.Should().Equal(Pdf);
        problems.Should().BeEmpty();
        compiled.Should().ContainSingle().Which.Should().Contain(@"\setmathfont{Latin Modern Math}");
    }

    [Fact]
    public async Task A_document_that_stops_with_the_font_compiles_again_without_it()
    {
        var (export, compiled) = Service(source => TaggedPdf.HasUnicodeMaths(source)
            ? throw new LatexCompileException("LaTeX compilation failed:\n! Improper alphabetic constant.")
            : (Pdf, null, []));

        var (pdf, _, problems) = await export.ExportToPdfWithProblemsAsync(await AnEquation(), "tagged", null, false);

        pdf.Should().Equal(Pdf);
        problems.Should().BeEmpty();
        compiled.Should().HaveCount(2);
        compiled[1].Should().NotContain("unicode-math").And.Contain(@"\tagpdfsetup{float/here=true}");
    }

    [Fact]
    public async Task A_document_with_more_errors_with_the_font_keeps_the_result_without_it()
    {
        var withFont = "%PDF with errors"u8.ToArray();
        var (export, compiled) = Service(source => TaggedPdf.HasUnicodeMaths(source)
            ? (withFont, null, ["! Improper alphabetic constant."])
            : (Pdf, null, []));

        var (pdf, _, problems) = await export.ExportToPdfWithProblemsAsync(await AnEquation(), "tagged", null, false);

        pdf.Should().Equal(Pdf);
        problems.Should().BeEmpty();
        compiled.Should().HaveCount(2);
    }

    [Fact]
    public async Task The_setting_off_leaves_the_font_out()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Export:UnicodeMathFont"] = "false" }).Build();
        var (export, compiled) = Service(_ => (Pdf, null, []), config);

        await export.ExportToPdfWithProblemsAsync(await AnEquation(), "tagged", null, false);

        compiled.Should().ContainSingle().Which.Should().NotContain("unicode-math");
    }
}
