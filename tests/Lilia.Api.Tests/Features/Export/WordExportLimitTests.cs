using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Mcp;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Api.Tests.Features.Export;

/// <summary>
/// Exports by plan (the owner, 4 Dec 2026): PDF, LaTeX, HTML and Markdown are free for everyone; Free has 3 Word (.docx)
/// exports a calendar month (UTC), counted like the imports, then 402 <c>PLAN_EXPORT_LIMIT</c> with the date the next one
/// is available; Pro and above and staff have no limit. One rule, enforced by the API on every route that makes a .docx:
/// the export screens (with or without download=true), the connector's export_document and its download link. Every
/// export is recorded with its format, which is what the count reads. Plan limits on, as in production.
/// </summary>
public class WordExportLimitTests : IntegrationTestBase, IDisposable
{
    private readonly string Staff = NewId("word_staff");
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public WordExportLimitTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    private WebApplicationFactory<Program> Host(bool enforce = true)
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Mcp:CallsPerMinute", "1000");
            b.ConfigureTestServices(s => s.PostConfigure<EntitlementOptions>(o => { o.Enforce = enforce; o.StaffUserIds = [Staff]; }));
        });
        _factories.Add(factory);
        return factory;
    }

    private static HttpClient As(WebApplicationFactory<Program> factory, string userId)
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return c;
    }

    private static string NewId(string prefix) => $"{prefix}_{Guid.NewGuid():N}"[..24];

    private async Task<Guid> AuthorWithDocumentAsync(string userId, string? plan = null)
    {
        await SeedUserAsync(userId);
        var doc = await SeedDocumentAsync(userId, "Paper");
        await SeedBlockAsync(doc.Id, "paragraph", """{"text":"A sentence."}""");
        if (plan is not null)
        {
            await using var db = CreateDbContext();
            var p = await db.Plans.SingleAsync(x => x.Slug == plan);
            db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = userId, PlanId = p.Id, Status = "active", StartedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        return doc.Id;
    }

    private async Task<List<string>> FormatsOfAsync(string userId)
    {
        await using var db = CreateDbContext();
        return await db.Operations.AsNoTracking().Where(o => o.UserId == userId).OrderBy(o => o.CreatedAt).Select(o => o.Format).ToListAsync();
    }

    /// <summary>Word exports already taken this month, as the export screens record them.</summary>
    private async Task WordExportsTakenAsync(string userId, Guid docId, int count)
    {
        await using var db = CreateDbContext();
        for (var i = 0; i < count; i++)
            db.Operations.Add(new Operation
            {
                Id = Guid.NewGuid(), UserId = userId, DocumentId = docId, Kind = "export.file", Format = "docx",
                Source = "screens", Points = 2, CreatedAt = DateTime.UtcNow,
            });
        await db.SaveChangesAsync();
    }

    private static DateTime NextMonthStart()
    {
        var now = DateTime.UtcNow;
        return new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc).AddMonths(1);
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone();

    [Fact]
    public async Task The_plans_hold_3_Word_exports_a_month_on_Free_and_no_limit_elsewhere()
    {
        await using var db = CreateDbContext();
        var caps = await db.Plans.AsNoTracking().ToDictionaryAsync(p => p.Slug, p => p.Caps.RootElement.GetProperty("wordExportsPerMonth").GetInt32());
        caps["free"].Should().Be(3);
        caps.Where(c => c.Key != "free").Should().OnlyContain(c => c.Value == -1, "Pro and above have no Word limit");
    }

    [Fact]
    public async Task Free_exports_HTML_Markdown_and_LaTeX_without_limit_after_its_Word_exports_are_used()
    {
        var author = NewId("word_free_html");
        var docId = await AuthorWithDocumentAsync(author);
        var client = As(Host(), author);
        await WordExportsTakenAsync(author, docId, 3);

        for (var i = 0; i < 4; i++)
        {
            (await client.GetAsync($"/api/documents/{docId}/export/html?download=true")).StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.GetAsync($"/api/documents/{docId}/export/markdown?download=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        }
        (await client.GetAsync($"/api/documents/{docId}/export/latex?mode=tex&download=true")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await FormatsOfAsync(author)).Where(f => f != "docx").Should().Equal(
            "html", "markdown", "html", "markdown", "html", "markdown", "html", "markdown", "tex");
    }

    [Fact]
    public async Task Free_exports_Word_3_times_then_402_with_the_date_the_next_is_available()
    {
        var author = NewId("word_free");
        var docId = await AuthorWithDocumentAsync(author);
        var client = As(Host(), author);

        var plan = await client.GetFromJsonAsync<JsonElement>("/api/plan");
        plan.GetProperty("wordExports").GetProperty("used").GetInt32().Should().Be(0);
        plan.GetProperty("wordExports").GetProperty("limit").GetInt32().Should().Be(3);

        for (var i = 0; i < 3; i++)
            (await client.GetAsync($"/api/documents/{docId}/export/docx?download=true")).StatusCode.Should().Be(HttpStatusCode.OK);

        var fourth = await client.GetAsync($"/api/documents/{docId}/export/docx?download=true");
        fourth.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        var body = await BodyAsync(fourth);
        body.GetProperty("code").GetString().Should().Be("PLAN_EXPORT_LIMIT");
        body.GetProperty("message").GetString().Should().Contain("3 Word exports a month")
            .And.Contain($"{NextMonthStart():d MMMM}");

        (await FormatsOfAsync(author)).Should().Equal("docx", "docx", "docx");
        plan = await client.GetFromJsonAsync<JsonElement>("/api/plan");
        plan.GetProperty("wordExports").GetProperty("used").GetInt32().Should().Be(3);
        plan.GetProperty("wordExports").GetProperty("resetsAt").GetDateTime().ToUniversalTime().Should().Be(NextMonthStart());

        // Last month's Word exports don't count.
        await using (var db = CreateDbContext())
        {
            foreach (var op in await db.Operations.Where(o => o.UserId == author).ToListAsync())
                op.CreatedAt = NextMonthStart().AddMonths(-1).AddDays(-1);
            await db.SaveChangesAsync();
        }
        (await client.GetAsync($"/api/documents/{docId}/export/docx?download=true")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_Word_export_without_download_true_counts_too()
    {
        var author = NewId("word_nodl");
        var docId = await AuthorWithDocumentAsync(author);
        var client = As(Host(), author);

        for (var i = 0; i < 3; i++)
            (await client.GetAsync($"/api/documents/{docId}/export/docx")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await client.GetAsync($"/api/documents/{docId}/export/docx")).StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        (await FormatsOfAsync(author)).Should().Equal("docx", "docx", "docx");
    }

    [Fact]
    public async Task Pro_has_no_Word_limit()
    {
        var author = NewId("word_pro");
        var docId = await AuthorWithDocumentAsync(author, plan: "pro");
        var client = As(Host(), author);
        await WordExportsTakenAsync(author, docId, 5);

        (await client.GetAsync($"/api/documents/{docId}/export/docx?download=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        var plan = await client.GetFromJsonAsync<JsonElement>("/api/plan");
        plan.GetProperty("wordExports").GetProperty("used").GetInt32().Should().Be(6);
        plan.GetProperty("wordExports").GetProperty("limit").GetInt32().Should().Be(-1);
    }

    [Fact]
    public async Task Staff_have_no_Word_limit()
    {
        var docId = await AuthorWithDocumentAsync(Staff);
        var client = As(Host(), Staff);
        await WordExportsTakenAsync(Staff, docId, 5);

        (await client.GetAsync($"/api/documents/{docId}/export/docx?download=true")).StatusCode.Should().Be(HttpStatusCode.OK);
        var plan = await client.GetFromJsonAsync<JsonElement>("/api/plan");
        plan.GetProperty("wordExports").GetProperty("limit").GetInt32().Should().Be(-1);
    }

    [Fact]
    public async Task With_limits_off_Word_is_not_refused()
    {
        var author = NewId("word_off");
        var docId = await AuthorWithDocumentAsync(author);
        await WordExportsTakenAsync(author, docId, 3);
        (await As(Host(enforce: false), author).GetAsync($"/api/documents/{docId}/export/docx?download=true"))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task The_connector_s_link_follows_the_same_rule()
    {
        var author = NewId("word_link");
        var docId = await AuthorWithDocumentAsync(author);
        var host = Host();
        var transfers = host.Services.GetRequiredService<ConnectorTransfers>();
        using var anon = host.CreateClient();

        var (first, _) = transfers.IssueExport(author, docId, "docx");
        (await anon.GetAsync($"/api/connector/files/{first}")).StatusCode.Should().Be(HttpStatusCode.OK);
        await WordExportsTakenAsync(author, docId, 2);

        // A link made earlier is refused once the month's Word exports are used; tex and zip still download.
        var (late, _) = transfers.IssueExport(author, docId, "docx");
        var refused = await anon.GetAsync($"/api/connector/files/{late}");
        refused.StatusCode.Should().Be(HttpStatusCode.PaymentRequired);
        (await refused.Content.ReadAsStringAsync()).Should().Contain("3 Word exports a month").And.Contain($"{NextMonthStart():d MMMM}");
        var (tex, _) = transfers.IssueExport(author, docId, "tex");
        (await anon.GetAsync($"/api/connector/files/{tex}")).StatusCode.Should().Be(HttpStatusCode.OK);

        (await FormatsOfAsync(author)).Should().Equal("docx", "docx", "docx", "tex");
    }

    [Fact]
    public async Task The_connector_s_export_tool_says_the_limit_instead_of_giving_a_link()
    {
        var author = NewId("word_mcp");
        var docId = await AuthorWithDocumentAsync(author);
        var client = As(Host(), author);
        client.DefaultRequestHeaders.Add("X-Test-ClientId", "connected-app-test-claude");
        client.DefaultRequestHeaders.Add("X-Test-Scope", "openid documents:read documents:write");

        var ok = await CallAsync(client, "export_document", new { documentId = docId.ToString(), format = "word" });
        ok.TryGetProperty("url", out _).Should().BeTrue();

        await WordExportsTakenAsync(author, docId, 3);
        var refused = await CallAsync(client, "export_document", new { documentId = docId.ToString(), format = "docx" });
        refused.TryGetProperty("url", out _).Should().BeFalse();
        refused.GetProperty("code").GetString().Should().Be("PLAN_EXPORT_LIMIT");
        refused.GetProperty("error").GetString().Should().Contain("3 Word exports a month");

        var tex = await CallAsync(client, "export_document", new { documentId = docId.ToString(), format = "tex" });
        tex.TryGetProperty("url", out _).Should().BeTrue("only Word has a monthly limit");

        var whoami = await CallAsync(client, "whoami", new { });
        var word = whoami.GetProperty("month").GetProperty("wordExports");
        word.GetProperty("used").GetInt32().Should().Be(3);
        word.GetProperty("limit").GetInt32().Should().Be(3);
    }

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
        var res = await client.SendAsync(req);
        var text = await res.Content.ReadAsStringAsync();
        var json = text.TrimStart().StartsWith('{') ? text : text.Split('\n').Last(l => l.StartsWith("data:"))["data:".Length..];
        var body = JsonDocument.Parse(json).RootElement;
        return JsonDocument.Parse(body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!).RootElement.Clone();
    }
}
