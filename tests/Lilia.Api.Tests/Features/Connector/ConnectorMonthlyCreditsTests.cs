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
/// on: Free 10 a month, Pro 75; reads and text cost 0; since 8 Dec 2026 ("option B", quarter credits) an equation 0.75,
/// a table 0.5, a figure 0.25, a compile 1 on both plans; Word and other exports are Pro only on Free; Free documents hold
/// 30 blocks, 5 equations, 3 figures and tables; the 25 actions a day stay as a guard; every counted reply says what it
/// cost and what is left.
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
    public async Task Free_reads_and_text_cost_nothing_an_equation_three_quarters_and_each_reply_says_the_cost_and_what_is_left()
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
        Usage(eq.Text).Should().StartWith("This action cost 0.75 credits; 9.25 of 10");

        var who = await CallAsync(client, "whoami");
        var root = JsonDocument.Parse(who.Text).RootElement;
        root.GetProperty("summary").GetString().Should().Contain("9.25 of 10 connector credits left this month");
        var credits = root.GetProperty("credits");
        credits.GetProperty("monthlyCredits").GetDecimal().Should().Be(10);
        credits.GetProperty("leftThisMonth").GetDecimal().Should().Be(9.25m);
        var points = credits.GetProperty("points");
        points.GetProperty("points").GetProperty("equation").GetDecimal().Should().Be(0.75m);
        points.GetProperty("points").GetProperty("table").GetDecimal().Should().Be(0.5m);
        points.GetProperty("points").GetProperty("figure").GetDecimal().Should().Be(0.25m);
        points.GetProperty("points").GetProperty("check").GetDecimal().Should().Be(1);
        points.GetProperty("points").TryGetProperty("figureOrTable", out _).Should().BeFalse();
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
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal().Should().Be(10);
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
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal().Should().Be(6.25m, "five at 0.75; the refused one cost nothing");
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
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal().Should().Be(10);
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
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal().Should().Be(70.5m, "six equations at 0.75");
    }

    private static JsonElement Caps(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void The_rules_are_the_plans_over_the_defaults()
    {
        // In units: quarter credits (8 Dec 2026).
        var free = ConnectorCredits.For("free", Caps("{}"));
        free["equation"].Should().Be(3);
        free["table"].Should().Be(2);
        free["figure"].Should().Be(1);
        free["check"].Should().Be(4);
        free["export.pdf"].Should().Be(4, "the owner, 7 Dec: a trial can end with a PDF");
        free["export.docx"].Should().Be(ConnectorCredits.NotOnPlan);
        free["import.ocr"].Should().Be(ConnectorCredits.NotOnPlan);
        free.MaxBlocks.Should().Be(30);

        var pro = ConnectorCredits.For("pro", Caps("{}"));
        pro["check"].Should().Be(4);
        pro["equation"].Should().Be(3);
        pro["export.docx"].Should().Be(8);
        pro["import.ocr"].Should().Be(20);
        pro[ConnectorCredits.UnitBlocksKey].Should().Be(25, "a count of blocks, not a price");
        pro.HasCaps.Should().BeFalse();

        var tuned = ConnectorCredits.For("free", Caps("{\"creditPoints\":{\"equation\":4,\"export.docx\":3},\"maxEquationsPerDocument\":8}"));
        tuned["equation"].Should().Be(16);
        tuned["export.docx"].Should().Be(12, "the admin made it a Free action");
        tuned.MaxEquations.Should().Be(8);
    }

    [Fact]
    public void An_import_costs_2_per_25_blocks_plus_each_equation_figure_and_table()
    {
        var free = ConnectorCredits.For("free", Caps("{}"));
        var types = Enumerable.Repeat("paragraph", 27).Concat(["equation", "equation", "table", "figure"]).ToList();
        // 31 blocks: 2 units of 25 → 4 credits, two equations → 1.5, a table → 0.5, a figure → 0.25: 6.25 credits, 25 units.
        ConnectorCredits.ForImport(free, types).Should().Be(25);
        ConnectorCredits.Format(ConnectorCredits.ForImport(free, types)).Should().Be("6.25");
        ConnectorCredits.ForImport(free, ["paragraph"]).Should().Be(8);
        types.RemoveAt(types.Count - 1);
        ConnectorCredits.CapPassed(free, types).Should().BeNull("30 blocks is the cap, not past it");
        ConnectorCredits.CapPassed(free, [.. types, "paragraph"]).Should().Contain("30 blocks a document");
    }

    [Fact]
    public void Compile_and_export_prices_by_plan()
    {
        var free = ConnectorCredits.For("free", Caps("{}"));
        var pro = ConnectorCredits.For("pro", Caps("{}"));
        var docx = new Dictionary<string, JsonElement> { ["format"] = JsonDocument.Parse("\"docx\"").RootElement };
        // In units (quarter credits): a compile is 1 credit on both plans since 8 Dec 2026.
        ConnectorCredits.Before(free, "check_document", null).Points.Should().Be(4);
        ConnectorCredits.Before(pro, "check_document", null).Points.Should().Be(4);
        ConnectorCredits.Before(free, "export_document", null).Points.Should().Be(4);
        ConnectorCredits.Before(free, "export_document", docx).Points.Should().Be(ConnectorCredits.NotOnPlan);
        ConnectorCredits.Before(pro, "export_document", docx).Points.Should().Be(8);
        ConnectorCredits.Before(free, "add_figure_image", null).Should().Be(("figure", 1));
        var table = new Dictionary<string, JsonElement> { ["type"] = JsonDocument.Parse("\"table\"").RootElement };
        ConnectorCredits.Before(free, "add_block", table).Should().Be(("table", 2));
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
        eq.Refusal.Should().NotBeNull("an equation costs 0.75 and the month is used");

        for (var i = 0; i < 3; i++)
        {
            var d = await allowance.DecideMonthlyAsync(id, "export_document", pdf, default);
            d.Refusal.Should().BeNull($"free PDF {i + 1} of 3");
            d.Points.Should().Be(0);
            d.UsageNote.Should().StartWith("This PDF export was free: the month's 10 connector credits are used").And.Contain($"({2 - i} left today");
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

    [Fact]
    public async Task A_free_pdf_with_a_quarter_credit_left_says_it_is_left_not_that_the_credits_are_used()
    {
        // 8 Dec 2026: with 0.25 left and a PDF at 1, the note said "the month's 10 connector credits are used".
        var id = NewId("freepdfq");
        await SeedUserAsync(id);
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, DateTime.UtcNow), "39");
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();

        var d = await allowance.DecideMonthlyAsync(id, "export_document", Args(("format", "pdf")), default);

        d.Refusal.Should().BeNull();
        d.UsageNote.Should().Be("This PDF export was free: the 0.25 connector credits left this month don't cover it, and the plan " +
            "includes 3 free PDF exports a day once they don't (2 left today; new ones at midnight UTC).");
    }

    [Fact]
    public void The_free_pdf_note_says_are_used_only_when_none_are_left()
    {
        ConnectorAllowance.FreePdfNote(left: 2, cap: 40, freePdfCap: 3, freePdfLeft: 1).Should().StartWith(
            "This PDF export was free: the 0.5 connector credits left this month don't cover it");
        ConnectorAllowance.FreePdfNote(left: 0, cap: 40, freePdfCap: 3, freePdfLeft: 1).Should().Be(
            "This PDF export was free: the month's 10 connector credits are used, and the plan includes 3 free PDF exports a day " +
            "once they are (1 left today; new ones at midnight UTC).");
    }

    // ── Quarter credits (the owner, 8 Dec 2026, "option B") ─────────────────────────────────────────────────────────

    private (WebApplicationFactory<Program> Factory, IServiceScope Scope) Monthly()
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", "true");
        });
        _factories.Add(factory);
        return (factory, factory.Services.CreateScope());
    }

    private static Dictionary<string, JsonElement> Args(params (string Name, string Value)[] args) =>
        args.ToDictionary(a => a.Name, a => JsonDocument.Parse(JsonSerializer.Serialize(a.Value)).RootElement);

    [Fact]
    public async Task A_free_document_of_4_equations_a_table_a_figure_a_check_and_a_pdf_costs_5_75_credits()
    {
        var id = NewId("quarter");
        await SeedUserAsync(id);
        var (_, scope) = Monthly();
        using var _scope = scope;
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();

        ConnectorAllowance.Decision last = ConnectorAllowance.Decision.Run;
        for (var i = 0; i < 4; i++)
            (last = await allowance.DecideMonthlyAsync(id, "add_block", Args(("type", "equation")), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 0.75 credits; 7 of 10 connector credits left this month");
        (last = await allowance.DecideMonthlyAsync(id, "add_block", Args(("type", "table")), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 0.5 credits; 6.5 of 10");
        (last = await allowance.DecideMonthlyAsync(id, "add_figure_image", Args(), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 0.25 credits; 6.25 of 10");
        (last = await allowance.DecideMonthlyAsync(id, "check_document", Args(), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 1 credit; 5.25 of 10");
        (last = await allowance.DecideMonthlyAsync(id, "export_document", Args(("format", "pdf")), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 1 credit; 4.25 of 10");

        var month = (await allowance.MonthAsync(id))!;
        ConnectorCredits.Format(month.Used).Should().Be("5.75");
        ConnectorCredits.Format(month.Left).Should().Be("4.25");
    }

    [Fact]
    public async Task The_old_whole_credit_month_key_seeds_the_quarter_key_once()
    {
        var id = NewId("seed");
        await SeedUserAsync(id);
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        var now = DateTime.UtcNow;
        await cache.SetStringAsync(ConnectorAllowance.LegacyMonthKey(id, now), "3");

        var month = (await allowance.MonthAsync(id))!;
        month.Used.Should().Be(12, "3 credits spent before the switch are 12 quarter units");
        ConnectorCredits.Format(month.Left).Should().Be("7");
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("12");

        (await allowance.DecideMonthlyAsync(id, "add_block", Args(("type", "equation")), default)).Refusal.Should().BeNull();
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("15");
        (await cache.GetStringAsync(ConnectorAllowance.LegacyMonthKey(id, now))).Should().Be("3", "the old key is only read");

        // Once the new key exists, the old one is never read again.
        await cache.SetStringAsync(ConnectorAllowance.LegacyMonthKey(id, now), "9");
        (await allowance.MonthAsync(id))!.Used.Should().Be(15);
    }

    [Fact]
    public async Task Three_quarter_credit_spends_from_packs_use_one_pack_credit()
    {
        var id = NewId("change");
        await SeedUserAsync(id);
        await using (var db = CreateDbContext())
        {
            db.OperationCredits.Add(new OperationCredit { Id = Guid.NewGuid(), UserId = id, Delta = 2, Reason = "adjustment", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        var packs = scope.ServiceProvider.GetRequiredService<Lilia.Api.Services.OperationPacks>();
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, DateTime.UtcNow), "40"); // the month's 10 credits are used

        var spends = new List<ConnectorAllowance.Decision>();
        for (var i = 0; i < 3; i++)
        {
            var d = await allowance.DecideMonthlyAsync(id, "add_figure_image", Args(), default);
            d.Refusal.Should().BeNull($"figure {i + 1} is paid from packs");
            d.PackUnits.Should().Be(1);
            d.UsageNote.Should().StartWith("This action cost 0.25 credits, paid from the author's packs");
            spends.Add(d);
        }
        spends[0].Spend.Should().NotBeNull("the first spend takes a whole pack credit");
        spends.Skip(1).Should().OnlyContain(d => d.Spend == null, "the others are paid from its change");
        (await packs.BalanceAsync(id)).Should().Be(1, "three 0.25 spends used one pack credit");
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("1");
        ConnectorCredits.Format((await allowance.MonthAsync(id))!.Packs).Should().Be("1.25");

        // A failed call gives its units back to the change; the pack credit is not refunded.
        await allowance.GiveBackMonthlyAsync(spends[2], id);
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("2");
        (await packs.BalanceAsync(id)).Should().Be(1);

        // A check (1 credit, 4 units): the change's 2 units, then one more pack credit, 2 units of change left.
        var check = await allowance.DecideMonthlyAsync(id, "check_document", Args(), default);
        check.Refusal.Should().BeNull();
        (await packs.BalanceAsync(id)).Should().Be(0);
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("2");

        // 2 units of change and no pack credit: a 0.75 equation is refused, nothing spent.
        (await allowance.DecideMonthlyAsync(id, "add_block", Args(("type", "equation")), default)).Refusal.Should().NotBeNull();
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("2");
    }

    [Fact]
    public async Task What_is_left_of_the_month_is_used_before_packs()
    {
        // 8 Dec 2026, Oussama's upgrade test: with 0.5 left, a check (1 credit) was paid wholly from the pack and the
        // month's 0.5 was never used. Now the month's rest goes first and packs pay the difference.
        var id = NewId("split");
        await SeedUserAsync(id);
        await using (var db = CreateDbContext())
        {
            db.OperationCredits.Add(new OperationCredit { Id = Guid.NewGuid(), UserId = id, Delta = 1, Reason = "adjustment", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        var packs = scope.ServiceProvider.GetRequiredService<Lilia.Api.Services.OperationPacks>();
        var now = DateTime.UtcNow;
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, now), "38"); // 0.5 of the month's 10 left

        var check = await allowance.DecideMonthlyAsync(id, "check_document", Args(), default);
        check.Refusal.Should().BeNull();
        check.PackUnits.Should().Be(2, "the packs pay only what the month's 0.5 doesn't");
        check.Left.Should().Be(0);
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("40", "the month's 0.5 is used");
        (await packs.BalanceAsync(id)).Should().Be(0);
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("2");
        check.UsageNote.Should().StartWith("This action cost 1 credit: 0.5 from this month's connector credits, which are now used, and 0.5 from the author's packs");

        // A failed call gives each part back where it came from.
        await allowance.GiveBackMonthlyAsync(check, id);
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("38");
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("4");
    }

    [Fact]
    public async Task When_packs_cannot_pay_the_difference_the_month_is_left_as_it_was()
    {
        var id = NewId("short");
        await SeedUserAsync(id);
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        var now = DateTime.UtcNow;
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, now), "38");

        (await allowance.DecideMonthlyAsync(id, "check_document", Args(), default)).Refusal.Should().NotBeNull();
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("38");
    }

    [Fact]
    public void Prices_in_the_caps_are_credits_in_quarters_and_the_old_figure_or_table_fills_the_one_missing()
    {
        var rules = ConnectorCredits.For("free", Caps("""
            {"creditPoints": {"equation": 0.5, "figureOrTable": 1.25, "table": 0.75, "check": 0.3, "heading": -0.5,
                              "export.pdf": 2, "export.md": -1, "import.unitBlocks": 10}}
            """));
        rules["equation"].Should().Be(2);
        rules["table"].Should().Be(3, "the plan's own table price");
        rules["figure"].Should().Be(5, "figureOrTable fills the figure the plan doesn't set");
        rules["check"].Should().Be(4, "0.3 is not a quarter: the default stands");
        rules["heading"].Should().Be(0, "-0.5 is not -1: the default stands");
        rules["export.pdf"].Should().Be(8);
        rules["export.md"].Should().Be(ConnectorCredits.NotOnPlan);
        rules[ConnectorCredits.UnitBlocksKey].Should().Be(10);

        var legacy = ConnectorCredits.For("pro", Caps("""{"creditPoints": {"figureOrTable": 2}}"""));
        legacy["figure"].Should().Be(8);
        legacy["table"].Should().Be(8);

        ConnectorCredits.Format(35).Should().Be("8.75");
        ConnectorCredits.Format(40).Should().Be("10");
        ConnectorCredits.Format(2).Should().Be("0.5");
        ConnectorCredits.CreditsText(4).Should().Be("1 credit");
        ConnectorCredits.CreditsText(1).Should().Be("0.25 credits");
    }

    [Fact]
    public async Task The_free_and_pro_plans_store_the_quarter_prices_without_figure_or_table()
    {
        await using var db = CreateDbContext();
        foreach (var slug in new[] { "free", "pro" })
        {
            var plan = await db.Plans.AsNoTracking().SingleAsync(p => p.Slug == slug);
            var points = plan.Caps.RootElement.GetProperty(ConnectorCredits.PointsKey);
            points.GetProperty("equation").GetDecimal().Should().Be(0.75m, slug);
            points.GetProperty("table").GetDecimal().Should().Be(0.5m, slug);
            points.GetProperty("figure").GetDecimal().Should().Be(0.25m, slug);
            points.GetProperty("check").GetDecimal().Should().Be(1, slug);
            points.GetProperty("export.pdf").GetDecimal().Should().Be(1, slug);
            points.TryGetProperty("figureOrTable", out _).Should().BeFalse(slug);
            var rules = ConnectorCredits.For(slug, plan.Caps.RootElement);
            (rules["equation"], rules["table"], rules["figure"], rules["check"]).Should().Be((3, 2, 1, 4), slug);
        }
    }

    // ── The credits counter (the owner, 8 Dec 2026: "a counter saying credits left after each response") ────────────

    private HttpClient CallerWith(string userId, bool monthly)
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", monthly ? "true" : "false");
            b.UseSetting("Mcp:CallsPerMinute", "1000");
        });
        _factories.Add(factory);
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return c;
    }

    /// <summary>Every text block of a reply, for the counter, which a reply that isn't JSON carries as its last block.</summary>
    private static async Task<(bool IsError, List<string> Texts)> CallAllAsync(HttpClient client, string tool, object? args = null)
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
        return (isError, result.GetProperty("content").EnumerateArray().Select(b => b.GetProperty("text").GetString()!).ToList());
    }

    /// <summary>The reply's counter: the liliaCredits field of a JSON reply, else its last block; null when there is none.</summary>
    private static string? CounterOf(List<string> texts)
    {
        var first = texts[0].TrimEnd();
        if (first.StartsWith('{') && first.EndsWith('}')
            && JsonDocument.Parse(first).RootElement.TryGetProperty(ConnectorAllowance.CounterField, out var field))
            return field.GetString();
        return texts.Count > 1 && texts[^1].StartsWith(ConnectorAllowance.CounterPrefix) ? texts[^1] : null;
    }

    [Fact]
    public async Task A_read_and_a_write_each_carry_the_credits_left()
    {
        var id = NewId("counter");
        await SeedUserAsync(id);
        var client = Caller(id);

        CounterOf((await CallAllAsync(client, "whoami")).Texts).Should().Be("Lilia credits: 10 of 10 left this month");
        CounterOf((await CallAllAsync(client, "list_documents")).Texts).Should().Be("Lilia credits: 10 of 10 left this month");
        var docId = await NewDocumentAsync(client);

        var eq = await CallAllAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"E = mc^2\"}" });
        eq.IsError.Should().BeFalse(eq.Texts[0]);
        var reply = JsonDocument.Parse(eq.Texts[0]).RootElement;
        reply.GetProperty("usage").GetString().Should().StartWith("This action cost 0.75 credits; 9.25 of 10", "the usage note stays");
        CounterOf(eq.Texts).Should().Be("Lilia credits: 9.25 of 10 left this month");
        reply.EnumerateObject().Last().Name.Should().Be(ConnectorAllowance.CounterField, "the counter comes last");

        CounterOf((await CallAllAsync(client, "get_outline", new { documentId = docId })).Texts).Should().Be("Lilia credits: 9.25 of 10 left this month");
        var who = await CallAllAsync(client, "whoami");
        CounterOf(who.Texts).Should().Be("Lilia credits: 9.25 of 10 left this month");
        JsonDocument.Parse(who.Texts[0]).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal()
            .Should().Be(9.25m, "whoami's own credits object is untouched");
    }

    [Fact]
    public async Task A_refusal_carries_the_credits_left()
    {
        var id = NewId("cntrefuse");
        await SeedUserAsync(id);
        var client = Caller(id);
        var docId = await NewDocumentAsync(client);

        var docx = await CallAllAsync(client, "export_document", new { documentId = docId, format = "docx" });
        docx.IsError.Should().BeTrue();
        docx.Texts[0].Should().StartWith("A Word export is part of Lilia Pro", "the refusal itself is unchanged");
        CounterOf(docx.Texts).Should().Be("Lilia credits: 10 of 10 left this month");

        using (var scope = _factories[^1].Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IDistributedCache>()
                .SetStringAsync(ConnectorAllowance.MonthKey(id, DateTime.UtcNow), "39"); // 0.25 left
        var eq = await CallAllAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"x\"}" });
        eq.IsError.Should().BeTrue("an equation costs 0.75 and 0.25 is left");
        CounterOf(eq.Texts).Should().Be("Lilia credits: 0.25 of 10 left this month");
    }

    [Fact]
    public async Task The_counter_adds_pack_credits_when_there_are_some()
    {
        var id = NewId("cntpacks");
        await SeedUserAsync(id);
        await using (var db = CreateDbContext())
        {
            db.OperationCredits.Add(new OperationCredit { Id = Guid.NewGuid(), UserId = id, Delta = 12, Reason = "adjustment", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var client = Caller(id);
        CounterOf((await CallAllAsync(client, "list_documents")).Texts).Should().Be("Lilia credits: 10 of 10 left this month, plus 12 pack credits");

        ConnectorAllowance.Counter(3, 40, 4).Should().Be("Lilia credits: 0.75 of 10 left this month, plus 1 pack credit");
        ConnectorAllowance.Counter(0, 40, 5).Should().Be("Lilia credits: 0 of 10 left this month, plus 1.25 pack credits");
    }

    [Fact]
    public async Task A_plan_without_a_monthly_limit_says_so()
    {
        var id = NewId("cntbeta");
        await SeedUserAsync(id);
        await GivePlanAsync(id, "beta");
        var client = Caller(id);
        CounterOf((await CallAllAsync(client, "list_documents")).Texts).Should().Be("Lilia credits: no monthly limit");
        CounterOf((await CallAllAsync(client, "whoami")).Texts).Should().Be("Lilia credits: no monthly limit");
    }

    [Fact]
    public async Task With_monthly_credits_off_there_is_no_counter()
    {
        var id = NewId("cntoff");
        await SeedUserAsync(id);
        var client = CallerWith(id, monthly: false);
        foreach (var tool in new[] { "whoami", "list_documents" })
        {
            var reply = await CallAllAsync(client, tool);
            CounterOf(reply.Texts).Should().BeNull(tool);
            reply.Texts.Should().NotContain(t => t.Contains("Lilia credits"), tool);
        }
    }

    [Fact]
    public void The_server_instructions_ask_to_end_each_answer_that_used_lilia_with_the_counter()
    {
        var instructions = LiliaMcpTools.Instructions.ReplaceLineEndings(" ");
        instructions.Should().Contain("When a reply used Lilia's tools, end it with the latest \"Lilia credits: ...\" line from their results")
            .And.Contain($"(JSON: {ConnectorAllowance.CounterField}), on its own line, exactly as given.")
            .And.Contain("Don't add it to replies that didn't use Lilia.");
        ConnectorAllowance.CounterPrefix.Should().Be("Lilia credits: ", "the instructions name it");
    }
}
