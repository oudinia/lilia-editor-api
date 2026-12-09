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
/// on: reads and text cost 0; since 8 Dec 2026 ("option B", quarter credits) priced in quarter credits; since 9 Dec 2026
/// (the owner: "5× and 8×", "just a ×10 for points") every price and allowance ×10 so a credit buys what it did: Free 100
/// a month, Pro 500, Pro Plus 800; an equation 7.5, a table 5, a figure 2.5, a compile, check or PDF 10 on both plans;
/// Word and other exports are Pro only on Free; Free documents hold 30 blocks, 5 equations, 3 figures and tables; the 25
/// actions a day stay as a guard; every counted reply says what it cost and what is left.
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
        Cap("free", ConnectorCredits.CapKey).Should().Be(100);
        Cap("pro", ConnectorCredits.CapKey).Should().Be(500);
        Cap("pro_plus", ConnectorCredits.CapKey).Should().Be(800, "9 Dec 2026: 8×, no longer unlimited");
        Cap("free", "aiCreditsPerMonth").Should().Be(100, "Ask Lilia: 1×, 5×, 8×");
        Cap("pro", "aiCreditsPerMonth").Should().Be(500);
        Cap("pro_plus", "aiCreditsPerMonth").Should().Be(800);
        Cap("free", ConnectorCredits.MaxBlocksKey).Should().Be(30);
        Cap("free", ConnectorCredits.MaxEquationsKey).Should().Be(5);
        Cap("free", ConnectorCredits.MaxFiguresTablesKey).Should().Be(3);
        Cap("pro", ConnectorCredits.MaxBlocksKey).Should().Be(-1);
    }

    [Fact]
    public async Task Free_reads_and_text_cost_nothing_an_equation_7_5_and_each_reply_says_the_cost_and_what_is_left()
    {
        var id = NewId("free");
        await SeedUserAsync(id);
        var client = Caller(id);

        for (var i = 0; i < 5; i++)
            (await CallAsync(client, "list_documents")).IsError.Should().BeFalse("reads are free");
        var docId = await NewDocumentAsync(client);

        var para = await CallAsync(client, "add_block", new { documentId = docId, type = "paragraph", content = "{\"text\":\"Hello.\"}" });
        para.IsError.Should().BeFalse(para.Text);
        Usage(para.Text).Should().StartWith("This action cost 0 credits; 100 of 100 connector credits left this month");

        var eq = await CallAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"E = mc^2\"}" });
        eq.IsError.Should().BeFalse(eq.Text);
        Usage(eq.Text).Should().StartWith("This action cost 7.5 credits; 92.5 of 100");

        var who = await CallAsync(client, "whoami");
        var root = JsonDocument.Parse(who.Text).RootElement;
        root.GetProperty("summary").GetString().Should().Contain("92.5 of 100 connector credits left this month");
        var credits = root.GetProperty("credits");
        credits.GetProperty("monthlyCredits").GetDecimal().Should().Be(100);
        credits.GetProperty("leftThisMonth").GetDecimal().Should().Be(92.5m);
        var points = credits.GetProperty("points");
        points.GetProperty("points").GetProperty("equation").GetDecimal().Should().Be(7.5m);
        points.GetProperty("points").GetProperty("table").GetDecimal().Should().Be(5);
        points.GetProperty("points").GetProperty("figure").GetDecimal().Should().Be(2.5m);
        points.GetProperty("points").GetProperty("check").GetDecimal().Should().Be(10);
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
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal().Should().Be(100);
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
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal().Should().Be(62.5m, "five at 7.5; the refused one cost nothing");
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
        refused.Text.Should().Contain("5 equations per document", "the editor's own refusal of a change past a cap (DocumentCapLock)");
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
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal().Should().Be(100);
    }

    [Fact]
    public async Task Pro_has_500_credits_and_no_document_caps()
    {
        var id = NewId("pro");
        await SeedUserAsync(id);
        await GivePlanAsync(id, "pro");
        var client = Caller(id);
        var docId = await NewDocumentAsync(client);
        for (var i = 0; i < 6; i++)
            (await CallAsync(client, "add_block", new { documentId = docId, type = "equation", content = $"{{\"latex\":\"x_{i}\"}}" })).IsError.Should().BeFalse("Pro has no caps");
        var who = await CallAsync(client, "whoami");
        JsonDocument.Parse(who.Text).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal().Should().Be(455m, "six equations at 7.5");
    }

    private static JsonElement Caps(string json) => JsonDocument.Parse(json).RootElement;

    [Fact]
    public void The_rules_are_the_plans_over_the_defaults()
    {
        // In units: quarter credits (8 Dec 2026), of the credits counted ten to one (9 Dec 2026).
        var free = ConnectorCredits.For("free", Caps("{}"));
        free["equation"].Should().Be(30);
        free["table"].Should().Be(20);
        free["figure"].Should().Be(10);
        free["check"].Should().Be(40);
        free["export.pdf"].Should().Be(40, "the owner, 7 Dec: a trial can end with a PDF");
        free["export.docx"].Should().Be(ConnectorCredits.NotOnPlan);
        free["import.ocr"].Should().Be(ConnectorCredits.NotOnPlan);
        free.MaxBlocks.Should().Be(30);

        var pro = ConnectorCredits.For("pro", Caps("{}"));
        pro["check"].Should().Be(40);
        pro["equation"].Should().Be(30);
        pro["export.docx"].Should().Be(80);
        pro["import.ocr"].Should().Be(200);
        pro[ConnectorCredits.UnitBlocksKey].Should().Be(25, "a count of blocks, not a price");
        pro.HasCaps.Should().BeFalse();

        var tuned = ConnectorCredits.For("free", Caps("{\"creditPoints\":{\"equation\":40,\"export.docx\":30},\"maxEquationsPerDocument\":8}"));
        tuned["equation"].Should().Be(160);
        tuned["export.docx"].Should().Be(120, "the admin made it a Free action");
        tuned.MaxEquations.Should().Be(8);
    }

    [Fact]
    public void An_import_costs_20_per_25_blocks_plus_each_equation_figure_and_table()
    {
        var free = ConnectorCredits.For("free", Caps("{}"));
        var types = Enumerable.Repeat("paragraph", 27).Concat(["equation", "equation", "table", "figure"]).ToList();
        // 31 blocks: 2 units of 25 → 40 credits, two equations → 15, a table → 5, a figure → 2.5: 62.5 credits, 250 units.
        ConnectorCredits.ForImport(free, types).Should().Be(250);
        ConnectorCredits.Format(ConnectorCredits.ForImport(free, types)).Should().Be("62.5");
        ConnectorCredits.ForImport(free, ["paragraph"]).Should().Be(80);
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
        // In units (quarter credits): a compile is 10 credits on both plans since 9 Dec 2026 (1 before).
        ConnectorCredits.Before(free, "check_document", null).Points.Should().Be(40);
        ConnectorCredits.Before(pro, "check_document", null).Points.Should().Be(40);
        ConnectorCredits.Before(free, "export_document", null).Points.Should().Be(40);
        ConnectorCredits.Before(free, "export_document", docx).Points.Should().Be(ConnectorCredits.NotOnPlan);
        ConnectorCredits.Before(pro, "export_document", docx).Points.Should().Be(80);
        ConnectorCredits.Before(free, "add_figure_image", null).Should().Be(("figure", 10));
        var table = new Dictionary<string, JsonElement> { ["type"] = JsonDocument.Parse("\"table\"").RootElement };
        ConnectorCredits.Before(free, "add_block", table).Should().Be(("table", 20));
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
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, DateTime.UtcNow), "400"); // the month's 100 credits are used
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        var pdf = new Dictionary<string, JsonElement> { ["format"] = JsonDocument.Parse("\"pdf\"").RootElement };

        var eq = await allowance.DecideMonthlyAsync(id, "add_block",
            new Dictionary<string, JsonElement> { ["type"] = JsonDocument.Parse("\"equation\"").RootElement }, default);
        eq.Refusal.Should().NotBeNull("an equation costs 7.5 and the month is used");

        for (var i = 0; i < 3; i++)
        {
            var d = await allowance.DecideMonthlyAsync(id, "export_document", pdf, default);
            d.Refusal.Should().BeNull($"free PDF {i + 1} of 3");
            d.Points.Should().Be(0);
            d.UsageNote.Should().StartWith("This PDF export was free: the month's 100 connector credits are used").And.Contain($"({2 - i} left today");
            if (i == 0)
            {
                // A failed export gives its free PDF back.
                await allowance.GiveBackMonthlyAsync(d);
                (await allowance.DecideMonthlyAsync(id, "export_document", pdf, default)).Refusal.Should().BeNull();
            }
        }
        (await allowance.DecideMonthlyAsync(id, "export_document", pdf, default)).Refusal
            .Should().StartWith("This action costs 10 credits, and this month's 100 connector credits are used.")
            .And.Contain("Today's 3 free PDF exports are used too; new ones at midnight UTC.");
    }

    [Fact]
    public async Task A_free_pdf_with_a_quarter_credit_left_says_it_is_left_not_that_the_credits_are_used()
    {
        // 8 Dec 2026: with 0.25 left and a PDF at 1, the note said "the month's 10 connector credits are used" (a PDF is 10
        // of 100 since 9 Dec 2026).
        var id = NewId("freepdfq");
        await SeedUserAsync(id);
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, DateTime.UtcNow), "399");
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();

        var d = await allowance.DecideMonthlyAsync(id, "export_document", Args(("format", "pdf")), default);

        d.Refusal.Should().BeNull();
        d.UsageNote.Should().Be("This PDF export was free: the 0.25 connector credits left this month don't cover it, and the plan " +
            "includes 3 free PDF exports a day once they don't (2 left today; new ones at midnight UTC).");
    }

    [Fact]
    public void The_free_pdf_note_says_are_used_only_when_none_are_left()
    {
        ConnectorAllowance.FreePdfNote(left: 2, cap: 400, freePdfCap: 3, freePdfLeft: 1).Should().StartWith(
            "This PDF export was free: the 0.5 connector credits left this month don't cover it");
        ConnectorAllowance.FreePdfNote(left: 0, cap: 400, freePdfCap: 3, freePdfLeft: 1).Should().Be(
            "This PDF export was free: the month's 100 connector credits are used, and the plan includes 3 free PDF exports a day " +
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
    public async Task A_free_document_of_4_equations_a_table_a_figure_a_check_and_a_pdf_costs_57_5_credits()
    {
        var id = NewId("quarter");
        await SeedUserAsync(id);
        var (_, scope) = Monthly();
        using var _scope = scope;
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();

        ConnectorAllowance.Decision last = ConnectorAllowance.Decision.Run;
        for (var i = 0; i < 4; i++)
            (last = await allowance.DecideMonthlyAsync(id, "add_block", Args(("type", "equation")), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 7.5 credits; 70 of 100 connector credits left this month");
        (last = await allowance.DecideMonthlyAsync(id, "add_block", Args(("type", "table")), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 5 credits; 65 of 100");
        (last = await allowance.DecideMonthlyAsync(id, "add_figure_image", Args(), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 2.5 credits; 62.5 of 100");
        (last = await allowance.DecideMonthlyAsync(id, "check_document", Args(), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 10 credits; 52.5 of 100");
        (last = await allowance.DecideMonthlyAsync(id, "export_document", Args(("format", "pdf")), default)).Refusal.Should().BeNull();
        last.UsageNote.Should().StartWith("This action cost 10 credits; 42.5 of 100");

        var month = (await allowance.MonthAsync(id))!;
        ConnectorCredits.Format(month.Used).Should().Be("57.5");
        ConnectorCredits.Format(month.Left).Should().Be("42.5");
    }

    [Fact]
    public async Task The_older_month_keys_seed_the_new_key_once_the_quarter_key_x10_and_the_whole_credit_key_x40()
    {
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        var now = DateTime.UtcNow;

        // The quarter-credit key (8 Dec 2026): its units ×10, and it wins over the whole-credit key.
        var id = NewId("seedq");
        await SeedUserAsync(id);
        await cache.SetStringAsync(ConnectorAllowance.QuarterMonthKey(id, now), "12");
        await cache.SetStringAsync(ConnectorAllowance.LegacyMonthKey(id, now), "9");

        var month = (await allowance.MonthAsync(id))!;
        month.Used.Should().Be(120, "3 credits (12 quarter units) spent before 9 Dec 2026 are 30 credits now, 120 units");
        ConnectorCredits.Format(month.Left).Should().Be("70");
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("120");

        (await allowance.DecideMonthlyAsync(id, "add_block", Args(("type", "equation")), default)).Refusal.Should().BeNull();
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("150");
        (await cache.GetStringAsync(ConnectorAllowance.QuarterMonthKey(id, now))).Should().Be("12", "the old key is only read");

        // Once the new key exists, the old ones are never read again.
        await cache.SetStringAsync(ConnectorAllowance.QuarterMonthKey(id, now), "36");
        (await allowance.MonthAsync(id))!.Used.Should().Be(150);

        // Only the whole-credit key (before 8 Dec 2026): its credits ×4 ×10.
        var old = NewId("seedw");
        await SeedUserAsync(old);
        await cache.SetStringAsync(ConnectorAllowance.LegacyMonthKey(old, now), "3");
        (await allowance.MonthAsync(old))!.Used.Should().Be(120, "3 whole credits are 12 quarter units, 120 now");
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(old, now))).Should().Be("120");
        await cache.SetStringAsync(ConnectorAllowance.LegacyMonthKey(old, now), "9");
        (await allowance.MonthAsync(old))!.Used.Should().Be(120);
    }

    [Fact]
    public async Task The_old_pack_change_key_moves_once_x10()
    {
        var id = NewId("chgkey");
        await SeedUserAsync(id);
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        await cache.SetStringAsync(ConnectorAllowance.LegacyPackChangeKey(id), "2"); // 0.5 credits of change before 9 Dec 2026

        ConnectorCredits.Format((await allowance.MonthAsync(id))!.Packs).Should().Be("5", "2 old units of change are 20 units, 5 credits");
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("20");
        (await cache.GetStringAsync(ConnectorAllowance.LegacyPackChangeKey(id))).Should().BeNull("the old change is moved, not copied");

        // Moved once: an old key written again is not read while the new one exists.
        await cache.SetStringAsync(ConnectorAllowance.LegacyPackChangeKey(id), "3");
        (await allowance.MonthAsync(id))!.Packs.Should().Be(20);
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("20");
    }

    [Fact]
    public async Task Two_2_5_credit_spends_from_packs_use_five_pack_credits_the_change_carried_between_them()
    {
        var id = NewId("change");
        await SeedUserAsync(id);
        await using (var db = CreateDbContext())
        {
            db.OperationCredits.Add(new OperationCredit { Id = Guid.NewGuid(), UserId = id, Delta = 13, Reason = "adjustment", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        var packs = scope.ServiceProvider.GetRequiredService<Lilia.Api.Services.OperationPacks>();
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, DateTime.UtcNow), "400"); // the month's 100 credits are used

        // A figure (2.5 credits, 10 units): three whole pack credits, 2 units (0.5) kept as change.
        var first = await allowance.DecideMonthlyAsync(id, "add_figure_image", Args(), default);
        first.Refusal.Should().BeNull("the figure is paid from packs");
        first.PackUnits.Should().Be(10);
        first.UsageNote.Should().StartWith("This action cost 2.5 credits, paid from the author's packs");
        first.Spend.Should().NotBeNull();
        (await packs.BalanceAsync(id)).Should().Be(10);
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("2");
        ConnectorCredits.Format((await allowance.MonthAsync(id))!.Packs).Should().Be("10.5");

        // A second one: the change's 2 units, then two more pack credits, no change left.
        var second = await allowance.DecideMonthlyAsync(id, "add_figure_image", Args(), default);
        second.Refusal.Should().BeNull();
        second.PackUnits.Should().Be(10);
        (await packs.BalanceAsync(id)).Should().Be(8, "two 2.5 spends used five pack credits");
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("0");

        // A failed call gives its units back to the change; the pack credits are not refunded.
        await allowance.GiveBackMonthlyAsync(second, id);
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("10");
        (await packs.BalanceAsync(id)).Should().Be(8);

        // A check (10 credits, 40 units): the change's 10 units, then eight pack credits (32), 2 units of change left.
        var check = await allowance.DecideMonthlyAsync(id, "check_document", Args(), default);
        check.Refusal.Should().BeNull();
        (await packs.BalanceAsync(id)).Should().Be(0);
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("2");

        // 2 units of change and no pack credit: a 7.5 equation is refused, nothing spent.
        (await allowance.DecideMonthlyAsync(id, "add_block", Args(("type", "equation")), default)).Refusal.Should().NotBeNull();
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("2");
    }

    [Fact]
    public async Task What_is_left_of_the_month_is_used_before_packs()
    {
        // 8 Dec 2026, Oussama's upgrade test: with 0.5 left, a check (1 credit then, 10 since 9 Dec 2026) was paid wholly
        // from the pack and the month's 0.5 was never used. Now the month's rest goes first and packs pay the difference.
        var id = NewId("split");
        await SeedUserAsync(id);
        await using (var db = CreateDbContext())
        {
            db.OperationCredits.Add(new OperationCredit { Id = Guid.NewGuid(), UserId = id, Delta = 10, Reason = "adjustment", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var (_, scope) = Monthly();
        using var _scope = scope;
        var cache = scope.ServiceProvider.GetRequiredService<IDistributedCache>();
        var allowance = scope.ServiceProvider.GetRequiredService<ConnectorAllowance>();
        var packs = scope.ServiceProvider.GetRequiredService<Lilia.Api.Services.OperationPacks>();
        var now = DateTime.UtcNow;
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, now), "398"); // 0.5 of the month's 100 left

        var check = await allowance.DecideMonthlyAsync(id, "check_document", Args(), default);
        check.Refusal.Should().BeNull();
        check.PackUnits.Should().Be(38, "the packs pay only what the month's 0.5 doesn't");
        check.Left.Should().Be(0);
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("400", "the month's 0.5 is used");
        (await packs.BalanceAsync(id)).Should().Be(0, "9.5 credits take ten whole pack credits");
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("2");
        check.UsageNote.Should().StartWith("This action cost 10 credits: 0.5 from this month's connector credits, which are now used, and 9.5 from the author's packs");

        // A failed call gives each part back where it came from.
        await allowance.GiveBackMonthlyAsync(check, id);
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("398");
        (await cache.GetStringAsync(ConnectorAllowance.PackChangeKey(id))).Should().Be("40");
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
        await cache.SetStringAsync(ConnectorAllowance.MonthKey(id, now), "398"); // 0.5 left, a check is 10

        (await allowance.DecideMonthlyAsync(id, "check_document", Args(), default)).Refusal.Should().NotBeNull();
        (await cache.GetStringAsync(ConnectorAllowance.MonthKey(id, now))).Should().Be("398");
    }

    [Fact]
    public void Prices_in_the_caps_are_credits_in_quarters_and_the_old_figure_or_table_fills_the_one_missing()
    {
        var rules = ConnectorCredits.For("free", Caps("""
            {"creditPoints": {"equation": 5, "figureOrTable": 12.5, "table": 7.5, "check": 2.3, "heading": -0.5,
                              "export.pdf": 20, "export.md": -1, "import.unitBlocks": 10}}
            """));
        rules["equation"].Should().Be(20);
        rules["table"].Should().Be(30, "the plan's own table price");
        rules["figure"].Should().Be(50, "figureOrTable fills the figure the plan doesn't set");
        rules["check"].Should().Be(40, "2.3 is not a quarter: the default stands");
        rules["heading"].Should().Be(0, "-0.5 is not -1: the default stands");
        rules["export.pdf"].Should().Be(80);
        rules["export.md"].Should().Be(ConnectorCredits.NotOnPlan);
        rules[ConnectorCredits.UnitBlocksKey].Should().Be(10);

        var legacy = ConnectorCredits.For("pro", Caps("""{"creditPoints": {"figureOrTable": 20}}"""));
        legacy["figure"].Should().Be(80);
        legacy["table"].Should().Be(80);

        ConnectorCredits.Format(35).Should().Be("8.75");
        ConnectorCredits.Format(40).Should().Be("10");
        ConnectorCredits.Format(400).Should().Be("100");
        ConnectorCredits.Format(30).Should().Be("7.5");
        ConnectorCredits.Format(2).Should().Be("0.5");
        ConnectorCredits.CreditsText(4).Should().Be("1 credit");
        ConnectorCredits.CreditsText(1).Should().Be("0.25 credits");
        ConnectorCredits.CreditsText(40).Should().Be("10 credits");
    }

    [Fact]
    public async Task The_free_pro_and_pro_plus_plans_store_the_prices_x10_without_figure_or_table()
    {
        await using var db = CreateDbContext();
        // Pro Plus has Pro's prices since 9 Dec 2026 (it had no monthly limit before).
        foreach (var slug in new[] { "free", "pro", "pro_plus" })
        {
            var plan = await db.Plans.AsNoTracking().SingleAsync(p => p.Slug == slug);
            var points = plan.Caps.RootElement.GetProperty(ConnectorCredits.PointsKey);
            points.GetProperty("equation").GetDecimal().Should().Be(7.5m, slug);
            points.GetProperty("table").GetDecimal().Should().Be(5, slug);
            points.GetProperty("figure").GetDecimal().Should().Be(2.5m, slug);
            points.GetProperty("check").GetDecimal().Should().Be(10, slug);
            points.GetProperty("export.pdf").GetDecimal().Should().Be(10, slug);
            points.GetProperty(ConnectorCredits.UnitBlocksKey).GetInt32().Should().Be(25, $"{slug}: a count of blocks, not a price");
            points.TryGetProperty("figureOrTable", out _).Should().BeFalse(slug);
            var rules = ConnectorCredits.For(slug, plan.Caps.RootElement);
            (rules["equation"], rules["table"], rules["figure"], rules["check"]).Should().Be((30, 20, 10, 40), slug);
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

        CounterOf((await CallAllAsync(client, "whoami")).Texts).Should().Be("Lilia credits: 100 of 100 left this month");
        CounterOf((await CallAllAsync(client, "list_documents")).Texts).Should().Be("Lilia credits: 100 of 100 left this month");
        var docId = await NewDocumentAsync(client);

        var eq = await CallAllAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"E = mc^2\"}" });
        eq.IsError.Should().BeFalse(eq.Texts[0]);
        var reply = JsonDocument.Parse(eq.Texts[0]).RootElement;
        reply.GetProperty("usage").GetString().Should().StartWith("This action cost 7.5 credits; 92.5 of 100", "the usage note stays");
        CounterOf(eq.Texts).Should().Be("Lilia credits: 92.5 of 100 left this month");
        reply.EnumerateObject().Last().Name.Should().Be(ConnectorAllowance.CounterField, "the counter comes last");

        CounterOf((await CallAllAsync(client, "get_outline", new { documentId = docId })).Texts).Should().Be("Lilia credits: 92.5 of 100 left this month");
        var who = await CallAllAsync(client, "whoami");
        CounterOf(who.Texts).Should().Be("Lilia credits: 92.5 of 100 left this month");
        JsonDocument.Parse(who.Texts[0]).RootElement.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal()
            .Should().Be(92.5m, "whoami's own credits object is untouched");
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
        CounterOf(docx.Texts).Should().Be("Lilia credits: 100 of 100 left this month");

        using (var scope = _factories[^1].Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IDistributedCache>()
                .SetStringAsync(ConnectorAllowance.MonthKey(id, DateTime.UtcNow), "399"); // 0.25 left
        var eq = await CallAllAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"x\"}" });
        eq.IsError.Should().BeTrue("an equation costs 7.5 and 0.25 is left");
        CounterOf(eq.Texts).Should().Be("Lilia credits: 0.25 of 100 left this month");
    }

    [Fact]
    public async Task The_counter_adds_pack_credits_when_there_are_some()
    {
        var id = NewId("cntpacks");
        await SeedUserAsync(id);
        await using (var db = CreateDbContext())
        {
            db.OperationCredits.Add(new OperationCredit { Id = Guid.NewGuid(), UserId = id, Delta = 120, Reason = "adjustment", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var client = Caller(id);
        CounterOf((await CallAllAsync(client, "list_documents")).Texts).Should().Be("Lilia credits: 100 of 100 left this month, plus 120 pack credits");

        ConnectorAllowance.Counter(3, 400, 4).Should().Be("Lilia credits: 0.75 of 100 left this month, plus 1 pack credit");
        ConnectorAllowance.Counter(0, 400, 5).Should().Be("Lilia credits: 0 of 100 left this month, plus 1.25 pack credits");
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
