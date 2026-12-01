using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>What the console reads, on a real database: counts, search, an account's page, triage.</summary>
[Collection("Admin")]
public class AdminQueriesTests(AdminFixture fx)
{
    private AdminQueries Queries(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AdminQueries>();

    private async Task<(string Id, Guid Doc)> SeedAuthorAsync(string tag, int failedCompiles = 0)
    {
        await using var db = fx.CreateDbContext();
        var id = $"adm-{tag}-{Guid.NewGuid():N}"[..28];
        var now = DateTime.UtcNow;
        // A real person's address: @lilia.test is a test account since 29 Nov 2026 and isn't in the account counts.
        db.Users.Add(new User { Id = id, Email = $"{id}@example.org", Name = $"Author {tag}", CreatedAt = now, UpdatedAt = now });
        var doc = new Document { Id = Guid.NewGuid(), OwnerId = id, Title = $"Paper by {tag}", CreatedAt = now, UpdatedAt = now };
        db.Documents.Add(doc);
        for (var i = 0; i < failedCompiles; i++)
            db.LaTeXCompilationEvents.Add(new LaTeXCompilationEvent
            {
                Id = Guid.NewGuid(), DocumentId = doc.Id, UserId = id, EventType = "compile", Success = false,
                ErrorCategory = "undefined_control_sequence", ErrorToken = $"\\macro{tag}", OccurredAt = now,
            });
        await db.SaveChangesAsync();
        return (id, doc.Id);
    }

    [Fact]
    public async Task An_account_page_lists_its_credit_packs_gifts_included()
    {
        // 30 Nov 2026: the win-back gifts showed as "No credit movements".
        using var scope = fx.Factory.Services.CreateScope();
        var (id, _) = await SeedAuthorAsync("packs");
        await using (var db = fx.CreateDbContext())
        {
            db.AskCreditPacks.Add(new AskCreditPack { Id = Guid.NewGuid(), UserId = id, Pack = AskCreditPack.Small, Credits = 100, Used = 0,
                StripeSessionId = $"gift:winback-test:{id}", AmountPaid = 0, Currency = "eur", ExpiresAt = DateTime.UtcNow.AddMonths(12) });
            db.AskCreditPacks.Add(new AskCreditPack { Id = Guid.NewGuid(), UserId = id, Pack = AskCreditPack.Small, Credits = 250, Used = 10,
                StripeSessionId = $"cs_test_{Guid.NewGuid():N}", AmountPaid = 399, Currency = "eur", ExpiresAt = DateTime.UtcNow.AddMonths(12) });
            await db.SaveChangesAsync();
        }
        var page = await Queries(scope).UserAsync(id);
        page!.Packs.Should().HaveCount(2);
        page.Packs!.Should().ContainSingle(p => p.Gift && p.Credits == 100);
        page.Packs!.Should().ContainSingle(p => !p.Gift && p.Credits - p.Used == 240 && p.AmountPaid == 399);
    }

    [Fact]
    public async Task Last_active_counts_steps_and_app_actions_not_only_documents()
    {
        // 30 Nov 2026: someone who only signed in and called an app showed "–".
        using var scope = fx.Factory.Services.CreateScope();
        var (id, _) = await SeedAuthorAsync("last");
        var docTime = DateTime.UtcNow.AddDays(-3);
        var stepTime = DateTime.UtcNow.AddHours(-2);
        var opTime = DateTime.UtcNow.AddMinutes(-5);
        await using (var db = fx.CreateDbContext())
        {
            await db.Documents.Where(d => d.OwnerId == id).ExecuteUpdateAsync(x => x.SetProperty(d => d.UpdatedAt, docTime));
            db.UserSteps.Add(new UserStep { UserId = id, At = stepTime, Kind = "session.start", Source = "web" });
            db.Operations.Add(new Operation { Id = Guid.NewGuid(), UserId = id, Kind = "read", Source = "connector", CreatedAt = opTime });
            await db.SaveChangesAsync();
        }
        var row = (await Queries(scope).UsersAsync(id[4..16])).Single(r => r.Id == id);
        row.LastActive.Should().BeCloseTo(opTime, TimeSpan.FromSeconds(1));

        AdminQueries.Latest(null, null, null).Should().BeNull();
        AdminQueries.Latest(docTime, null, stepTime).Should().Be(stepTime);
    }

    [Fact]
    public async Task The_overview_counts_new_accounts_documents_and_failed_compiles()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var before = await Queries(scope).OverviewAsync();
        await SeedAuthorAsync("ov", failedCompiles: 2);
        var after = await Queries(scope).OverviewAsync();

        (after.Users - before.Users).Should().Be(1);
        (after.NewUsers24h - before.NewUsers24h).Should().Be(1);
        (after.NewUsersToday - before.NewUsersToday).Should().Be(1, "created now, so since midnight UTC too");
        (after.LiveDocuments - before.LiveDocuments).Should().Be(1);
        (after.DocumentsCreated7d - before.DocumentsCreated7d).Should().Be(1);
        (after.CompilesFailed7d - before.CompilesFailed7d).Should().Be(2);
        (after.CompilesFailedReal7d - before.CompilesFailedReal7d).Should().Be(2, "a real address's failures count apart (1 Dec 2026)");
        after.SignupsByDay.Should().HaveCount(14);
        after.SignupsByDay[^1].Count.Should().BeGreaterThanOrEqualTo(1, "today's sign-up is in the last bar");
    }

