using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Engines;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// The import fixes of 11 Dec 2026 (ImportFidelityTests) through the real import route, then out again: the LaTeX the PDF is
/// compiled from (RenderService), the .tex export (LaTeXExportService) and its README, and the document's references as the
/// editor reads them. What the import now keeps must come back out as the source wrote it.
/// </summary>
public class ImportFidelityRoundTripTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public ImportFidelityRoundTripTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private string _user = "";
    private Guid _session;

    private static string Blog(string slug) => BlogExamples.Latex(BlogExamples.Find(slug)!);

    internal const string DrawnFigure = """
        \documentclass{article}
        \usepackage{xcolor}
        \begin{document}
        See Figure~\ref{fig:placeholder}.
        \begin{figure}[htbp]
          \centering
          \textcolor{gray!35}{\rule{0.6\textwidth}{4cm}}
          \caption{A placeholder drawn with a rule.}
          \label{fig:placeholder}
        \end{figure}
        \end{document}
        """;

    internal const string BcancelGroup = """
        \documentclass{article}
        \usepackage{siunitx}
        \usepackage{cancel}
        \begin{document}
        Forward stroke: \qty[per-mode=power]{2}{\cancel\metre\per\second}

        Back stroke, power form kept:
        {\let\cancel\bcancel \qty[per-mode=power]{2}{\cancel\metre\per\second}}

        Back stroke, written directly: \qty[per-mode=power]{2}{\bcancel\metre\per\second}
        \end{document}
        """;

    private sealed record Imported(Document Doc, List<Block> Blocks, string Render, string Export);

    private async Task<Imported> ImportAsync(string source, string fileName = "main.tex")
    {
        var user = _user = $"fid-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(user);
        using var client = CreateClientAs(user);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(source));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/x-tex");
        form.Add(file, "file", fileName);
        var res = await client.PostAsync("/api/lilia/imports/latex?autoFinalize=true", form);
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        var sessionId = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("sessionId").GetGuid();
        _session = sessionId;

        Guid? docId = null;
        for (var i = 0; i < 120 && docId is null; i++)
        {
            await using var db0 = Fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<LiliaDbContext>();
            var s = await db0.ImportReviewSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sessionId);
            if (s?.Status == "imported" && s.DocumentId.HasValue) docId = s.DocumentId; else await Task.Delay(500);
        }
        docId.Should().NotBeNull("the import finishes");

        using var scope = Fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
        var doc = await db.Documents.AsNoTracking().Include(d => d.Blocks).Include(d => d.BibliographyEntries).FirstAsync(d => d.Id == docId);
        var blocks = doc.Blocks.OrderBy(b => b.SortOrder).ToList();
        var export = new LaTeXExportService(db, null!, NullLogger<LaTeXExportService>.Instance)
            .BuildSingleFileLatex(doc, blocks, doc.BibliographyEntries.ToList(), new LaTeXExportOptions());
        var render = await scope.ServiceProvider.GetRequiredService<IRenderService>().RenderToLatexAsync(doc.Id);
        _out.WriteLine($"title: {doc.Title}\npreamble:\n{doc.CustomPreamble}\n---");
        foreach (var b in blocks) _out.WriteLine($"{b.SortOrder} {b.Type}: {b.Content.RootElement.GetRawText()}");
        return new Imported(doc, blocks, render, export);
    }

    private static string Body(string latex) => latex[latex.IndexOf(@"\begin{document}", StringComparison.Ordinal)..];

    [Fact]
    public async Task Ties_come_back_as_ties()
    {
        var (_, _, render, export) = await ImportAsync(Blog("prism-export-main"));

        foreach (var latex in new[] { render, export })
        {
            latex.Should().Contain(@"Table~\ref{tab:errors}").And.Contain(@"Eq.~\eqref{eq:scheme}").And.Contain(@"solution~\eqref{eq:exact}");
            Body(latex).Should().NotContain("textasciitilde", "a tie is not a printed tilde");
        }
    }

    [Fact]
    public async Task A_drawn_figure_comes_back_with_its_drawing_caption_and_label()
    {
        var (_, blocks, render, export) = await ImportAsync(DrawnFigure);

        var figure = blocks.Single(b => b.Type is "figure" or "image");
        Lilia.Core.Blocks.TikzFigure.IsTikz(figure.Content.RootElement).Should().BeTrue();
        foreach (var latex in new[] { render, export })
        {
            var flat = Regex.Replace(latex, @"\s+", "");
            flat.Should().Contain(@"\begin{figure}[htbp]\centering\textcolor{gray!35}{\rule{0.6\textwidth}{4cm}}\caption{Aplaceholderdrawnwitharule.}\label{fig:placeholder}\end{figure}");
        }
    }

    [Fact]
    public async Task A_paragraphs_boxes_and_spacing_come_back()
    {
        var (doc, _, render, export) = await ImportAsync(Blog("xrightarrow-spacing-fix"));

        doc.CustomPreamble.Should().Contain(@"\setlength{\fboxsep}{0pt}");
        foreach (var latex in new[] { render, export })
        {
            latex.Should().Contain(@"\fbox{$x \xRightarrow[ABCDE]{FGHIJ} y$}\qquad Lower label raised:");
            latex.Should().Contain(@"\fbox{$\mathop{\Longrightarrow}\limits^x_x$}");
            latex.Should().Contain(@"\medskip");
        }
    }

    [Fact]
    public async Task A_group_with_a_local_let_comes_back_in_place()
    {
        var (doc, _, render, export) = await ImportAsync(BcancelGroup);

        (doc.CustomPreamble ?? "").Should().NotContain(@"\let\cancel\bcancel");
        foreach (var latex in new[] { render, export })
        {
            latex[..latex.IndexOf(@"\begin{document}", StringComparison.Ordinal)].Should().NotContain(@"\let\cancel\bcancel");
            latex.Should().Contain(@"{\let\cancel\bcancel \qty[per-mode=power]{2}{\cancel\metre\per\second}}");
            latex.IndexOf("Forward stroke", StringComparison.Ordinal).Should().BeLessThan(latex.IndexOf(@"\let\cancel\bcancel", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task An_inline_thebibliography_is_the_documents_references_in_its_order()
    {
        var (doc, _, _, _) = await ImportAsync(Blog("prism-export-main"));

        await using var db = Fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<LiliaDbContext>();
        var withBlocks = await db.Documents.AsNoTracking().Include(d => d.Blocks).Include(d => d.BibliographyEntries).FirstAsync(d => d.Id == doc.Id);
        Lilia.Api.Controllers.LaTeXRenderController.MissingCitations(withBlocks).Should().BeEmpty();

        // What the editor reads for its citation chips: the document and its bibliography list.
        using var client = CreateClientAs(_user);
        var list = JsonDocument.Parse(await client.GetStringAsync($"/api/documents/{doc.Id}/bibliography")).RootElement;
        list.EnumerateArray().Select(e => e.GetProperty("citeKey").GetString()).Should().Equal("carslaw1959", "strang2007");
        var full = JsonDocument.Parse(await client.GetStringAsync($"/api/documents/{doc.Id}")).RootElement;
        full.GetProperty("bibliography").EnumerateArray().Select(e => e.GetProperty("citeKey").GetString()).Should().Equal("carslaw1959", "strang2007");
    }

    [Fact]
    public async Task The_readme_lists_what_main_tex_loads()
    {
        var (doc, _, _, _) = await ImportAsync(Blog("prism-export-main"));

        using var scope = Fixture.Factory.Services.CreateScope();
        var service = ActivatorUtilities.CreateInstance<LaTeXExportService>(scope.ServiceProvider);
        await using var zip = await service.ExportToZipAsync(doc.Id, new LaTeXExportOptions());
        using var archive = new ZipArchive(zip);
        string Read(string name)
        {
            using var r = new StreamReader(archive.Entries.Single(e => e.FullName.EndsWith(name, StringComparison.Ordinal)).Open());
            return r.ReadToEnd();
        }
        var main = Read("main.tex");
        var readme = Read("README.txt");
        _out.WriteLine(readme);

        var loaded = LaTeXExportService.LoadedPackages(main);
        loaded.Should().HaveCountGreaterThan(5);
        readme.Should().Contain($"Packages loaded by main.tex ({loaded.Count}): {string.Join(", ", loaded)}");
        readme.Should().NotContain("amsmath, amssymb, graphicx, hyperref, booktabs\n");
    }

    [Fact]
    public async Task The_review_renders_equations_with_the_sources_own_macros()
    {
        await ImportAsync("""
            \documentclass{article}
            \newcommand{\R}{\mathbb{R}}
            \DeclareMathOperator{\Var}{Var}
            \begin{document}
            Let $x \in \R$ and $\Var(X) = 1$.
            \end{document}
            """);

        using var client = CreateClientAs(_user);
        var res = await client.GetAsync($"/api/lilia/import-review/sessions/{_session}/math-macros");
        res.IsSuccessStatusCode.Should().BeTrue();
        var macros = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("macros");
        macros.GetProperty(@"\R").GetString().Should().Be(@"\mathbb{R}");
        macros.TryGetProperty(@"\Var", out _).Should().BeTrue();

        var stranger = $"fid-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(stranger);
        using var other = CreateClientAs(stranger);
        (await other.GetAsync($"/api/lilia/import-review/sessions/{_session}/math-macros")).StatusCode
            .Should().Be(System.Net.HttpStatusCode.NotFound, "another account's review is not found");
    }

    [Fact]
    public async Task The_reviews_coverage_does_not_call_a_kept_drawings_commands_unsupported()
    {
        // 11 Dec 2026, Grok: "\rule (3) and \textcolor (2) as Unsupported even though the figure is kept and drawn".
        var (_, blocks, render, _) = await ImportAsync(ImportReviewDrawnFigureTests.Bars);

        using var client = CreateClientAs(_user);
        var res = await client.GetAsync($"/api/lilia/import-review/sessions/{_session}/coverage");
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        var tokens = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("tokens").EnumerateArray()
            .ToDictionary(t => t.GetProperty("name").GetString()!, t => (Level: t.GetProperty("coverageLevel").GetString(), Count: t.GetProperty("count").GetInt32()));
        _out.WriteLine(string.Join(", ", tokens.Select(t => $"{t.Key}:{t.Value.Level}:{t.Value.Count}")));

        tokens.Should().NotContainKey("rule");
        if (tokens.TryGetValue("textcolor", out var textcolor) && textcolor.Level is "unsupported" or "none")
            textcolor.Count.Should().Be(1, "only the paragraph's own \\textcolor is outside the drawing");
        // The drawing itself is untouched: its source and label reach the LaTeX.
        Lilia.Core.Blocks.TikzFigure.IsTikz(blocks.Single(b => b.Type == "figure").Content.RootElement).Should().BeTrue();
        render.Should().Contain(@"\rule{1cm}{3cm}").And.Contain(@"\label{fig:bars}");
    }

    public static TheoryData<string> Compiled => new() { "prism", "drawn", "xrightarrow", "bcancel" };

    [Theory]
    [MemberData(nameof(Compiled))]
    [Trait("Category", "RequiresTeX")]
    public async Task The_copy_compiles(string which)
    {
        var source = which switch
        {
            "prism" => Blog("prism-export-main"),
            "drawn" => DrawnFigure,
            "xrightarrow" => Blog("xrightarrow-spacing-fix"),
            _ => BcancelGroup,
        };
        var (doc, _, _, _) = await ImportAsync(source);
        using var client = CreateClientAs(_user);
        var res = await client.GetAsync($"/api/documents/{doc.Id}/export/pdf?engine=pdflatex");
        var problems = res.Headers.TryGetValues("X-Compile-Problem-Lines", out var v) ? Uri.UnescapeDataString(v.First()) : "";
        var body = res.IsSuccessStatusCode ? "" : await res.Content.ReadAsStringAsync();
        _out.WriteLine($"pdf: {(int)res.StatusCode}; problems: {problems}; {body}");
        res.StatusCode.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty();
    }
}
