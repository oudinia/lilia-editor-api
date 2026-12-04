using System.Net;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// The tester's retest of 4 Dec 2026 through the real routes: the import review's reference numbers, the live preview of a
/// document too large for it, a raw LaTeX block drawn for the editor, and (with TeX) the PDFs of the real Gutenberg book
/// and the tester's RTL Arabic file: no package dates, no "#1" header, no preamble text on page 1, the Arabic printed.
/// </summary>
public class TesterRetest1204Tests : IntegrationTestBase
{
    private readonly ITestOutputHelper _out;
    private string _user = "";

    public TesterRetest1204Tests(TestDatabaseFixture fixture, ITestOutputHelper output) : base(fixture) => _out = output;

    private async Task<(Guid SessionId, Document Doc, List<Block> Blocks)> ImportAsync(string fileName, bool finalize = true)
    {
        var user = _user = $"rt1204-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(user);
        using var client = CreateClientAs(user);
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(System.Text.Encoding.UTF8.GetBytes(StressImportTests.Fixture(fileName)));
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/x-tex");
        form.Add(file, "file", fileName);
        var res = await client.PostAsync($"/api/lilia/imports/latex?autoFinalize={(finalize ? "true" : "false")}", form);
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        var sessionId = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("sessionId").GetGuid();
        Guid? docId = null;
        for (var i = 0; i < 240; i++)
        {
            await using var db0 = Fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<LiliaDbContext>();
            var s = await db0.ImportReviewSessions.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sessionId);
            if (!finalize && s?.Status is "pending_review" or "in_progress" && await db0.ImportBlockReviews.AnyAsync(b => b.SessionId == sessionId)) break;
            if (s?.Status == "imported" && s.DocumentId.HasValue) { docId = s.DocumentId; break; }
            await Task.Delay(500);
        }
        if (!finalize) return (sessionId, null!, []);
        docId.Should().NotBeNull("the import finishes");
        await using var db = Fixture.Factory.Services.CreateScope().ServiceProvider.GetRequiredService<LiliaDbContext>();
        var doc = await db.Documents.AsNoTracking().Include(d => d.Blocks).FirstAsync(d => d.Id == docId);
        return (sessionId, doc, doc.Blocks.OrderBy(b => b.SortOrder).ToList());
    }

    [Fact]
    public async Task The_import_review_has_the_numbers_its_references_print()
    {
        var (sessionId, _, _) = await ImportAsync("tester-title-math-repro-2026-12-04.tex", finalize: false);
        using var client = CreateClientAs(_user);

        var res = await client.GetAsync($"/api/lilia/import-review/sessions/{sessionId}/references");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var numbers = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement.GetProperty("numbers");
        _out.WriteLine(numbers.GetRawText());
        numbers.GetProperty("sec:plain").GetString().Should().Be("1", "the review showed \"Section sec:plain\"");
        numbers.GetProperty("sec:safe").GetString().Should().Be("2");

        using var stranger = CreateClientAs("rt1204-stranger");
        await SeedUserAsync("rt1204-stranger");
        (await stranger.GetAsync($"/api/lilia/import-review/sessions/{sessionId}/references")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task A_document_too_large_for_the_live_preview_says_so_at_once()
    {
        var owner = $"rt1204-big-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(owner);
        var doc = await SeedDocumentAsync(owner, "Big");
        for (var i = 0; i < 4; i++) await SeedBlockAsync(doc.Id, "paragraph", $$"""{"text":"Paragraph {{i}}."}""", i);
        await using var small = Fixture.Factory.WithWebHostBuilder(b => b.UseSetting("Export:PreviewMaxBlocks", "3"));
        using var client = small.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", owner);

        var res = await client.GetAsync($"/api/documents/{doc.Id}/export/pdf");
        res.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = JsonDocument.Parse(await res.Content.ReadAsStringAsync()).RootElement;
        body.GetProperty("error").GetString().Should().Be("too_large_to_preview");
        (body.GetProperty("blocks").GetInt32(), body.GetProperty("limit").GetInt32()).Should().Be((4, 3));
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task A_raw_LaTeX_block_is_drawn_for_the_editor()
    {
        var (_, doc, blocks) = await ImportAsync("tester-deep-nesting-quote-2026-12-04.tex");
        var embed = blocks.Single(b => b.Type == "embed" && b.Content.RootElement.GetProperty("code").GetString()!.StartsWith(@"\begin{quote}"));
        using var client = CreateClientAs(_user);

        var res = await client.GetAsync($"/api/documents/{doc.Id}/blocks/{embed.Id}/figure.svg");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("<svg");
    }

    private async Task<(HttpStatusCode Status, string Problems, string Text)> PdfTextAsync(Guid docId)
    {
        using var client = CreateClientAs(_user);
        var res = await client.GetAsync($"/api/documents/{docId}/export/pdf?download=true");
        for (var i = 0; i < 60 && res.StatusCode == HttpStatusCode.Accepted; i++)
        {
            await Task.Delay(5000);
            res = await client.GetAsync($"/api/documents/{docId}/export/pdf?download=true");
        }
        var problems = res.Headers.TryGetValues("X-Compile-Problem-Lines", out var v) ? Uri.UnescapeDataString(v.First()) : "";
        if (!res.IsSuccessStatusCode) return (res.StatusCode, problems, await res.Content.ReadAsStringAsync());
        var path = Path.Combine(Path.GetTempPath(), $"rt1204-{Guid.NewGuid():N}.pdf");
        await File.WriteAllBytesAsync(path, await res.Content.ReadAsByteArrayAsync());
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo("pdftotext", $"-l 3 {path} -") { RedirectStandardOutput = true };
            using var p = System.Diagnostics.Process.Start(psi)!;
            var text = await p.StandardOutput.ReadToEndAsync();
            await p.WaitForExitAsync();
            _out.WriteLine($"pdf {(int)res.StatusCode}; problems: {problems}\n{text[..Math.Min(text.Length, 1500)]}");
            return (res.StatusCode, problems, text);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_real_Gutenberg_book_compiles_without_its_preamble_in_the_text()
    {
        var (_, doc, _) = await ImportAsync("gutenberg-33283-t-2026-12-04.tex");

        doc.CustomPreamble.Should().NotContain("[1995/11/23]").And.NotContain("[2002/07/08]").And.NotContain("paperwidth");
        var (status, problems, text) = await PdfTextAsync(doc.Id);
        status.Should().Be(HttpStatusCode.OK, text);
        problems.Should().NotContain("Missing \\begin{document}").And.NotContain("BindMath");
        text.Should().NotContain("1995/11/23").And.NotContain("2002/07/08").And.NotContain("#1");
    }

    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_RTL_Arabic_file_prints_its_Arabic_and_no_preamble_text()
    {
        var (_, doc, _) = await ImportAsync("tester-rtl-arabic-2026-12-04.tex");

        var (status, problems, text) = await PdfTextAsync(doc.Id);
        status.Should().Be(HttpStatusCode.OK, text);
        problems.Should().NotContain("setmainlanguage").And.NotContain("Missing \\begin{document}");
        text.Should().NotContain("Script=Arabic").And.NotContain("Harmattan").And.NotContain("DejaVu Sans");
        text.Should().MatchRegex("[؀-ۿ]", "the Arabic is in the PDF");
    }

    // The tester's Fandol file (item 11): the PDF carries the Chinese (FandolSong, as a native Chinese paragraph). The editor's
    // preview lost it: pdf.js without its CMaps drops a CID font (web PR, same retest).
    [Fact]
    [Trait("Category", "RequiresTeX")]
    public async Task The_Fandol_file_prints_its_Chinese()
    {
        var (_, doc, _) = await ImportAsync("fandol-ctex-2026-12-04.tex");

        var (status, _, text) = await PdfTextAsync(doc.Id);
        status.Should().Be(HttpStatusCode.OK, text);
        text.Should().Contain("正文").And.Contain("天地玄黄");
    }
}
