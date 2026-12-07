using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Mcp;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Lilia.Api.Tests.Features.Connector;

/// <summary>
/// Monthly connector credits (the owner, 7 Dec 2026, launch-bot #312), with <c>Connector:MonthlyCredits</c> on: Free 10
/// credits a month, Pro 75; reads are free; a paragraph costs 1, an equation 3; each counted reply says what it cost and
/// what is left; past the month a call is refused with its cost and the renewal date, and reads still work.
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

    [Fact]
    public async Task The_plans_carry_monthly_credits_free_10_pro_75_and_the_others_no_limit()
    {
        await using var db = CreateDbContext();
        var caps = await db.Plans.AsNoTracking().ToDictionaryAsync(p => p.Slug, p => p.Caps.RootElement.GetProperty(ConnectorCredits.CapKey).GetInt32());
        caps["free"].Should().Be(10);
        caps["pro"].Should().Be(75);
        caps.Where(c => c.Key is not ("free" or "pro")).Should().OnlyContain(c => c.Value == -1);
    }

    [Fact]
    public async Task Free_reads_cost_nothing_a_paragraph_1_an_equation_3_and_each_reply_says_the_cost_and_what_is_left()
    {
        var id = NewId("free");
        await SeedUserAsync(id);
        var client = Caller(id);

        for (var i = 0; i < 15; i++)
            (await CallAsync(client, "list_documents")).IsError.Should().BeFalse("reads are free, past 10 too");

        var created = await CallAsync(client, "create_document", new { title = "Credits" });
        created.IsError.Should().BeFalse(created.Text);
        Usage(created.Text).Should().StartWith("This action cost 1 credit; 9 of 10 connector credits left this month");
        var docId = JsonDocument.Parse(created.Text).RootElement.GetProperty("id").GetString()!;

        var eq = await CallAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"E = mc^2\"}" });
        eq.IsError.Should().BeFalse(eq.Text);
        Usage(eq.Text).Should().StartWith("This action cost 3 credits; 6 of 10");

        var para = await CallAsync(client, "add_block", new { documentId = docId, type = "paragraph", content = "{\"text\":\"Hello.\"}" });
        Usage(para.Text).Should().StartWith("This action cost 1 credit; 5 of 10");

        // Two equations: 6 credits, but only 5 are left: refused with its cost, what is left and the renewal date.
        for (var i = 0; i < 1; i++)
            (await CallAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"a\"}" })).IsError.Should().BeFalse();
        // 2 left now; an equation costs 3.
        var refused = await CallAsync(client, "add_block", new { documentId = docId, type = "equation", content = "{\"latex\":\"b\"}" });
        refused.IsError.Should().BeTrue();
        refused.Text.Should().Contain("This action costs 3 credits").And.Contain("only 2 of this month's 10 connector credits are left")
            .And.Contain("They renew on 1 ").And.Contain("Reads stay free")
            .And.NotContainEquivalentOf("upgrade").And.NotContain("/settings/billing");

        (await CallAsync(client, "get_outline", new { documentId = docId })).IsError.Should().BeFalse("reads stay free at the limit");
        var who = await CallAsync(client, "whoami");
        who.IsError.Should().BeFalse();
        var credits = JsonDocument.Parse(who.Text).RootElement.GetProperty("credits");
        credits.GetProperty("monthlyCredits").GetInt32().Should().Be(10);
        credits.GetProperty("leftThisMonth").GetInt32().Should().Be(2);
        credits.GetProperty("points").GetProperty("equation").GetInt32().Should().Be(3);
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
    public async Task Pro_has_75_credits_a_month()
    {
        var id = NewId("pro");
        await SeedUserAsync(id);
        await GivePlanAsync(id, "pro");
        var client = Caller(id);
        var created = await CallAsync(client, "create_document", new { title = "Pro credits" });
        Usage(created.Text).Should().StartWith("This action cost 1 credit; 74 of 75");
    }

    [Fact]
    public async Task A_draft_of_several_blocks_costs_the_sum_of_its_blocks()
    {
        var id = NewId("draft");
        await SeedUserAsync(id);
        var client = Caller(id);
        var created = await CallAsync(client, "create_document",
            new { title = "Draft", content = "\\section{Intro}\nSome text.\n\n\\begin{equation}a=b\\end{equation}\n\nMore text." });
        created.IsError.Should().BeFalse(created.Text);
        // A heading 1, two paragraphs 1 each, an equation 3, plus any title block the draft gets: at least 6.
        var cost = int.Parse(System.Text.RegularExpressions.Regex.Match(Usage(created.Text), @"cost (\d+) credit").Groups[1].Value);
        cost.Should().BeGreaterThanOrEqualTo(6);
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(50, 2)]
    [InlineData(101, 3)]
    [InlineData(684, 14)]
    public void An_import_costs_1_per_50_blocks_at_least_2(int blocks, int points) =>
        ConnectorCredits.ForImport(blocks).Should().Be(points);

    [Fact]
    public void A_word_export_costs_2_and_a_pdf_1()
    {
        var docx = new Dictionary<string, JsonElement> { ["format"] = JsonDocument.Parse("\"docx\"").RootElement };
        ConnectorCredits.Before("export_document", docx).Should().Be(2);
        ConnectorCredits.Before("export_document", null).Should().Be(1);
        ConnectorCredits.Before("get_document", null).Should().Be(0);
        ConnectorCredits.Before("whoami", null).Should().Be(0);
    }
}
