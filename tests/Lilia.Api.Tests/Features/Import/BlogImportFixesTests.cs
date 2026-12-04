using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// The LaTeX import bugs the blog's examples found (3 Dec 2026), as synthetic fixtures through the real import route and
/// the real LaTeX export: a \foreach loop calling a macro of the preamble (the Fick example), a Beamer deck's item labels
/// and its itemize template (the overlay decks), and an article's \maketitle beside its title block.
/// </summary>
public class BlogImportFixesTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public BlogImportFixesTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    internal static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tester-files", name));

    private string _user = "";

    /// <summary>The PDF through the API's own route, as the editor's preview asks for it, with the problems LaTeX went past.</summary>
    private async Task<(System.Net.HttpStatusCode Status, string Problems, string Body)> PdfAsync(Guid docId)
    {
        using var client = CreateClientAs(_user);
        var res = await client.GetAsync($"/api/documents/{docId}/export/pdf?engine=pdflatex");
        var problems = res.Headers.TryGetValues("X-Compile-Problem-Lines", out var v) ? Uri.UnescapeDataString(v.First()) : "";
        var body = res.IsSuccessStatusCode ? "" : await res.Content.ReadAsStringAsync();
        _out.WriteLine($"pdf route: {(int)res.StatusCode}; problems: {problems}; {body}");
        return (res.StatusCode, problems, body);
    }

    private async Task<(Document Doc, List<Block> Blocks, string Latex)> ImportAsync(string fileName)
    {
        var user = _user = $"blog-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(user);
        using var client = CreateClientAs(user);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(Fixture(fileName)));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/x-tex");
        form.Add(file, "file", fileName);
        var res = await client.PostAsync("/api/lilia/imports/latex?autoFinalize=true", form);
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        var sessionId = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("sessionId").GetGuid();

        Guid? docId = null;
        for (var i = 0; i < 120 && docId is null; i++)
        {
            await using var db0 = base.Fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<LiliaDbContext>();
            var s = await db0.ImportReviewSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sessionId);
            if (s?.Status == "imported" && s.DocumentId.HasValue) docId = s.DocumentId; else await Task.Delay(500);
        }
        docId.Should().NotBeNull("the import finishes");

        await using var db = base.Fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<LiliaDbContext>();
        var doc = await db.Documents.AsNoTracking().Include(d => d.Blocks).Include(d => d.BibliographyEntries).FirstAsync(d => d.Id == docId);
        var blocks = doc.Blocks.OrderBy(b => b.SortOrder).ToList();
        var latex = new LaTeXExportService(db, null!, NullLogger<LaTeXExportService>.Instance)
            .BuildSingleFileLatex(doc, blocks, doc.BibliographyEntries.ToList(), new LaTeXExportOptions());
        _out.WriteLine($"title: {doc.Title}");
        _out.WriteLine($"preamble:\n{doc.CustomPreamble}\n---");
        foreach (var b in blocks) _out.WriteLine($"{b.SortOrder} {b.Type}: {b.Content.RootElement.GetRawText()}");
        return (doc, blocks, latex);
    }

    private static string Text(Block b, string field = "text") =>
        b.Content.RootElement.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";

    [Fact]
    public async Task A_loop_calling_a_preamble_macro_is_kept_whole_with_the_macro()
    {
        var (doc, blocks, latex) = await ImportAsync("blog-foreach-macro-2026-12-04.tex");

        doc.CustomPreamble.Should().Contain(@"\newcommand{\timeframe}[1]").And.Contain(@"\newcommand{\frameonly}[1]");
        blocks.Select(b => b.Content.RootElement.GetRawText()).Should().NotContain(t => t.Contains("in 0.05"),
            "the loop is not a paragraph without its braces");
        latex.Should().Contain(@"\foreach \tauval in {0.05,0.12,0.25,0.50}{\timeframe{\tauval}\par}");
        latex.Should().Contain(@"\foreach \t in {1,2}{%").And.Contain(@"\begin{tikzpicture}\frameonly{\t}\end{tikzpicture}\quad");
        latex.IndexOf("One frame per time.", StringComparison.Ordinal).Should().BeLessThan(latex.IndexOf(@"\foreach \tauval", StringComparison.Ordinal));
        latex.IndexOf(@"\foreach \t in", StringComparison.Ordinal).Should().BeLessThan(latex.IndexOf("After the frames.", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_loops_copy_compiles()
    {
        var (doc, _, _) = await ImportAsync("blog-foreach-macro-2026-12-04.tex");
        var (status, problems, body) = await PdfAsync(doc.Id);
        status.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty();
    }

    [Fact]
    public async Task A_decks_item_labels_and_its_itemize_template_are_kept()
    {
        var (doc, blocks, latex) = await ImportAsync("blog-beamer-item-labels-2026-12-04.tex");

        doc.CustomPreamble.Should().Contain(@"\ifdefined\setbeamertemplate\setbeamertemplate{itemize item}{$\blacktriangleright$}\fi");
        latex.Should().Contain(@"\setbeamertemplate{itemize item}{$\blacktriangleright$}");
        latex.Should().Contain("\\item[$\\blacksquare$] the first point \\pause\n\\item[$\\blacksquare$] the second point");
        latex.Should().Contain("\\item a plain point", "an item without its own label keeps the deck's");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_decks_copy_compiles()
    {
        var (doc, _, _) = await ImportAsync("blog-beamer-item-labels-2026-12-04.tex");
        var (status, problems, body) = await PdfAsync(doc.Id);
        status.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty();
    }

    [Fact]
    public async Task An_article_with_maketitle_prints_its_title_once()
    {
        // Not reproduced on 4 Dec 2026 (one \maketitle, a one-page PDF); kept as a guard for the report.
        var (_, blocks, latex) = await ImportAsync("blog-article-maketitle-2026-12-04.tex");

        blocks.Count(b => b.Type == "title").Should().Be(1);
        System.Text.RegularExpressions.Regex.Matches(latex, @"\\maketitle\b").Count.Should().Be(1);
        latex.Should().NotContain(@"\begin{titlepage}");
    }
}
