using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// "Anthropic spend (our key)" and "Connector use" (the owner, 1 Dec 2026): the spend on our key summed by path and by
/// account, real, test and staff apart, with rows that stored no cost priced from their tokens and the quick actions'
/// older debits from their credits; and an account's connector actions against its plan's daily allowance.
/// </summary>
[Collection("Admin")]
public class AdminSpendTests(AdminFixture fx)
{
    private static string Tag() => Guid.NewGuid().ToString("N")[..10];

    private IDbContextFactory<LiliaDbContext> DbFactory(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<IDbContextFactory<LiliaDbContext>>();

    private static IConfiguration Staff(params string[] ids) => new ConfigurationBuilder()
        .AddInMemoryCollection(ids.Select((id, i) => new KeyValuePair<string, string?>($"Entitlements:StaffUserIds:{i}", id)))
        .Build();

    private async Task SeedUserAsync(string id, string email)
    {
        await using var db = fx.CreateDbContext();
        db.Users.Add(new User { Id = id, Email = email, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private static AiRequest Request(string userId, DateTime at, string purpose, string? skill, decimal? cost,
        int prompt = 0, int output = 0, string model = "claude-sonnet-5", int cacheRead = 0) => new()
    {
        Id = Guid.NewGuid(), UserId = userId, Purpose = purpose, Skill = skill, Model = model, PromptHash = "",
        PromptTokens = prompt, CompletionTokens = output, CacheReadTokens = cacheRead, CostUsd = cost, Status = "success", CreatedAt = at,
    };

    [Theory]
    [InlineData("lilia-polish", "rephrase", AdminSpend.AskChat)]
    [InlineData("lilia-document-architect", "expand_outline", AdminSpend.AskChat)]
    [InlineData("lilia-figure", "other", AdminSpend.Figures)]
    [InlineData("lilia-equation", "other", AdminSpend.Maths)]
    [InlineData("editor:document-summary", "summarise", AdminSpend.QuickActions)]
    [InlineData(null, "expand_outline", AdminSpend.Outlines)]
    [InlineData(null, "review_finding", AdminSpend.Hints)]
    [InlineData(null, "other", AdminSpend.Other)]
    public void Each_request_goes_to_its_path(string? skill, string purpose, string path) =>
        AdminSpend.PathOf(skill, purpose).Should().Be(path);

    [Fact]
    public async Task An_accounts_spend_sums_every_path_and_prices_rows_without_a_cost()
    {
        var id = $"adm-spend-{Tag()}";
        await SeedUserAsync(id, $"{id}@example.org");
        var now = DateTime.UtcNow;
        await using (var db = fx.CreateDbContext())
        {
            db.AiRequests.AddRange(
                Request(id, now, "rephrase", "lilia-polish", 0.10m),
                Request(id, now, "other", "lilia-figure", 0.05m),
                Request(id, now, "rephrase", "editor:improve-text", 0.01m),
                Request(id, now, "review_finding", null, 0.02m),
                // The architect before it stored a cost: 1,000 in (600 of them cache reads) and 100 out, at the catalog's rate.
                Request(id, now, "expand_outline", null, null, prompt: 1_000, output: 100, cacheRead: 600),
                Request(id, now.AddDays(-40), "rephrase", "lilia-polish", 9m));
            // A quick action before it wrote a row: a debit without a request id.
            db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = id, Delta = -10, Reason = "spend", Note = "claude-sonnet-5: 900+100 tok", CreatedAt = now });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        await using var read = fx.CreateDbContext();
        var sonnet = await read.AiModels.AsNoTracking().SingleAsync(m => m.Id == "claude-sonnet-5");
        var architect = (400 + 600 * 0.1m) * sonnet.CreditInPerKTok * AdminSpend.UsdPerCredit / 1000m
                        + 100 * sonnet.CreditOutPerKTok * AdminSpend.UsdPerCredit / 1000m;

        var spend = await scope.ServiceProvider.GetRequiredService<AdminSpend>().LastDaysAsync(30, id);

        spend.TotalUsd.Should().BeApproximately(0.18m + architect + 0.06m, 0.000001m, "the row from 40 days ago is outside the period");
        spend.ByPath.Should().Contain(new SpendPath(AdminSpend.AskChat, 0.10m, 1))
            .And.Contain(new SpendPath(AdminSpend.Figures, 0.05m, 1))
            .And.Contain(new SpendPath(AdminSpend.QuickActions, 0.07m, 2))
            .And.Contain(new SpendPath(AdminSpend.Hints, 0.02m, 1));
        spend.ByPath.Single(p => p.Path == AdminSpend.Outlines).Usd.Should().BeApproximately(architect, 0.000001m);
        spend.EstimatedUsd.Should().BeApproximately(architect + 0.06m, 0.000001m);
        spend.RealUsd.Should().Be(spend.TotalUsd);
        var top = spend.Top.Should().ContainSingle().Subject;
        (top.UserId, top.Email, top.Kind, top.Usd, top.Requests).Should().Be((id, $"{id}@example.org", "real", spend.TotalUsd, 6));
    }

    [Fact]
    public async Task Real_test_and_staff_accounts_are_apart_and_the_top_accounts_lead_with_the_most()
    {
        var (real, test, staff) = ($"adm-real-{Tag()}", $"adm-test-{Tag()}", $"adm-staff-{Tag()}");
        await SeedUserAsync(real, $"{real}@example.org");
        await SeedUserAsync(test, $"{test}@lilia.test");
        await SeedUserAsync(staff, $"{staff}@example.org");
        // Dated in the future, so other tests' rows (dated now) stay out of this period.
        var at = DateTime.UtcNow.AddYears(50);
        await using (var db = fx.CreateDbContext())
        {
            db.AiRequests.AddRange(
                Request(real, at, "rephrase", "lilia-polish", 0.30m),
                Request(test, at, "other", "lilia-figure", 0.20m),
                Request(staff, at, "rephrase", "editor:abstract", 0.50m));
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var spends = new AdminSpend(DbFactory(scope), TimeProvider.System, Staff(staff));

        var spend = await spends.SinceAsync(at.AddMinutes(-1));

        (spend.TotalUsd, spend.RealUsd, spend.TestUsd, spend.StaffUsd).Should().Be((1.00m, 0.30m, 0.20m, 0.50m));
        spend.Top.Select(a => (a.UserId, a.Kind)).Should().Equal((staff, "staff"), (real, "real"), (test, "test"));
    }

    [Fact]
    public async Task The_overview_carries_the_30_day_spend()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var o = await scope.ServiceProvider.GetRequiredService<AdminQueries>().OverviewAsync();
        o.KeySpend.Should().NotBeNull();
        o.KeySpend!.TotalUsd.Should().Be(o.KeySpend.RealUsd + o.KeySpend.TestUsd + o.KeySpend.StaffUsd);
    }

    [Fact]
    public async Task Connector_use_counts_today_against_the_plan_and_30_days_by_kind()
    {
        var id = $"adm-conn-{Tag()}";
        await SeedUserAsync(id, $"{id}@example.org");
        var now = DateTime.UtcNow;
        // Not right on midnight UTC: "today" would lose the rows written a moment before.
        var today = now.TimeOfDay < TimeSpan.FromMinutes(1) ? now.AddMinutes(1) : now;
        Operation Op(string kind, DateTime at, int points, string source = "connector") =>
            new() { Id = Guid.NewGuid(), UserId = id, Kind = kind, Source = source, Points = points, Format = "", CreatedAt = at };
        await using (var db = fx.CreateDbContext())
        {
            db.Operations.AddRange(
                Op("read", today, 1), Op("check", today, 3), Op("edit.small", today, 1),
                Op("help", today, 0), Op("export.pdf", today, 5, source: "screens"),
                Op("read", now.AddDays(-10), 1), Op("read", now.AddDays(-40), 1));
            db.OperationCredits.AddRange(
                new OperationCredit { Id = Guid.NewGuid(), UserId = id, Delta = 300, Reason = "purchase", StripeSessionId = $"cs_{id}", CreatedAt = now.AddDays(-5) },
                new OperationCredit { Id = Guid.NewGuid(), UserId = id, Delta = -1, Reason = "spend", Tool = "check_document", CreatedAt = now });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();

        var use = await scope.ServiceProvider.GetRequiredService<AdminConnector>().UseAsync(id);

        (use.Today, use.DailyCap, use.Plan, use.Staff).Should().Be((3, 25, "free", false), "help calls and the editor's own exports don't count");
        (use.Actions30d, use.Points30d).Should().Be((4, 6));
        use.ByKind.Should().Contain(new ConnectorKindUse("read", 2, 2)).And.Contain(new ConnectorKindUse("check", 1, 3))
            .And.Contain(new ConnectorKindUse("import", 0, 0));
        use.ByKind.Select(k => k.Kind).Should().StartWith(AdminConnector.Kinds);
        use.First.Should().BeCloseTo(now.AddDays(-40), TimeSpan.FromSeconds(1));
        use.PackBalance.Should().Be(299);
        use.Packs.Should().ContainSingle().Which.Operations.Should().Be(300);

        var staff = await new AdminConnector(DbFactory(scope), TimeProvider.System, Staff(id)).UseAsync(id);
        (staff.DailyCap, staff.Staff).Should().Be((null, true));

        var row = (await scope.ServiceProvider.GetRequiredService<AdminQueries>().UsersAsync(id, AccountFilter.All)).Single(r => r.Id == id);
        (row.ConnectorToday, row.Connector30d).Should().Be((3, 4));
    }

    [Fact]
    public async Task Pro_shows_its_safety_limit()
    {
        var id = $"adm-pro-{Tag()}";
        await SeedUserAsync(id, $"{id}@example.org");
        await using (var db = fx.CreateDbContext())
        {
            var pro = await db.Plans.SingleAsync(p => p.Slug == "pro");
            db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = id, PlanId = pro.Id, Status = "active", StartedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var use = await scope.ServiceProvider.GetRequiredService<AdminConnector>().UseAsync(id);
        (use.Plan, use.DailyCap).Should().Be(("pro", (int?)500));
    }

    [Theory]
    [InlineData("""{"mcpActionsPerDay":25}""", 25)]
    [InlineData("""{"mcpActionsPerDay":-1}""", null)]
    [InlineData("""{}""", null)]
    public void A_plan_at_minus_one_or_without_the_cap_is_unlimited(string caps, int? cap) =>
        AdminConnector.ReadCap(System.Text.Json.JsonDocument.Parse(caps)).Should().Be(cap);
}