    [Fact]
    public async Task The_overview_shows_this_month_s_AI_spend_and_the_free_accounts_share()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var before = (await Queries(scope).OverviewAsync()).AiSpend!;
        var (free, _) = await SeedAuthorAsync("aifree");
        var (pro, _) = await SeedAuthorAsync("aipro");
        await using (var db = fx.CreateDbContext())
        {
            var plan = await db.Plans.SingleAsync(p => p.Slug == "pro");
            db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = pro, PlanId = plan.Id, Status = "active", StartedAt = DateTime.UtcNow });
            foreach (var (user, credits) in new[] { (free, 100), (pro, 250) })
                db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = user, Delta = -credits, Reason = "spend", CreatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }

        var after = (await Queries(scope).OverviewAsync()).AiSpend!;

        (after.MonthUsd - before.MonthUsd).Should().Be(2.10m, "350 credits at $0.006");
        (after.FreeUsd - before.FreeUsd).Should().Be(0.60m, "the Pro account's spend isn't the free share");
    }

    [Fact]
    public async Task Search_finds_an_account_by_part_of_its_email_and_its_page_lists_titles_only()
    {
        var (id, _) = await SeedAuthorAsync("search", failedCompiles: 1);
        using var scope = fx.Factory.Services.CreateScope();
        var rows = await Queries(scope).UsersAsync(id[4..16]);
        rows.Should().ContainSingle(r => r.Id == id).Which.Documents.Should().Be(1);

        var page = await Queries(scope).UserAsync(id);
        page.Should().NotBeNull();
        page!.Documents.Should().ContainSingle();
        page.RecentCompileFailures.Should().ContainSingle().Which.Token.Should().Be("\\macrosearch");
        // No title, no content: titles can be sensitive and stay hidden (17 Oct).
        typeof(DocumentRow).GetProperties().Select(p => p.Name)
            .Should().BeEquivalentTo(["Id", "CreatedAt", "UpdatedAt", "Deleted", "Blocks"]);

        (await Queries(scope).UserAsync("no-such-account")).Should().BeNull();
    }

    [Fact]
    public async Task Errors_group_failed_compiles_by_category_and_token()
    {
        await SeedAuthorAsync("grp", failedCompiles: 3);
        using var scope = fx.Factory.Services.CreateScope();
        var errors = await Queries(scope).ErrorsAsync();
        errors.Compiles.Should().Contain(g => g.Detail == "\\macrogrp" && g.Count == 3 && g.Kind == "undefined_control_sequence");
    }

    [Fact]
    public async Task Feedback_is_triaged_to_a_known_status_only()
    {
        var id = Guid.NewGuid();
        await using (var db = fx.CreateDbContext())
        {
            db.Feedback.Add(new Feedback { Id = id, Type = "bug", Message = "The export button does nothing", Status = "new", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        (await Queries(scope).FeedbackAsync("new")).Should().Contain(f => f.Id == id);
        (await Queries(scope).SetFeedbackStatusAsync(id, "resolved")).Should().BeTrue();
        (await Queries(scope).SetFeedbackStatusAsync(id, "deleted")).Should().BeFalse();
        (await Queries(scope).SetFeedbackStatusAsync(Guid.NewGuid(), "resolved")).Should().BeFalse();
        await using var check = fx.CreateDbContext();
        (await check.Feedback.FirstAsync(f => f.Id == id)).Status.Should().Be("resolved");
    }
}
