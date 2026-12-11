using System.Text.Json;
using System.Text.RegularExpressions;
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
/// The Usage page (11 Dec 2026, the owner: "a usage like claude's by percentage… i still don't know how many actually use the
/// software, and if allowance is too loose"): accounts with real use against those that only signed up or whose app only
/// loaded the connector; each meter's used / allowance and % as the API counts it; the bands, median and 90th percentile
/// per plan; refusals recorded; staff with no limit.
/// </summary>
[Collection("Admin")]
public class AdminUsageTests(AdminFixture fx)
{
    private static string Tag() => Guid.NewGuid().ToString("N")[..10];

    private AdminUsage Usage(params string[] staff)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(staff.Select((id, i) => new KeyValuePair<string, string?>($"Entitlements:StaffUserIds:{i}", id))
                .Append(new("Connector:MonthlyCredits", "true")))
            .Build();
        var scope = fx.Factory.Services.CreateScope();
        return new AdminUsage(scope.ServiceProvider.GetRequiredService<IDbContextFactory<LiliaDbContext>>(), TimeProvider.System, config);
    }

    [Fact]
    public async Task Counts_real_use_meters_bands_and_refusals_as_the_api_would()
    {
        var tag = Tag();
        // Plans' slugs are a fixed list: the enterprise plan, which no other test uses, gets known caps for this test.
        const string slug = "enterprise";
        var caps = JsonDocument.Parse("""
            {"aiCreditsPerMonth": 100, "mcpCreditsPerMonth": 100, "mcpActionsPerDay": 10, "maxImportsPerMonth": 4,
             "maxDocs": 4, "wordExportsPerMonth": 2, "pdfPagesPerMonth": 10, "creditPoints": {"check": 10, "export.pdf": 10}}
            """);
        Guid planId;
        JsonDocument? oldCaps = null;
        await using (var db = fx.CreateDbContext())
        {
            var plan = await db.Plans.AsTracking().FirstOrDefaultAsync(p => p.Slug == slug);
            if (plan is null)
                db.Plans.Add(plan = new Plan { Id = Guid.NewGuid(), Slug = slug, DisplayName = "Enterprise", IsActive = true, Caps = caps });
            else
            {
                oldCaps = plan.Caps;
                plan.Caps = caps;
            }
            planId = plan.Id;
            await db.SaveChangesAsync();
        }
        try
        {
            await CountsAsync(tag, slug, planId);
        }
        finally
        {
            if (oldCaps is not null)
            {
                await using var db = fx.CreateDbContext();
                var plan = await db.Plans.AsTracking().FirstAsync(p => p.Slug == slug);
                plan.Caps = oldCaps;
                await db.SaveChangesAsync();
            }
        }
    }

    private async Task CountsAsync(string tag, string slug, Guid planId)
    {
        var now = DateTime.UtcNow;
        var month = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        // A minute ago, but never before this month began.
        var at = now.AddMinutes(-1) < month ? month : now.AddMinutes(-1);
        string heavy = $"user-live-{tag}-a", light = $"user-live-{tag}-b", loader = $"user-live-{tag}-c", newcomer = $"user-live-{tag}-d";

        var usage = Usage();
        var before = await usage.LoadAsync();

        await using (var db = fx.CreateDbContext())
        {
            foreach (var (id, created) in new[] { (heavy, now), (light, now), (loader, month.AddDays(-40)), (newcomer, now) })
            {
                db.Users.Add(new User { Id = id, Email = $"{id[^1]}{tag}@example.org", CreatedAt = created, UpdatedAt = created });
                if (id != newcomer)
                    db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = id, PlanId = planId, Status = "active", StartedAt = now.AddHours(-1) });
            }

            // Heavy: half the Ask Lilia credits, every import (and one that failed, which doesn't count), one document of four,
            // one Word export of two, two connector checks (2 × 10 credits of 100) and three counted connector calls today.
            db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = heavy, Delta = -30, Reason = "spend", CreatedAt = at });
            db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = heavy, Delta = -20, Reason = "spend", CreatedAt = at });
            db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = heavy, Delta = -40, Reason = "pack", CreatedAt = at });
            for (var i = 0; i < 4; i++)
                db.Jobs.Add(new Job { Id = Guid.NewGuid(), TenantId = heavy, UserId = heavy, JobType = "IMPORT", Status = JobStatus.Completed, CreatedAt = at, UpdatedAt = at });
            db.Jobs.Add(new Job { Id = Guid.NewGuid(), TenantId = heavy, UserId = heavy, JobType = "IMPORT", Status = JobStatus.Failed, CreatedAt = at, UpdatedAt = at });
            db.Documents.Add(new Document { Id = Guid.NewGuid(), OwnerId = heavy, Title = "Private title", CreatedAt = at, UpdatedAt = at });
            db.Operations.Add(new Operation { Id = Guid.NewGuid(), UserId = heavy, Kind = "export.file", Format = "docx", Source = "screens", CreatedAt = at });
            db.Operations.Add(new Operation { Id = Guid.NewGuid(), UserId = heavy, Kind = "check", Source = "connector", CreatedAt = at });
            db.Operations.Add(new Operation { Id = Guid.NewGuid(), UserId = heavy, Kind = "check", Source = "connector", CreatedAt = at });
            foreach (var detail in new[] { "check_document: ok", "check_document: ok", "get_outline: ok", "whoami: ok", "get_block: error" })
                db.UserSteps.Add(new UserStep { UserId = heavy, At = now, Kind = "connector.call", Source = "connector", Detail = detail });
            // A refused import, as the step capture records it.
            db.UserSteps.Add(new UserStep { UserId = heavy, At = at, Kind = "error", Source = "web", Status = 402, Route = "/api/lilia/jobs/import", Detail = "import" });

            // Light: one compile, nothing metered.
            db.LaTeXCompilationEvents.Add(new LaTeXCompilationEvent { Id = Guid.NewGuid(), UserId = light, EventType = "compile", Success = true, OccurredAt = at });

            // Loader: only their app loading the connector. Newcomer: only signed up.
            db.UserSteps.Add(new UserStep { UserId = loader, At = at, Kind = "session.start", Source = "connector" });
            db.UserSteps.Add(new UserStep { UserId = loader, At = at, Kind = "connector.tools_listed", Source = "connector", Detail = "client=claude-ai; tools=40" });
            db.UserSteps.Add(new UserStep { UserId = loader, At = at, Kind = "connector.prompts_listed", Source = "connector" });
            await db.SaveChangesAsync();
        }

        var view = await usage.LoadAsync();

        // How many really use Lilia: heavy and light. Loads alone don't count, nor signing up.
        (view.Month.Active - before.Month.Active).Should().Be(2);
        (view.Month.SignedUpOnly - before.Month.SignedUpOnly).Should().Be(1, "the newcomer only signed up");
        (view.Month.LoadedOnly - before.Month.LoadedOnly).Should().Be(1, "the loader's app only loaded the connector");
        (view.Week.Active - before.Week.Active).Should().Be(2);
        (view.Week.LoadedOnly - before.Week.LoadedOnly).Should().Be(1);
        view.Accounts.Single(a => a.UserId == loader).ActiveMonth.Should().BeFalse("connector loads are not activity");
        view.Accounts.Single(a => a.UserId == newcomer).ActiveMonth.Should().BeFalse();

        var a = view.Accounts.Single(x => x.UserId == heavy);
        a.Plan.Should().Be(slug);
        a.Who.Should().NotContain($"a{tag}@", "addresses are masked");
        a.Meter(AdminUsage.Ask).Should().Match<UsageMeterUse>(m => m.Used == 50 && m.Allowance == 100 && m.Percent == 50, "spend rows only; the pack row is apart");
        a.Meter(AdminUsage.ConnectorMonth).Percent.Should().Be(20, "two checks at 10 credits of 100");
        a.Meter(AdminUsage.ConnectorDay).Should().Match<UsageMeterUse>(m => m.Used == 3 && m.Percent == 30,
            "three calls that ran today; whoami and the failed call aren't counted");
        a.Meter(AdminUsage.Imports).Percent.Should().Be(100, "four imports of four; the failed one doesn't count");
        a.Meter(AdminUsage.Documents).Percent.Should().Be(25);
        a.Meter(AdminUsage.WordExports).Percent.Should().Be(50);
        a.Meter(AdminUsage.PdfPages).Percent.Should().Be(0);
        a.TopPercent.Should().Be(100);
        a.Exports.Should().Be(1);
        a.LastReal.Should().NotBeNull();
        view.Accounts.Single(x => x.UserId == light).Should().Match<UsageAccount>(x => x.Compiles == 1 && x.LastWhat == "Compiled");
        var order = view.Accounts.Select(x => x.UserId).ToList();
        order.IndexOf(heavy).Should().BeLessThan(order.IndexOf(light), "highest % used first");

        // The plan's bands: heavy and light are its active accounts.
        var ask = view.Bands.Single(b => b.Meter == AdminUsage.Ask && b.Plan == slug);
        ask.Accounts.Should().Be(2);
        ask.Bands.Should().Equal(1, 0, 0, 1, 0, 0);
        ask.Median.Should().Be(0);
        ask.P90.Should().Be(50);
        ask.RefusedAccounts.Should().Be(0);
        var imports = view.Bands.Single(b => b.Meter == AdminUsage.Imports && b.Plan == slug);
        imports.Bands.Should().Equal(1, 0, 0, 0, 0, 1);
        imports.Allowance.Should().Be(4);
        imports.RefusedAccounts.Should().Be(1);
        imports.Refusals.Should().Be(1);
        view.Bands.Single(b => b.Meter == AdminUsage.ConnectorDay && b.Plan == slug).RefusedAccounts.Should().BeNull("connector refusals aren't recorded apart");
        view.MonthlyCredits.Should().BeTrue();
    }

    [Fact]
    public async Task Staff_have_no_limit_on_any_meter()
    {
        var tag = Tag();
        var id = $"user-live-{tag}-staff";
        var now = DateTime.UtcNow;
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = id, Email = $"staff{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = id, Delta = -5000, Reason = "spend", CreatedAt = now });
            await db.SaveChangesAsync();
        }

        var view = await Usage(id).LoadAsync(includeTest: true);

        var staff = view.Accounts.Single(a => a.UserId == id);
        staff.Staff.Should().BeTrue();
        staff.Plan.Should().Be("staff");
        staff.Meters.Should().OnlyContain(m => m.NoLimit && m.Percent == null);
        staff.Meter(AdminUsage.Ask).Used.Should().Be(5000);
        (await Usage(id).LoadAsync()).Accounts.Should().NotContain(a => a.UserId == id, "staff are test accounts, behind the toggle");
    }

    [Fact]
    public void Ask_carry_over_follows_the_api_rule()
    {
        var month = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);
        var longAgo = month.AddMonths(-6);
        (string, DateTime, DateTime?, DateTime)[] pro = [("active", longAgo, null, longAgo)];

        // September and October used everything, November 30 of 100: 70 carried.
        AdminUsage.AskCarry(100, month, longAgo, pro,
            [(month.AddMonths(-3).AddDays(5), -100), (month.AddMonths(-2).AddDays(5), -100), (month.AddDays(-10), -30)]).Should().Be(70);
        AdminUsage.AskCarry(100, month, longAgo, pro, [(month.AddDays(-10), -30)]).Should().Be(100, "what earlier months left tops it up, to one allowance");
        AdminUsage.AskCarry(100, month, longAgo, pro, []).Should().Be(100, "never more than one month's allowance");
        AdminUsage.AskCarry(100, month, month.AddDays(2), pro, []).Should().Be(0, "nothing before the account was made");
        AdminUsage.AskCarry(100, month, longAgo, [("active", month.AddDays(1), null, month)], []).Should().Be(0, "a plan started this month carries nothing");
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0.5, 1)]
    [InlineData(24.9, 1)]
    [InlineData(25, 2)]
    [InlineData(74.99, 3)]
    [InlineData(75, 4)]
    [InlineData(99.9, 4)]
    [InlineData(100, 5)]
    [InlineData(140, 5)]
    public void Bands_split_at_25_50_75_and_the_limit(double percent, int band) => AdminUsage.BandOf(percent).Should().Be(band);

    [Fact]
    public async Task The_page_shows_every_part_with_labelled_cells()
    {
        var tag = Tag();
        var id = $"user-live-{tag}";
        var now = DateTime.UtcNow;
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = id, Email = $"page{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            db.Operations.Add(new Operation { Id = Guid.NewGuid(), UserId = id, Kind = "export.pdf", Format = "pdf", Source = "screens", CreatedAt = now });
            await db.SaveChangesAsync();
        }

        var html = await fx.Client(AdminFixture.Token(AdminFixture.AdminEmail)).GetStringAsync("/usage");

        html.Should().Contain("data-testid=\"admin-nav-usage\"");
        html.Should().MatchRegex("data-testid=\"admin-nav-current\"[^>]*>Usage<");
        html.Should().Contain("data-testid=\"admin-usage-window\" data-window=\"month\"").And.Contain("data-window=\"week\"");
        var row = Regex.Match(html, $"<tr[^>]*data-testid=\"admin-usage-account\"[^>]*data-user-id=\"{id}\".*?</tr>", RegexOptions.Singleline).Value;
        row.Should().NotBeEmpty("an account with real use this month is listed");
        row.Should().Contain($"href=\"users/{id}\"").And.Contain($"href=\"users/{id}/story\"");
        row.Should().NotContain($"page{tag}@", "addresses are masked");
        foreach (var table in new[] { "admin-usage-bands", "admin-usage-accounts", "admin-usage-sources" })
            html.Should().MatchRegex($"<table class=\"cards[^\"]*\"[^>]*data-testid=\"{table}\"");
        foreach (Match table in Regex.Matches(html, "<table class=\"cards.*?</table>", RegexOptions.Singleline))
        {
            var body = table.Value[table.Value.IndexOf("<tbody", StringComparison.Ordinal)..];
            Regex.Matches(body, "<td(?![^>]*data-label\\b)[^>]*>").Should().BeEmpty("every cell of a card table has a data-label");
        }
    }
}
