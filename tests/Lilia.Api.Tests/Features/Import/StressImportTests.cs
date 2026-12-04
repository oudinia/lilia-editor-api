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
/// The tester's stress batch (4 Dec 2026), as synthetic fixtures through the real import route and the real LaTeX export:
/// engine branches in the body (iftex's \ifPDFTeX, \iftutex, \ifXeTeX, \ifLuaTeX) with CJK, Arabic and Hebrew in them,
/// and combining-mark entities; an Arabic document's language switches; a remark holding a minipage holding an enumerate
/// holding an align; a title with $\times$.
/// </summary>
public class StressImportTests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;

    public StressImportTests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    internal static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "tester-files", name));

    private string _user = "";

    /// <summary>The PDF through the API's own route, as the editor's preview asks for it, with the problems LaTeX went past.</summary>
    private async Task<(System.Net.HttpStatusCode Status, string Problems, string Body)> PdfAsync(Guid docId)
    {
        using var client = CreateClientAs(_user);
        var res = await client.GetAsync($"/api/documents/{docId}/export/pdf");
        var problems = res.Headers.TryGetValues("X-Compile-Problem-Lines", out var v) ? Uri.UnescapeDataString(v.First()) : "";
        var body = res.IsSuccessStatusCode ? "" : await res.Content.ReadAsStringAsync();
        _out.WriteLine($"pdf route: {(int)res.StatusCode}; problems: {problems}; {body}");
        return (res.StatusCode, problems, body);
    }

    private async Task<(Document Doc, List<Block> Blocks, string Latex)> ImportAsync(string fileName)
    {
        var user = _user = $"stress-{Guid.NewGuid():N}"[..20];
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
    public async Task Engine_branches_keep_the_one_Lilia_compiles_and_the_marks_are_characters()
    {
        var (_, blocks, whole) = await ImportAsync("stress-engine-branches-2026-12-04.tex");
        var latex = whole[whole.IndexOf(@"\begin{document}", StringComparison.Ordinal)..]; // Lilia's own preamble uses \ifPDFTeX
        var all = string.Join("\n", blocks.Select(b => b.Content.RootElement.GetRawText()));

        // CJK in the text: XeLaTeX. \ifPDFTeX's else, \iftutex's then, \ifXeTeX's then, \ifLuaTeX's else.
        all.Should().Contain("你好世界").And.Contain("مرحبا").And.Contain("שלום").And.Contain("日本語").And.Contain("한국어").And.Contain("Other engines.");
        all.Should().NotContain("Only Latin text here").And.NotContain("pdfTeX fallback").And.NotContain("LuaTeX: ");
        latex.Should().NotContain(@"\ifPDFTeX").And.NotContain(@"\iftutex").And.NotContain(@"\ifXeTeX").And.NotContain(@"\ifLuaTeX");
        all.Should().Contain("x́").And.Contain("ŷ").And.Contain("ź").And.Contain("áb").And.NotContain("textcombining").And.NotContain("^^^^");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task Engine_branches_compile()
    {
        var (doc, _, _) = await ImportAsync("stress-engine-branches-2026-12-04.tex");
        var (status, problems, body) = await PdfAsync(doc.Id);
        status.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty();
    }

    [Fact]
    public async Task An_Arabic_documents_language_switches_keep_their_text()
    {
        var (_, blocks, whole) = await ImportAsync("stress-rtl-language-switches-2026-12-04.tex");
        var latex = whole[whole.IndexOf(@"\begin{document}", StringComparison.Ordinal)..];
        var all = string.Join("\n", blocks.Select(b => b.Content.RootElement.GetRawText()));

        all.Should().Contain("with an English phrase").And.Contain("An English paragraph inside").And.Contain("نص عربي بعد الفرع").And.Contain("Back in English with كلمة inside");
        latex.Should().NotContain(@"\textenglish").And.NotContain(@"\begin{english}").And.NotContain(@"\selectlanguage").And.NotContain(@"\foreignlanguage")
            .And.NotContain(@"\ifPDFTeX").And.NotContain("This document needs XeLaTeX");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task An_Arabic_document_with_switches_compiles()
    {
        var (doc, _, _) = await ImportAsync("stress-rtl-language-switches-2026-12-04.tex");
        var (status, problems, body) = await PdfAsync(doc.Id);
        status.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty();
    }

    [Fact]
    public async Task A_remark_holding_a_minipage_list_and_align_is_kept_whole_and_the_title_keeps_its_times()
    {
        var (doc, blocks, latex) = await ImportAsync("stress-deep-nesting-2026-12-04.tex");

        doc.Title.Should().Be("A 200 × 12 table");
        Text(blocks[0], "title").Should().Be(@"A $200 \times 12$ table");
        var embed = blocks.Should().ContainSingle(b => b.Type == "embed").Subject;
        Text(embed, "code").Should().StartWith(@"\begin{remark}").And.Contain(@"\begin{minipage}{0.8\textwidth}").And.Contain(@"\begin{align}")
            .And.Contain("After the box.").And.EndWith(@"\end{remark}");
        blocks.Should().NotContain(b => b.Type == "list" || b.Type == "theorem");
        latex.IndexOf("Before the box.", StringComparison.Ordinal).Should().BeLessThan(latex.IndexOf(@"\begin{enumerate}", StringComparison.Ordinal));
        latex.IndexOf(@"\end{enumerate}", StringComparison.Ordinal).Should().BeLessThan(latex.IndexOf("After the box.", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_nested_remark_compiles()
    {
        var (doc, _, _) = await ImportAsync("stress-deep-nesting-2026-12-04.tex");
        var (status, problems, body) = await PdfAsync(doc.Id);
        status.Should().Be(System.Net.HttpStatusCode.OK, body);
        problems.Should().BeEmpty();
    }
}
