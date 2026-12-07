using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Mcp;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Api.Tests.Features.Connector;

/// <summary>
/// Monthly connector credits (the owner, 7 Dec 2026, launch-bot #312, second table), with <c>Connector:MonthlyCredits</c>
/// on: Free 10 a month, Pro 75; reads and text cost 0, an equation 1, a figure or table 2, a compile 2 on Free; Word and
/// other exports are Pro only on Free; Free documents hold 30 blocks, 5 equations, 3 figures and tables; the 25 actions a
/// day stay as a guard; every counted reply says what it cost and what is left.
/// </summary>
public class ConnectorMonthlyCreditsTests : IntegrationTestBase, IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public ConnectorMonthlyCreditsTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    private HttpClient Caller(string userId)
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", "true");
            b.UseSetting("Mcp:CallsPerMinute", "1000");
        });
        _factories.Add(factory);
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return c;
    }

    private static string NewId(string what) => $"credit_{what}_{Guid.NewGuid():N}"[..36];

    private static async Task<(bool IsError, string Text)> CallAsync(HttpClient client, string tool, object? args = null)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/mcp")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method = "tools/call", @params = new { name = tool, arguments = args ?? new { } } }),
                Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var res = await client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        var text = await res.Content.ReadAsStringAsync();
        var json = text.TrimStart().StartsWith('{') ? text : text.Split('\n').Last(l => l.StartsWith("data:"))["data:".Length..];
        var result = JsonDocument.Parse(json).RootElement.GetProperty("result");
        var isError = result.TryGetProperty("isError", out var e) && e.GetBoolean();
        return (isError, result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    private async Task GivePlanAsync(string userId, string slug)
    {
        await using var db = CreateDbContext();
        var plan = await db.Plans.SingleAsync(p => p.Slug == slug);
        db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = userId, PlanId = plan.Id, Status = "active", StartedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private static string Usage(string text) => JsonDocument.Parse(text).RootElement.GetProperty("usage").GetString()!;

    private async Task<string> NewDocumentAsync(HttpClient client)
    {
        var created = await CallAsync(client, "create_document", new { title = "Credits" });
        created.IsError.Should().BeFalse(created.Text);
        return JsonDocument.Parse(created.Text).RootElement.GetProperty("id").GetString()!;
    }

    [Fact]
    public async Task The_plans_carry_monthly_credits_and_free_per_document_caps()
    {
        await using var db = CreateDbContext();
        var plans = await db.Plans.AsNoTracking().ToListAsync();
        int Cap(string slug, string key) => plans.Single(p => p.Slug == slug).Caps.RootElement.GetProperty(key).GetInt32();
        Cap("free", ConnectorCredits.CapKey).Should().Be(10);
        Cap("pro", ConnectorCredits.CapKey).Should().Be(75);
        Cap("free", ConnectorCredits.MaxBlocksKey).Should().Be(30);
        Cap("free", ConnectorCredits.MaxEquationsKey).Should().Be(5);
        Cap("free", ConnectorCredits.MaxFiguresTablesKey).Should().Be(3);
        Cap("pro", ConnectorCredits.MaxBlocksKey).Should().Be(-1);
    }

    [Fact]
    public async Task Free_reads_and_text_cost_nothing_an_equation_1_and_each_reply_says_the_cost_and_what_is_left()
    {
        var id = NewId("free");
        await SeedUserAsync(id);
        var client = Caller(id);

        for (var i = 0; i < 5; i++)
            (await CallAsync(client, "list_documents")).IsError.Should().BeFalse("reads are free");
        var docId = await NewDocumentAsync(client);

        var para = await CallAsync(client, "add_block", new { documentId = docId, type = "paragraph", content = "{\"text\":\"Hello.\"}" });
        para.IsError.Should().BeFalse(para.Text);
        Usage(para.Text).Should().StartWith("This action cost 0 credits; 10 of 10 connector credits left this month");

        var eq = await CallAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"E = mc^2\"}" });
        eq.IsError.Should().BeFalse(eq.Text);
        Usage(eq.Text).Should().StartWith("This action cost 1 credit; 9 of 10");

        var who = await CallAsync(client, "whoami");
        var credits = JsonDocument.Parse(who.Text).RootElement.GetProperty("credits");
        credits.GetProperty("monthlyCredits").GetInt32().Should().Be(10);
        credits.GetProperty("leftThisMonth").GetInt32().Should().Be(9);
        var points = credits.GetProperty("points");
        points.GetProperty("points").GetProperty("equation").GetInt32().Should().Be(1);
        points.GetProperty("points").GetProperty("export.docx").GetString().Should().Be("not on this plan");
        points.GetProperty("perDocument").GetProperty("maxEquations").GetInt32().Should().Be(5);
    }

    [Fact]
    public async Task On_free_a_word_export_is_pro_only_and_costs_nothing()
    {
        var id = NewId("docx");
        await SeedUserAsync(id);
        var client = Caller(id);
        var docId = await NewDocumentAsync(client);
        var refused = await CallAsync(client, "export_document", new { documentId = docId, format = "docx" });
        refused.IsError.Should().BeTrue();
        refused.Text.Should().StartWith("A Word export is part of Lilia Pro, not the free plan.")
            .And.Contain("https://liliaeditor.com/#pricing").And.NotContain("/settings/billing").And.NotContainEquivalentOf("checkout");
        var who = await CallAsync(client, "whoami");
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetInt32().Should().Be(10);
    }

    [Fact]
    public async Task The_sixth_equation_of_a_free_document_is_refused_with_its_cap()
    {
        var id = NewId("cap");
        await SeedUserAsync(id);
        var client = Caller(id);
        var docId = await NewDocumentAsync(client);
        for (var i = 0; i < 5; i++)
            (await CallAsync(client, "add_block", new { documentId = docId, type = "equation", content = $"{{\"latex\":\"x_{i}\"}}" })).IsError.Should().BeFalse();
        var refused = await CallAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"y\"}" });
        refused.IsError.Should().BeTrue();
        refused.Text.Should().Contain("5 equations a document").And.Contain("Nothing was changed").And.Contain("no per-document limits").And.NotContain("Tell the author");
        await using var db = CreateDbContext();
        (await db.Blocks.CountAsync(b => b.DocumentId == Guid.Parse(docId) && b.Type == "equation")).Should().Be(5);
        var who = await CallAsync(client, "whoami");
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetInt32().Should().Be(5, "the refused one cost nothing");
    }

    [Fact]
    public async Task A_paste_past_a_cap_is_undone_and_refused()
    {
        var id = NewId("paste");
        await SeedUserAsync(id);
        var client = Caller(id);
        var docId = await NewDocumentAsync(client);
        (await CallAsync(client, "add_block", new { documentId = docId, type = "paragraph", content = "{\"text\":\"Kept.\"}" })).IsError.Should().BeFalse();
        var latex = string.Join("\n\n", Enumerable.Range(1, 6).Select(i => $"\\begin{{equation}}a_{i} = b\\end{{equation}}"));
        var refused = await CallAsync(client, "paste_content", new { documentId = docId, content = latex, format = "latex" });
        refused.IsError.Should().BeTrue(refused.Text);
        refused.Text.Should().Contain("5 equations a document");
        await using var db = CreateDbContext();
        (await db.Blocks.CountAsync(b => b.DocumentId == Guid.Parse(docId) && b.Type == "equation")).Should().Be(0, "the paste was undone");
        (await db.Blocks.CountAsync(b => b.DocumentId == Guid.Parse(docId) && b.Type == "paragraph")).Should().BeGreaterThan(0, "what was there stays");
    }

    [Fact]
    public async Task Free_keeps_25_actions_a_day_as_a_guard_reads_included()
    {
        var id = NewId("daily");
        await SeedUserAsync(id);
        var client = Caller(id);
        for (var i = 0; i < 25; i++)
            (await CallAsync(client, "list_documents")).IsError.Should().BeFalse($"action {i + 1} of 25");
        var refused = await CallAsync(client, "list_documents");
        refused.IsError.Should().BeTrue();
        refused.Text.Should().Contain("25 connector actions a day");
        (await CallAsync(client, "search_help", new { query = "export" })).IsError.Should().BeFalse("help stays open");
    }

    // The owner, 7 Dec 2026, after R3 and R3b: text written one block at a time skips the daily guard, and the title isn't
    // one of the 30 blocks.
    [Fact]
    public async Task Thirty_paragraphs_one_at_a_time_pass_the_daily_guard_and_the_31st_meets_the_block_cap()
    {
        var id = NewId("thirty");
        await SeedUserAsync(id);
        var client = Caller(id);
        var docId = await NewDocumentAsync(client);
        (await CallAsync(client, "set_title", new { documentId = docId, title = "Thirty" })).IsError.Should().BeFalse();
        for (var i = 1; i <= 30; i++)
        {
            var ok = await CallAsync(client, "add_block", new { documentId = docId, type = "paragraph", content = $"{{\"text\":\"P{i}.\"}}" });
            ok.IsError.Should().BeFalse($"paragraph {i}: {ok.Text}");
        }
        var refused = await CallAsync(client, "add_block", new { documentId = docId, type = "paragraph", content = "{\"text\":\"P31.\"}" });
        refused.IsError.Should().BeTrue();
        refused.Text.Should().Contain("30 blocks a document (this one would have 31)").And.NotContain("Tell the author");
    }

    [Fact]
    public async Task A_failed_call_costs_nothing()
    {
        var id = NewId("fail");
        await SeedUserAsync(id);
        var client = Caller(id);
        var bad = await CallAsync(client, "add_block", new { documentId = Guid.NewGuid().ToString(), type = "equation", content = "{\"latex\":\"x\"}" });
        bad.IsError.Should().BeTrue();
        var who = await CallAsync(client, "whoami");
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetInt32().Should().Be(10);
    }

    [Fact]
    public async Task Pro_has_75_credits_and_no_document_caps()
    {
        var id = NewId("pro");
        await SeedUserAsync(id);
        await GivePlanAsync(id, "pro");
        var client = Caller(id);
        var docId = await NewDocumentAsync(client);
        for (var i = 0; i < 6; i++)
            (await CallAsync(client, "add_block", new { documentId = docId, type = "equation", content = $"{{\"latex\":\"x_{i}\"}}" })).IsError.Should().BeFalse("Pro has no caps");
        var who = await CallAsync(client, "whoami");
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetInt32().Should().Be(69);
    }

    private static JsonElement Caps(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void The_rules_are_the_plans_over_the_defaults()
    {
        var free = ConnectorCredits.For("free", Caps("{}"));
        free["equation"].Should().Be(1);
        free["figureOrTable"].Should().Be(2);
        free["check"].Should().Be(2);
        free["export.pdf"].Should().Be(1, "the owner, 7 Dec: a trial can end with a PDF");
        free["export.docx"].Should().Be(ConnectorCredits.NotOnPlan);
        free["import.ocr"].Should().Be(ConnectorCredits.NotOnPlan);
        free.MaxBlocks.Should().Be(30);

        var pro = ConnectorCredits.For("pro", Caps("{}"));
        pro["check"].Should().Be(1);
        pro["export.docx"].Should().Be(2);
        pro["import.ocr"].Should().Be(5);
        pro.HasCaps.Should().BeFalse();

        var tuned = ConnectorCredits.For("free", Caps("{\"creditPoints\":{\"equation\":4,\"export.docx\":3},\"maxEquationsPerDocument\":8}"));
        tuned["equation"].Should().Be(4);
        tuned["export.docx"].Should().Be(3, "the admin made it a Free action");
        tuned.MaxEquations.Should().Be(8);
    }

    [Fact]
    public void An_import_costs_2_per_25_blocks_plus_each_equation_figure_and_table()
    {
        var free = ConnectorCredits.For("free", Caps("{}"));
        var types = Enumerable.Repeat("paragraph", 27).Concat(["equation", "equation", "table"]).ToList();
        // 30 blocks: 2 units of 25 → 4, two equations → 2, a table → 2.
        ConnectorCredits.ForImport(free, types).Should().Be(8);
        ConnectorCredits.ForImport(free, ["paragraph"]).Should().Be(2);
        ConnectorCredits.CapPassed(free, types).Should().BeNull("30 blocks is the cap, not past it");
        ConnectorCredits.CapPassed(free, [.. types, "paragraph"]).Should().Contain("30 blocks a document");
    }

    [Fact]
    public void Compile_and_export_prices_by_plan()
    {
        var free = ConnectorCredits.For("free", Caps("{}"));
        var pro = ConnectorCredits.For("pro", Caps("{}"));
        var docx = new Dictionary<string, JsonElement> { ["format"] = JsonDocument.Parse("\"docx\"").RootElement };
        ConnectorCredits.Before(free, "check_document", null).Points.Should().Be(2);
        ConnectorCredits.Before(pro, "check_document", null).Points.Should().Be(1);
        ConnectorCredits.Before(free, "export_document", null).Points.Should().Be(1);
        ConnectorCredits.Before(free, "export_document", docx).Points.Should().Be(ConnectorCredits.NotOnPlan);
        ConnectorCredits.Before(pro, "export_document", docx).Points.Should().Be(2);
        ConnectorCredits.Before(free, "get_document", null).Action.Should().BeNull();
        var md = new Dictionary<string, JsonElement> { ["format"] = JsonDocument.Parse("\"md\"").RootElement };
        ConnectorCredits.Before(free, "export_document", md).Points.Should().Be(0, "the owner, 7 Dec: a Markdown export is free");
    }

    [Fact]
    public async Task Once_the_credits_are_used_three_pdf_exports_a_day_stay_free()
    {
        var id = NewId("freepdf");
        await SeedUserAsync(id);
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", "true");
        });
        _factories.Add(factory);
        using var scope = factory.Services.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        await cache.SetStringAsync($"mcp-credits:{id}:{DateTime.UtcNow:yyyy-MM}", "10");
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        var pdf = new Dictionary<string, JsonElement> { ["format"] = JsonDocument.Parse("\"pdf\"").RootElement };

        var eq = await allowance.DecideMonthlyAsync(id, "add_block",
            new Dictionary<string, JsonElement> { ["type"] = JsonDocument.Parse("\"equation\"").RootElement }, default);
        eq.Refusal.Should().NotBeNull("an equation costs 1 and the month is used");

        for (var i = 0; i < 3; i++)
        {
            var d = await allowance.DecideMonthlyAsync(id, "export_document", pdf, default);
            d.Refusal.Should().BeNull($"free PDF {i + 1} of 3");
            d.Points.Should().Be(0);
            d.UsageNote.Should().StartWith("This PDF export was free").And.Contain($"({2 - i} left today");
            if (i == 0)
            {
                // A failed export gives its free PDF back.
                await allowance.GiveBackMonthlyAsync(d);
                (await allowance.DecideMonthlyAsync(id, "export_document", pdf, default)).Refusal.Should().BeNull();
            }
        }
        (await allowance.DecideMonthlyAsync(id, "export_document", pdf, default)).Refusal
            .Should().StartWith("This action costs 1 credit, and this month's 10 connector credits are used.")
            .And.Contain("Today's 3 free PDF exports are used too; new ones at midnight UTC.");
    }
}
