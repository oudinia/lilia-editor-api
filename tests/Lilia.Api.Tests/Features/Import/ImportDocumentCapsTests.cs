using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Lilia.Engines;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Api.Tests.Features.Import;

/// <summary>
/// Free's per-document caps on imports (the owner, 7–8 Dec 2026, launch-bot #312): "We can import, we can show, but we
/// cannot let the person edit everything… watermark and lock, not refusal". API #780 refused an import over a cap at
/// finalize; now the document is made whole and cap-locked (<see cref="DocumentCapLock"/>): it reads in full, every
/// compile carries a watermark, edits, the check and the clean exports are refused as plan limits naming the cap, and
/// removing blocks (the editor's delete, the connector's remove_block) is the way back. Under the connector's switch
/// (<c>Connector:MonthlyCredits</c> with <c>Entitlements:Enforce</c>) and rules; Pro and staff are never locked.
/// </summary>
public class ImportDocumentCapsTests : IntegrationTestBase, IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public ImportDocumentCapsTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    private const string SixEquations = "This document has 6 equations; the free plan allows 5 per document.";

    private readonly Dictionary<string, WebApplicationFactory<Program>> _hosts = [];

    /// <summary>One host per setting, shared by the class's tests: each is a whole app in memory.</summary>
    private WebApplicationFactory<Program> Host(string? staffId = null, bool epub = false)
    {
        var key = $"{staffId}|{epub}";
        if (_hosts.TryGetValue(key, out var made)) return made;
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", "true");
            // Documents made from 1 Nov 2026 are subject to the caps (production's default is 9 Dec 2026, so everything made
            // before the deploy is exempt); an "old" document is dated before it.
            b.UseSetting(DocumentCapLock.SinceKey, "2026-11-01T00:00:00Z");
            // The EPUB v2 route exists only with its switch on (off by default).
            if (epub) b.UseSetting("Features:EpubExportV2", "true");
            if (staffId is not null) b.UseSetting("Entitlements:StaffUserIds:0", staffId);
        });
        _factories.Add(factory);
        _hosts[key] = factory;
        return factory;
    }

    private HttpClient Caller(string userId, string? staffId = null, bool asApp = false, bool epub = false)
    {
        var c = Host(staffId, epub).CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        if (asApp)
        {
            c.DefaultRequestHeaders.Add("X-Test-ClientId", "connected-app-test-claude");
            c.DefaultRequestHeaders.Add("X-Test-Scope", "openid email documents:read documents:write");
        }
        return c;
    }

    private static string NewId(string what) => $"caps_{what}_{Guid.NewGuid():N}"[..36];

    private async Task GivePlanAsync(string userId, string slug)
    {
        await using var db = CreateDbContext();
        var plan = await db.Plans.SingleAsync(p => p.Slug == slug);
        db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = userId, PlanId = plan.Id, Status = "active", StartedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    /// <summary>A short paper with this many display equations.</summary>
    private static string Paper(int equations)
    {
        var tex = new StringBuilder("\\documentclass{article}\n\\begin{document}\n\\section{Results}\nSome text before the equations.\n\n");
        for (var i = 1; i <= equations; i++)
            tex.Append($"\\begin{{equation}}\nx_{i} = {i}a + b\n\\end{{equation}}\n\n");
        tex.Append("A closing paragraph.\n\\end{document}\n");
        return tex.ToString();
    }

    /// <summary>The web's upload (POST /api/lilia/imports/latex), then the wait for the review to be ready.</summary>
    private async Task<(Guid SessionId, string Status)> UploadAsync(HttpClient client, string tex, bool autoFinalize = false)
    {
        using var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(Encoding.UTF8.GetBytes(tex));
        file.Headers.ContentType = new MediaTypeHeaderValue("application/x-tex");
        form.Add(file, "file", "paper.tex");
        var res = await client.PostAsync($"/api/lilia/imports/latex?autoFinalize={(autoFinalize ? "true" : "false")}", form);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var sessionId = (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("sessionId").GetGuid();

        for (var attempt = 0; attempt < 120; attempt++)
        {
            await using var db = CreateDbContext();
            var status = await db.ImportReviewSessions.AsNoTracking().Where(s => s.Id == sessionId).Select(s => s.Status).FirstAsync();
            if (status is "pending_review" or "imported" or "cancelled") return (sessionId, status);
            await Task.Delay(500);
        }
        throw new TimeoutException($"Import session {sessionId} did not get ready within 60 s");
    }

    /// <summary>Upload and finalize: the new document's id.</summary>
    private async Task<Guid> ImportAsync(HttpClient client, int equations)
    {
        var (sessionId, _) = await UploadAsync(client, Paper(equations));
        var res = await client.PostAsJsonAsync($"/api/lilia/import-review/sessions/{sessionId}/finalize", new { force = true });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("document").GetProperty("id").GetGuid();
    }

    private static async Task<JsonElement> DocumentAsync(HttpClient client, Guid doc) =>
        await client.GetFromJsonAsync<JsonElement>($"/api/documents/{doc}");

    private static async Task<JsonElement?> CapLockAsync(HttpClient client, Guid doc) =>
        (await DocumentAsync(client, doc)).GetProperty("capLock") is { ValueKind: JsonValueKind.Object } l ? l : null;

    private static async Task<List<(Guid Id, string Type)>> BlocksAsync(HttpClient client, Guid doc) =>
        (await DocumentAsync(client, doc)).GetProperty("blocks").EnumerateArray()
            .Select(b => (b.GetProperty("id").GetGuid(), b.GetProperty("type").GetString()!)).ToList();

    private static async Task ShouldBeCapLimit(HttpResponseMessage res, string message)
    {
        res.StatusCode.Should().Be(HttpStatusCode.PaymentRequired, await res.Content.ReadAsStringAsync());
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("PLAN_DOCUMENT_CAP");
        body.GetProperty("message").GetString().Should().Be(message);
    }

    private static Task<HttpResponseMessage> EditAsync(HttpClient c, Guid doc, Guid block) =>
        c.PutAsJsonAsync($"/api/documents/{doc}/blocks/{block}", new { content = new { text = "Changed." } });

    // ── The import ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_free_import_with_six_equations_makes_the_whole_document_and_it_is_cap_locked()
    {
        var id = NewId("free6");
        await SeedUserAsync(id);
        var client = Caller(id);

        var doc = await ImportAsync(client, 6);

        (await BlocksAsync(client, doc)).Count(b => b.Type == BlockTypes.Equation).Should().Be(6, "nothing is left out");
        var capLock = (await CapLockAsync(client, doc))!.Value;
        capLock.GetProperty("key").GetString().Should().Be("maxEquationsPerDocument");
        capLock.GetProperty("what").GetString().Should().Be("equations");
        capLock.GetProperty("cap").GetInt32().Should().Be(5);
        capLock.GetProperty("count").GetInt32().Should().Be(6);
        // The documents list says so too (the card's badge).
        var list = await client.GetFromJsonAsync<JsonElement>("/api/documents");
        var items = list.ValueKind == JsonValueKind.Array ? list : list.GetProperty("items");
        items.EnumerateArray().Single(d => d.GetProperty("id").GetGuid() == doc)
            .GetProperty("capLock").GetProperty("count").GetInt32().Should().Be(6);
    }

    [Fact]
    public async Task A_free_import_with_six_equations_and_auto_finalize_is_imported_and_cap_locked()
    {
        var id = NewId("freeauto");
        await SeedUserAsync(id);
        var client = Caller(id);

        var (sessionId, status) = await UploadAsync(client, Paper(6), autoFinalize: true);

        status.Should().Be("imported");
        await using var db = CreateDbContext();
        var doc = (await db.ImportReviewSessions.AsNoTracking().SingleAsync(s => s.Id == sessionId)).DocumentId!.Value;
        (await CapLockAsync(client, doc)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_free_import_with_five_equations_is_not_locked()
    {
        var id = NewId("free5");
        await SeedUserAsync(id);
        var client = Caller(id);

        var doc = await ImportAsync(client, 5);

        (await CapLockAsync(client, doc)).Should().BeNull();
        var paragraph = (await BlocksAsync(client, doc)).First(b => b.Type == BlockTypes.Paragraph).Id;
        (await EditAsync(client, doc, paragraph)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ── Locked: edits, the check, clean exports ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Edits_adds_reorders_and_the_check_are_refused_with_the_cap_named()
    {
        var id = NewId("edits");
        await SeedUserAsync(id);
        var client = Caller(id);
        var doc = await ImportAsync(client, 6);
        var blocks = await BlocksAsync(client, doc);
        var editRefusal = $"{SixEquations} Remove blocks to edit it again, or upgrade to Lilia Pro.";

        await ShouldBeCapLimit(await EditAsync(client, doc, blocks[1].Id), editRefusal);
        await ShouldBeCapLimit(await client.PostAsJsonAsync($"/api/documents/{doc}/blocks",
            new { type = "paragraph", content = new { text = "More." }, sortOrder = 99 }), editRefusal);
        await ShouldBeCapLimit(await client.PutAsJsonAsync($"/api/documents/{doc}/blocks/reorder",
            new { blockIds = blocks.Select(b => b.Id).Reverse() }), editRefusal);
        await ShouldBeCapLimit(await client.PostAsJsonAsync($"/api/documents/{doc}/blocks/batch",
            new { blocks = blocks.Take(2).Select((b, i) => new { id = b.Id, type = b.Type, content = new { text = "x" }, sortOrder = i }) }), editRefusal);
        await ShouldBeCapLimit(await client.PostAsync($"/api/latex/{doc}/validate", null),
            $"{SixEquations} Remove blocks to check it again, or upgrade to Lilia Pro.");

        (await BlocksAsync(client, doc)).Should().HaveCount(blocks.Count, "nothing was changed");
    }

    [Fact]
    public async Task Clean_exports_are_refused_and_the_source_view_still_shows()
    {
        var id = NewId("exports");
        await SeedUserAsync(id);
        var client = Caller(id, epub: true);
        var doc = await ImportAsync(client, 6);
        var refusal = $"{SixEquations} Remove blocks to export it in this format, or upgrade to Lilia Pro. Its PDF export works, with a watermark.";

        foreach (var route in new[] { "latex", "latex?mode=tex", "docx", "markdown", "html", "lml", "epub" })
            await ShouldBeCapLimit(await client.GetAsync($"/api/documents/{doc}/export/{route}"), refusal);
        await ShouldBeCapLimit(await client.PostAsJsonAsync("/api/lilia/jobs/export", new { documentId = doc, format = "latex" }), refusal);
        await ShouldBeCapLimit(await client.PostAsync($"/api/documents/{doc}/overleaf", null), refusal);

        // The editor's LaTeX view is a view, not an export.
        (await client.GetAsync($"/api/documents/{doc}/export/latex?mode=preview")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Every_compile_of_a_locked_document_carries_the_watermark_and_it_goes_once_blocks_are_removed()
    {
        var id = NewId("mark");
        await SeedUserAsync(id);
        var factory = Host();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", id);
        client.DefaultRequestHeaders.Add("X-Test-Email", $"{id}@lilia.test");
        client.DefaultRequestHeaders.Add("X-Test-Name", id);
        var doc = await ImportAsync(client, 6);

        async Task<string> LatexAsync()
        {
            using var scope = factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<IRenderService>().RenderToLatexAsync(doc);
        }

        var latex = await LatexAsync();
        latex.Should().Contain(LatexWatermark.Marker).And.Contain("\\usepackage{draftwatermark}")
            .And.Contain("text={Lilia Free preview: over the free plan's limits}").And.Contain("angle=45");
        latex.IndexOf(LatexWatermark.Marker, StringComparison.Ordinal).Should()
            .BeLessThan(latex.IndexOf("\\begin{document}", StringComparison.Ordinal), "in the preamble, so on every page");

        var equation = (await BlocksAsync(client, doc)).First(b => b.Type == BlockTypes.Equation).Id;
        (await client.DeleteAsync($"/api/documents/{doc}/blocks/{equation}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await LatexAsync()).Should().NotContain(LatexWatermark.Marker);
    }

    // ── The way out ──────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Removing_a_block_works_and_under_every_cap_the_document_unlocks()
    {
        var id = NewId("remove");
        await SeedUserAsync(id);
        var client = Caller(id);
        var doc = await ImportAsync(client, 6);
        var equation = (await BlocksAsync(client, doc)).First(b => b.Type == BlockTypes.Equation).Id;

        (await client.DeleteAsync($"/api/documents/{doc}/blocks/{equation}")).StatusCode.Should().Be(HttpStatusCode.NoContent);

        (await CapLockAsync(client, doc)).Should().BeNull("5 equations: within the cap, nothing stored to clear");
        var paragraph = (await BlocksAsync(client, doc)).First(b => b.Type == BlockTypes.Paragraph).Id;
        (await EditAsync(client, doc, paragraph)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/documents/{doc}/export/markdown")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    /// <summary>The batch save of the editor: every block of the document as it is, and the extra ones.</summary>
    private static async Task<HttpResponseMessage> SaveWithAsync(HttpClient client, Guid doc, params object[] extra)
    {
        var blocks = (await DocumentAsync(client, doc)).GetProperty("blocks").EnumerateArray()
            .Select(b => (object)new { id = b.GetProperty("id").GetGuid(), type = b.GetProperty("type").GetString(), content = b.GetProperty("content"), sortOrder = b.GetProperty("sortOrder").GetInt32() })
            .Concat(extra).ToList();
        return await client.PostAsJsonAsync($"/api/documents/{doc}/blocks/batch", new { blocks });
    }

    private async Task<int> EquationsInAsync(Guid doc)
    {
        await using var db = CreateDbContext();
        return await db.Blocks.AsNoTracking().CountAsync(b => b.DocumentId == doc && b.Type == BlockTypes.Equation);
    }

    private const string SixthEquationRefused =
        "The free plan allows 5 equations per document; this change would make 6. Lilia Pro has no per-document limits.";

    [Fact]
    public async Task A_new_documents_save_that_passes_a_cap_is_refused_and_nothing_is_written()
    {
        // "Only new imports" (the owner, 8 Dec 2026): editing never makes a locked document; the save past a cap is refused.
        var id = NewId("batch");
        await SeedUserAsync(id);
        var client = Caller(id);
        var doc = await ImportAsync(client, 5);
        var paragraph = (await BlocksAsync(client, doc)).First(b => b.Type == BlockTypes.Paragraph).Id;

        var res = await SaveWithAsync(client, doc, new { id = Guid.NewGuid(), type = "equation", content = new { latex = "y = 6" }, sortOrder = 999 });

        res.StatusCode.Should().Be(HttpStatusCode.PaymentRequired, await res.Content.ReadAsStringAsync());
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("PLAN_DOCUMENT_CAP");
        body.GetProperty("message").GetString().Should().Be(SixthEquationRefused);
        body.GetProperty("capPassed").GetProperty("count").GetInt32().Should().Be(6, "the editor tells this refusal from the lock");
        (await EquationsInAsync(doc)).Should().Be(5, "nothing was written");
        (await CapLockAsync(client, doc)).Should().BeNull("an edit never makes a locked document");

        // The other ways in: a new block, and a paragraph made an equation.
        await ShouldBeCapLimit(await client.PostAsJsonAsync($"/api/documents/{doc}/blocks",
            new { type = "equation", content = new { latex = "y = 6" }, sortOrder = 99 }), SixthEquationRefused);
        await ShouldBeCapLimit(await client.PutAsJsonAsync($"/api/documents/{doc}/blocks/{paragraph}/convert", new { newType = "equation" }),
            SixthEquationRefused);
        (await EquationsInAsync(doc)).Should().Be(5);
    }

    [Fact]
    public async Task A_new_documents_save_within_the_caps_works()
    {
        var id = NewId("within");
        await SeedUserAsync(id);
        var client = Caller(id);
        var doc = await ImportAsync(client, 4);

        var res = await SaveWithAsync(client, doc,
            new { id = Guid.NewGuid(), type = "equation", content = new { latex = "y = 5" }, sortOrder = 999 });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var saved = await res.Content.ReadFromJsonAsync<JsonElement>();
        (saved.TryGetProperty("capLock", out var capLock) ? capLock.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
        (await EquationsInAsync(doc)).Should().Be(5);
    }

    [Fact]
    public async Task An_old_document_over_a_cap_is_neither_locked_nor_watermarked_and_its_edits_work()
    {
        var id = NewId("old");
        await SeedUserAsync(id);
        var factory = Host();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", id);
        client.DefaultRequestHeaders.Add("X-Test-Email", $"{id}@lilia.test");
        client.DefaultRequestHeaders.Add("X-Test-Name", id);
        var doc = await ImportAsync(client, 6);
        await using (var db = CreateDbContext())
            await db.Documents.Where(d => d.Id == doc).ExecuteUpdateAsync(u => u.SetProperty(d => d.CreatedAt, new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc)));

        (await CapLockAsync(client, doc)).Should().BeNull("made before the cutoff");
        using (var scope = factory.Services.CreateScope())
            (await scope.ServiceProvider.GetRequiredService<IRenderService>().RenderToLatexAsync(doc)).Should().NotContain(LatexWatermark.Marker);
        var paragraph = (await BlocksAsync(client, doc)).First(b => b.Type == BlockTypes.Paragraph).Id;
        (await EditAsync(client, doc, paragraph)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SaveWithAsync(client, doc, new { id = Guid.NewGuid(), type = "equation", content = new { latex = "y = 7" }, sortOrder = 999 }))
            .StatusCode.Should().Be(HttpStatusCode.OK, "an old document's saves aren't refused for the caps");
        (await EquationsInAsync(doc)).Should().Be(7);
        (await client.GetAsync($"/api/documents/{doc}/export/markdown")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_pro_document_takes_a_save_past_the_free_caps()
    {
        var id = NewId("prosave");
        await SeedUserAsync(id);
        await GivePlanAsync(id, "pro");
        var client = Caller(id);
        var doc = await ImportAsync(client, 5);

        (await SaveWithAsync(client, doc, new { id = Guid.NewGuid(), type = "equation", content = new { latex = "y = 6" }, sortOrder = 999 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await EquationsInAsync(doc)).Should().Be(6);
    }

    [Fact]
    public async Task A_staff_document_takes_a_save_past_the_free_caps()
    {
        var id = NewId("staffsave");
        await SeedUserAsync(id);
        var client = Caller(id, staffId: id);
        var doc = await ImportAsync(client, 5);

        (await SaveWithAsync(client, doc, new { id = Guid.NewGuid(), type = "equation", content = new { latex = "y = 6" }, sortOrder = 999 }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await EquationsInAsync(doc)).Should().Be(6);
    }

    // ── Not locked: Pro, staff ───────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_pro_import_with_six_equations_is_not_locked()
    {
        var id = NewId("pro6");
        await SeedUserAsync(id);
        await GivePlanAsync(id, "pro");
        var client = Caller(id);

        var doc = await ImportAsync(client, 6);

        (await CapLockAsync(client, doc)).Should().BeNull();
        var paragraph = (await BlocksAsync(client, doc)).First(b => b.Type == BlockTypes.Paragraph).Id;
        (await EditAsync(client, doc, paragraph)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_staff_import_with_six_equations_is_not_locked()
    {
        var id = NewId("staff6");
        await SeedUserAsync(id);
        var client = Caller(id, staffId: id);

        var doc = await ImportAsync(client, 6);

        (await CapLockAsync(client, doc)).Should().BeNull();
        var paragraph = (await BlocksAsync(client, doc)).First(b => b.Type == BlockTypes.Paragraph).Id;
        (await EditAsync(client, doc, paragraph)).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    // ── The connector ────────────────────────────────────────────────────────────────────────────────────────────

    private static async Task<JsonElement> CallAsync(HttpClient client, string tool, object args)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/mcp")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments = args } }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var text = await (await client.SendAsync(req)).Content.ReadAsStringAsync();
        var json = text.TrimStart().StartsWith('{') ? text : text.Split('\n').Last(l => l.StartsWith("data:"))["data:".Length..];
        var body = JsonDocument.Parse(json).RootElement;
        var reply = body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
        return reply.TrimStart().StartsWith('{') ? JsonDocument.Parse(reply).RootElement.Clone() : JsonSerializer.SerializeToElement(new { error = reply });
    }

    [Fact]
    public async Task The_connector_imports_over_a_cap_says_so_refuses_edits_and_the_check_and_remove_block_unlocks()
    {
        var id = NewId("mcp");
        await SeedUserAsync(id);
        var app = Caller(id, asApp: true);

        var imported = await CallAsync(app, "import_document", new { filename = "paper.tex", content = Paper(6) });
        imported.TryGetProperty("error", out _).Should().BeFalse(imported.ToString());
        var doc = imported.GetProperty("documentId").GetString()!;
        imported.GetProperty("capLock").GetProperty("count").GetInt32().Should().Be(6);
        imported.GetProperty("overCap").GetString().Should().Contain(SixEquations).And.Contain("watermark").And.Contain("remove_block");

        var outline = await DocumentAsync(Caller(id), Guid.Parse(doc));
        var blocks = outline.GetProperty("blocks").EnumerateArray().ToList();
        var paragraph = blocks.First(b => b.GetProperty("type").GetString() == BlockTypes.Paragraph).GetProperty("id").GetString();
        var equation = blocks.First(b => b.GetProperty("type").GetString() == BlockTypes.Equation).GetProperty("id").GetString();

        var edit = await CallAsync(app, "edit_block", new { documentId = doc, blockId = paragraph, content = "{\"text\":\"Changed.\"}" });
        edit.GetProperty("category").GetString().Should().Be("plan-limit");
        edit.GetProperty("error").GetString().Should().StartWith(SixEquations).And.Contain("read-only until blocks are removed (remove_block)")
            .And.NotContain("upgrade");
        var check = await CallAsync(app, "check_document", new { documentId = doc });
        check.GetProperty("category").GetString().Should().Be("plan-limit");
        check.GetProperty("error").GetString().Should().StartWith(SixEquations);
        // A Free author's LaTeX export isn't on the plan anyway; the PDF link says it is watermarked.
        var pdf = await CallAsync(app, "export_document", new { documentId = doc, format = "pdf" });
        pdf.GetProperty("watermark").GetString().Should().StartWith(SixEquations).And.Contain("watermark");

        var removed = await CallAsync(app, "remove_block", new { documentId = doc, blockId = equation });
        removed.TryGetProperty("error", out _).Should().BeFalse(removed.ToString());

        (await CapLockAsync(Caller(id), Guid.Parse(doc))).Should().BeNull();
        var again = await CallAsync(app, "edit_block", new { documentId = doc, blockId = paragraph, content = "{\"text\":\"Changed.\"}" });
        again.TryGetProperty("error", out _).Should().BeFalse(again.ToString());
    }

    // ── The pieces ───────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void The_watermark_goes_before_begin_document_once()
    {
        const string tex = "\\documentclass{article}\n\\usepackage{amsmath}\n\\begin{document}\nHi.\n\\end{document}\n";

        var marked = LatexWatermark.Apply(tex, DocumentCapLock.WatermarkText);

        marked.Should().Be("\\documentclass{article}\n\\usepackage{amsmath}\n" + LatexWatermark.Lines(DocumentCapLock.WatermarkText) +
            "\\begin{document}\nHi.\n\\end{document}\n");
        LatexWatermark.Apply(marked, DocumentCapLock.WatermarkText).Should().Be(marked, "never twice");
        LatexWatermark.Apply(tex, null).Should().Be(tex);
        LatexWatermark.Apply("x = 1", DocumentCapLock.WatermarkText).Should().Be("x = 1", "a fragment has no preamble");
    }

    [Fact]
    public void The_messages_name_the_cap_and_the_count()
    {
        var blocks = new Lilia.Core.DTOs.CapLockDto("maxBlocksPerDocument", "blocks", 30, 41);
        DocumentCapLock.Message(blocks, DocumentCapLock.Refused.Edit).Should().Be(
            "This document has 41 blocks; the free plan allows 30 per document. Remove blocks to edit it again, or upgrade to Lilia Pro.");
        var figures = new Lilia.Core.DTOs.CapLockDto("maxFiguresTablesPerDocument", "figures and tables", 0, 1);
        DocumentCapLock.Has(figures).Should().Be("This document has 1 figure or table; the free plan allows 0 per document.");
        DocumentCapLock.ConnectorMessage(blocks, DocumentCapLock.Refused.Edit).Should().NotContain("upgrade").And.Contain("Plans and prices");
    }
}
