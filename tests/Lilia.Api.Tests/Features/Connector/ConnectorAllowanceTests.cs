using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lilia.Api.Tests.Features.Connector;

/// <summary>
/// The connector's daily allowance (the owner: "Free 50/day, Pro unlimited" on 5 Nov 2026, 25 a day from 10 Nov): Free's 26th
/// action of the day is refused as a tool error that says the limit and when it renews (no offer: 30 Nov 2026), the help tools stay open, and Pro and
/// staff aren't counted. Applied with the other plan limits, so these callers turn them on.
/// </summary>
public class ConnectorAllowanceTests : IntegrationTestBase, IDisposable
{
    private const string Staff = "allow_staff_account";
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public ConnectorAllowanceTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    private HttpClient Caller(string userId)
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Entitlements:StaffUserIds:0", Staff);
            b.UseSetting("Mcp:CallsPerMinute", "1000");
        });
        _factories.Add(factory);
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return c;
    }

    private static string NewId(string what) => $"allow_{what}_{Guid.NewGuid():N}"[..36];

    /// <summary>One tools/call: whether it was refused as a tool error, and its text.</summary>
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

    [Fact]
    public async Task The_plans_carry_the_allowance_free_25_pro_500_and_the_others_no_limit()
    {
        await using var db = CreateDbContext();
        var caps = await db.Plans.AsNoTracking().ToDictionaryAsync(p => p.Slug, p => p.Caps.RootElement.GetProperty("mcpActionsPerDay").GetInt32());
        caps["free"].Should().Be(25);
        caps["pro"].Should().Be(500, "a safety cap only (the owner, 10 Nov 2026)");
        caps.Where(c => c.Key is not ("free" or "pro")).Should().OnlyContain(c => c.Value == -1);
    }

    [Fact]
    public async Task Free_gets_25_actions_a_day_then_a_tool_error_with_the_limit_and_its_renewal_while_help_stays_open()
    {
        var id = NewId("free");
        await SeedUserAsync(id);
        var client = Caller(id);

        for (var i = 0; i < 25; i++)
            (await CallAsync(client, "list_documents")).IsError.Should().BeFalse($"action {i + 1} of 25 is within the allowance");

        var refused = await CallAsync(client, "list_documents");
        refused.IsError.Should().BeTrue();
        refused.Text.Should().Contain("25 connector actions a day").And.Contain("(midnight UTC, ")
            .And.EndWith("Plans and prices: https://liliaeditor.com/#pricing");
        // 30 Nov 2026 (launch-bot #302), OpenAI's app rules: an app "must not display subscription plans, initiate new
        // subscriptions, or promote upgrades" and may not "link directly to a checkout or other transactional page".
        // The limit, its renewal and one plain link to the plans page; no offer, no price, no page where something is bought.
        refused.Text.Should().NotContain("Pro allows").And.NotContain("far more").And.NotContainEquivalentOf("upgrade")
            .And.NotContainEquivalentOf("buy").And.NotContain("€").And.NotContain("$")
            .And.NotContain("/settings/billing").And.NotContain("plans=1").And.NotContainEquivalentOf("checkout");
        System.Text.RegularExpressions.Regex.Matches(refused.Text, "https?://").Should().HaveCount(1, "the plans page is the only link");

        (await CallAsync(client, "search_help", new { query = "export" })).IsError.Should().BeFalse("help doesn't count");
    }

    private static string DayKey(string userId) => $"mcp-actions:{userId}:{DateTime.UtcNow:yyyy-MM-dd}";

    private async Task<int> UsedAsync(string userId) =>
        int.TryParse(await _factories[^1].Services.GetRequiredService<IDistributedCache>().GetStringAsync(DayKey(userId)), out var n) ? n : 0;

    // 30 Nov 2026 (launch-bot #302, the owner: the usage line only when it matters): nothing while more than 5 actions
    // are left, then "N of 25 actions left today" on each of the last ones.
    [Fact]
    public async Task The_usage_line_shows_only_on_the_last_five_actions_of_the_day()
    {
        var id = NewId("usage");
        await SeedUserAsync(id);
        var client = Caller(id);

        for (var i = 1; i <= 19; i++)
        {
            var quiet = await CallAsync(client, "list_documents");
            quiet.IsError.Should().BeFalse();
            quiet.Text.Should().NotContain("usage", $"action {i} leaves {25 - i}: more than 5");
        }
        for (var left = 5; left >= 1; left--)
        {
            var low = await CallAsync(client, "list_documents");
            low.IsError.Should().BeFalse();
            var json = JsonDocument.Parse(low.Text).RootElement;
            json.GetProperty("usage").GetString().Should().Be($"{left} of 25 actions left today");
            json.TryGetProperty("documents", out _).Should().BeTrue("the reply itself is untouched");
        }
        var last = JsonDocument.Parse((await CallAsync(client, "list_documents")).Text).RootElement;
        last.GetProperty("usage").GetString().Should().Be("0 of 25 actions left today; new ones at midnight UTC");
        // Tools that don't count never carry it.
        (await CallAsync(client, "whoami")).Text.Should().NotContain("\"usage\"");
        (await CallAsync(client, "search_help", new { query = "export" })).Text.Should().NotContain("\"usage\"");
        (await CallAsync(client, "list_documents")).IsError.Should().BeTrue("the 26th is refused, as before");
    }

    [Fact]
    public async Task No_usage_line_on_a_plan_without_a_daily_limit_or_for_staff_and_Pro_only_near_its_safety_cap()
    {
        // Staff: no limit applies.
        await SeedUserAsync(Staff + "2");
        var staffFactory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Entitlements:StaffUserIds:0", Staff + "2");
            b.UseSetting("Mcp:CallsPerMinute", "1000");
        });
        _factories.Add(staffFactory);
        var staff = staffFactory.CreateClient();
        staff.DefaultRequestHeaders.Add("X-Test-UserId", Staff + "2");
        staff.DefaultRequestHeaders.Add("X-Test-Email", "staff2@lilia.test");
        staff.DefaultRequestHeaders.Add("X-Test-Name", "Staff");
        for (var i = 0; i < 30; i++)
            (await CallAsync(staff, "list_documents")).Text.Should().NotContain("\"usage\"");

        // A plan whose cap is -1 (every plan but Free and Pro): no daily limit, so never a line.
        string unlimitedSlug;
        await using (var db = CreateDbContext())
            unlimitedSlug = (await db.Plans.AsNoTracking().ToListAsync())
                .First(p => p.Caps.RootElement.GetProperty("mcpActionsPerDay").GetInt32() < 0).Slug;
        var team = NewId("nolimit");
        await SeedUserAsync(team);
        await GivePlanAsync(team, unlimitedSlug);
        var unlimited = Caller(team);
        for (var i = 0; i < 30; i++)
            (await CallAsync(unlimited, "list_documents")).Text.Should().NotContain("\"usage\"");

        // Pro: a safety cap of 500. Nothing in ordinary use; the same line on its last five.
        var pro = NewId("prousage");
        await SeedUserAsync(pro);
        await GivePlanAsync(pro, "pro");
        var proClient = Caller(pro);
        for (var i = 0; i < 30; i++)
            (await CallAsync(proClient, "list_documents")).Text.Should().NotContain("\"usage\"");
        await _factories[^1].Services.GetRequiredService<IDistributedCache>().SetStringAsync(DayKey(pro), "496");
        JsonDocument.Parse((await CallAsync(proClient, "list_documents")).Text).RootElement
            .GetProperty("usage").GetString().Should().Be("3 of 500 actions left today");
    }

    // 30 Nov 2026 (launch-bot #302): a mistyped document id cost one of Free's 25.
    [Fact]
    public async Task A_call_that_fails_does_not_use_an_action()
    {
        var id = NewId("fail");
        await SeedUserAsync(id);
        var doc = await SeedDocumentAsync(id, "Mine");
        var client = Caller(id);

        (await CallAsync(client, "list_documents")).IsError.Should().BeFalse();
        (await UsedAsync(id)).Should().Be(1);

        // A document that isn't there, a block that isn't there, a tool that refuses its input.
        (await CallAsync(client, "get_outline", new { documentId = Guid.NewGuid().ToString() })).IsError.Should().BeTrue();
        (await CallAsync(client, "get_block", new { documentId = doc.Id.ToString(), blockId = "not-a-block" })).IsError.Should().BeTrue();
        (await CallAsync(client, "edit_block", new { documentId = doc.Id.ToString(), blockId = Guid.NewGuid().ToString(), content = "{\"text\":\"x\"}" })).IsError.Should().BeTrue();
        (await CallAsync(client, "list_documents", new { sort = "sideways" })).IsError.Should().BeTrue();
        (await UsedAsync(id)).Should().Be(1, "failed calls are given back");

        // At 24 of 25, a bad id leaves the last action for a real call; the refusal past the limit is as before.
        await _factories[^1].Services.GetRequiredService<IDistributedCache>().SetStringAsync(DayKey(id), "24");
        var bad = await CallAsync(client, "get_outline", new { documentId = Guid.NewGuid().ToString() });
        bad.IsError.Should().BeTrue();
        bad.Text.Should().NotContain("usage", "an error says only what went wrong");
        (await UsedAsync(id)).Should().Be(24);
        (await CallAsync(client, "list_documents")).IsError.Should().BeFalse("the 25th action is still there");
        var refused = await CallAsync(client, "get_outline", new { documentId = Guid.NewGuid().ToString() });
        refused.Text.Should().Contain("25 connector actions a day");
        (await UsedAsync(id)).Should().Be(25, "a refusal neither counts nor gives back");
    }

    [Fact]
    public void The_usage_line_is_added_last_and_the_reply_is_otherwise_as_the_tool_wrote_it()
    {
        static ModelContextProtocol.Protocol.CallToolResult Reply(string text) =>
            new() { Content = [new ModelContextProtocol.Protocol.TextContentBlock { Text = text }] };
        static string Text(ModelContextProtocol.Protocol.CallToolResult r) =>
            string.Join("|", r.Content.OfType<ModelContextProtocol.Protocol.TextContentBlock>().Select(c => c.Text));

        var json = Reply("{\"total\":2,\"documents\":[{\"title\":\"A } tricky {title}\"}]}");
        Lilia.Api.Mcp.ConnectorAllowance.AddUsage(json, "3 of 25 actions left today");
        Text(json).Should().Be("{\"total\":2,\"documents\":[{\"title\":\"A } tricky {title}\"}],\"usage\":\"3 of 25 actions left today\"}");
        JsonDocument.Parse(Text(json)).RootElement.GetProperty("usage").GetString().Should().Be("3 of 25 actions left today");

        var empty = Reply("{}");
        Lilia.Api.Mcp.ConnectorAllowance.AddUsage(empty, "1 of 25 actions left today");
        Text(empty).Should().Be("{\"usage\":\"1 of 25 actions left today\"}");

        var plain = Reply("Done.");
        Lilia.Api.Mcp.ConnectorAllowance.AddUsage(plain, "1 of 25 actions left today");
        Text(plain).Should().Be("Done.|Usage: 1 of 25 actions left today");

        new Lilia.Api.Mcp.ConnectorAllowance.Decision(null, null, "k", 6, 25).UsageNote.Should().BeNull();
        new Lilia.Api.Mcp.ConnectorAllowance.Decision(null, null, "k", 5, 25).UsageNote.Should().Be("5 of 25 actions left today");
        Lilia.Api.Mcp.ConnectorAllowance.Decision.Run.UsageNote.Should().BeNull();
    }

    // Pro's safety cap (the owner, 10 Nov 2026: 500 a day): reached, it says so plainly, with no upsell.
    [Fact]
    public async Task Pro_stops_at_its_safety_cap_with_its_own_words()
    {
        var pro = NewId("procap");
        await SeedUserAsync(pro);
        await GivePlanAsync(pro, "pro");
        var client = Caller(pro);
        var cache = _factories[^1].Services.GetRequiredService<IDistributedCache>();
        await cache.SetStringAsync($"mcp-actions:{pro}:{DateTime.UtcNow:yyyy-MM-dd}", "500");

        var refused = await CallAsync(client, "list_documents");
        refused.IsError.Should().BeTrue();
        // Not an upsell (a safety limit): no plans link either (launch-bot #269, 22 Nov 2026), only the renewal day.
        refused.Text.Should().Contain("500 connector actions a day on this plan, a safety limit").And.NotContain("Pro allows far more")
            .And.Contain("(midnight UTC, ").And.NotContain("#pricing");
    }

    [Fact]
    public async Task Pro_goes_well_past_Free_s_allowance_and_staff_are_not_counted()
    {
        var pro = NewId("pro");
        await SeedUserAsync(pro);
        await GivePlanAsync(pro, "pro");
        await SeedUserAsync(Staff);
        foreach (var client in new[] { Caller(pro), Caller(Staff) })
            for (var i = 0; i < 55; i++)
                (await CallAsync(client, "list_documents")).IsError.Should().BeFalse();
    }
}
