using System.Text.Json;
using FluentAssertions;
using Lilia.Admin.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The console's Credits page (the owner, 7 Dec 2026, launch-bot #312): the connector's credit rules in each plan's caps,
/// read from the database, saved one plan at a time without touching the other cap keys, checked, and logged.
/// </summary>
[Collection("Admin")]
public class AdminCreditsTests(AdminFixture fx)
{
    private static AdminCredits Credits(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AdminCredits>();

    private async Task<string> CapsOf(string slug)
    {
        await using var db = fx.CreateDbContext();
        return (await db.Plans.AsNoTracking().SingleAsync(p => p.Slug == slug)).Caps.RootElement.GetRawText();
    }

    private async Task SetCaps(string slug, string json)
    {
        await using var db = fx.CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE plans SET caps = {0}::jsonb WHERE slug = {1}", json, slug);
    }

    [Fact]
    public async Task It_reads_each_active_plan_s_values_and_leaves_missing_keys_empty()
    {
        var original = await CapsOf("pro");
        try
        {
            await SetCaps("pro", """{"maxDocs": -1, "mcpCreditsPerMonth": 75, "creditPoints": {"equation": 0.75, "figure": 0.25, "export.pdf": -1}}""");
            using var scope = fx.Factory.Services.CreateScope();
            var plans = await Credits(scope).LoadAsync();

            plans.Select(p => p.Slug).Should().Contain(["free", "pro"]);
            var pro = plans.Single(p => p.Slug == "pro");
            pro.Values["maxDocs"].Should().Be(-1);
            pro.Values["mcpCreditsPerMonth"].Should().Be(75);
            pro.Values["equation"].Should().Be(0.75m, "prices are credits in quarters since 8 Dec 2026");
            pro.Values["figure"].Should().Be(0.25m);
            AdminCredits.Show(pro.Values["equation"]).Should().Be("0.75");
            AdminCredits.Fields.Select(f => f.Key).Should().Contain(["figure", "table"]).And.NotContain("figureOrTable");
            pro.Values["export.pdf"].Should().Be(-1);
            pro.Values["paragraph"].Should().BeNull("a missing key is the API's default");
            pro.Values.Keys.Should().BeEquivalentTo(AdminCredits.Fields.Select(f => f.Key));
        }
        finally { await SetCaps("pro", original); }
    }

    // The connector's accessible PDF (11 Dec 2026): a key of its own on the page; empty, it costs the plan's PDF export.
    [Fact]
    public void The_accessible_PDF_is_listed_and_unset_costs_the_plans_PDF_export()
    {
        AdminCredits.Fields.Should().Contain(f => f.Key == "export.pdf.accessible" && f.Nested && f.Quarters);
        AdminUsage.Price("pro", JsonDocument.Parse("""{"creditPoints":{"export.pdf":5}}""").RootElement, "export.pdf.accessible")
            .Should().Be(20, "5 credits in quarter units");
        AdminUsage.Price("free", JsonDocument.Parse("{}").RootElement, "export.pdf.accessible").Should().Be(40, "the built-in PDF price");
        AdminUsage.Price("pro", JsonDocument.Parse("""{"creditPoints":{"export.pdf":5,"export.pdf.accessible":2}}""").RootElement,
            "export.pdf.accessible").Should().Be(8);
        AdminUsage.PricedAction("export.accessible_pdf", "pdf").Should().Be("export.pdf.accessible");
        AdminUsage.PricedAction("export.pdf", "pdf").Should().Be("export.pdf");
    }

    [Fact]
    public async Task A_save_changes_only_its_keys_and_is_logged()
    {
        var original = await CapsOf("free");
        try
        {
            await SetCaps("free", """{"maxDocs": 3, "aiCreditsPerMonth": 75, "exportPageLimit": 7, "mcpCreditsPerMonth": 10, "creditPoints": {"heading": 1}}""");
            using var scope = fx.Factory.Services.CreateScope();
            var error = await Credits(scope).SaveAsync("free",
                new Dictionary<string, decimal?> { ["mcpCreditsPerMonth"] = 12, ["export.docx"] = 3, ["heading"] = null, ["table"] = 0.50m, ["equation"] = 0.75m },
                "credits-admin@lilia.test");
            error.Should().BeNull();

            var caps = JsonDocument.Parse(await CapsOf("free")).RootElement;
            caps.GetProperty("mcpCreditsPerMonth").GetRawText().Should().Be("12", "monthly credits stay whole numbers");
            caps.GetProperty("maxDocs").GetInt32().Should().Be(3, "other plan keys stay");
            caps.GetProperty("aiCreditsPerMonth").GetInt32().Should().Be(75, "keys the save didn't name stay");
            caps.GetProperty("exportPageLimit").GetInt32().Should().Be(7, "keys the page doesn't show stay");
            var points = caps.GetProperty("creditPoints");
            points.GetProperty("export.docx").GetRawText().Should().Be("3");
            points.GetProperty("table").GetRawText().Should().Be("0.5", "a price keeps only the decimals it needs");
            points.GetProperty("equation").GetRawText().Should().Be("0.75");
            points.TryGetProperty("heading", out _).Should().BeFalse("an emptied field goes back to the default");

            await using var db = fx.CreateDbContext();
            var logged = await db.AdminActions.AsNoTracking().Where(a => a.Action == "plan_credits" && a.AdminEmail == "credits-admin@lilia.test").ToListAsync();
            logged.Should().ContainSingle();
            var details = logged[0].Details!.RootElement;
            details.GetProperty("plan").GetString().Should().Be("free");
            details.GetProperty("changes").EnumerateArray().Select(c => c.GetProperty("key").GetString())
                .Should().BeEquivalentTo(["mcpCreditsPerMonth", "export.docx", "heading", "table", "equation"], "only the changed keys are recorded");
        }
        finally { await SetCaps("free", original); }
    }

    [Fact]
    public async Task Invalid_values_are_refused_and_nothing_is_written()
    {
        var before = await CapsOf("free");
        using var scope = fx.Factory.Services.CreateScope();
        var credits = Credits(scope);

        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["equation"] = -2 }, "x@lilia.test")).Should().NotBeNull();
        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["equation"] = 0.3m }, "x@lilia.test"))
            .Should().Contain("steps of 0.25", "a price is a multiple of 0.25");
        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["figure"] = -0.5m }, "x@lilia.test")).Should().NotBeNull("only -1 is below 0");
        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["table"] = -0.25m }, "x@lilia.test")).Should().NotBeNull();
        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["mcpCreditsPerMonth"] = 10.5m }, "x@lilia.test"))
            .Should().Contain("whole number", "monthly credits stay whole");
        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["import.unitBlocks"] = 2.5m }, "x@lilia.test")).Should().NotBeNull();
        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["figureOrTable"] = 1 }, "x@lilia.test")).Should().NotBeNull("replaced by figure and table");
        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["mcpCreditsPerMonth"] = 5, ["import.unitBlocks"] = 0 }, "x@lilia.test"))
            .Should().NotBeNull("blocks per unit is a size, 1 or more");
        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["import.unitBlocks"] = -1 }, "x@lilia.test")).Should().NotBeNull();
        (await credits.SaveAsync("free", new Dictionary<string, decimal?> { ["maxDocsPerFolder"] = 5 }, "x@lilia.test")).Should().NotBeNull("not a key of this page");
        (await credits.SaveAsync("no-such-plan", new Dictionary<string, decimal?> { ["equation"] = 1 }, "x@lilia.test")).Should().NotBeNull();

        (await CapsOf("free")).Should().Be(before);
        await using var db = fx.CreateDbContext();
        (await db.AdminActions.AsNoTracking().AnyAsync(a => a.AdminEmail == "x@lilia.test")).Should().BeFalse();
    }

    [Fact]
    public async Task The_page_shows_a_column_per_plan_with_its_inputs_and_save_buttons()
    {
        var html = await fx.Client(AdminFixture.Token(AdminFixture.AdminEmail)).GetStringAsync("/credits");

        html.Should().Contain("data-testid=\"admin-credits-note\"").And.Contain("Connector:MonthlyCredits");
        html.Should().MatchRegex("data-testid=\"admin-credits-input\"[^>]*data-plan=\"free\"[^>]*data-key=\"mcpCreditsPerMonth\"");
        html.Should().MatchRegex("data-testid=\"admin-credits-input\"[^>]*data-plan=\"pro\"[^>]*data-key=\"export.pdf\"");
        html.Should().MatchRegex("step=\"0.25\"[^>]*data-testid=\"admin-credits-input\"[^>]*data-plan=\"free\"[^>]*data-key=\"figure\"");
        html.Should().MatchRegex("step=\"1\"[^>]*data-testid=\"admin-credits-input\"[^>]*data-plan=\"free\"[^>]*data-key=\"mcpCreditsPerMonth\"");
        html.Should().MatchRegex("data-testid=\"admin-credits-save\"[^>]*data-plan=\"pro\"");
        html.Should().Contain("data-testid=\"admin-nav-credits\"");
    }
}
