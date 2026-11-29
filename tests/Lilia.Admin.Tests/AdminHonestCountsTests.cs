using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// Counts that mean what they say (29 Nov 2026, after the launch bot's check of the console): test accounts apart
/// from real ones in the database as on a row, the Users filter, a search by part of an id, exports counted from the
/// operations log, live documents with the Trash apart, import jobs failed and stuck apart, the operator's mark.
/// </summary>
[Collection("Admin")]
public class AdminHonestCountsTests(AdminFixture fx)
{
    private static AdminQueries Queries(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AdminQueries>();
    private static AdminStats Stats(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AdminStats>();

    private async Task<string> SeedUserAsync(string id, string email)
    {
        await using var db = fx.CreateDbContext();
        db.Users.Add(new User { Id = id, Email = email, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return id;
    }

    private static string Tag() => Guid.NewGuid().ToString("N")[..10];

    [Fact]
    public async Task The_users_list_shows_real_accounts_by_default_and_the_filter_tells_them_from_test_ones()
    {
        var tag = Tag();
        var real = await SeedUserAsync($"user-live-{tag}-r", $"hc{tag}.reader@example.org");
        var own = await SeedUserAsync($"user-live-{tag}-o", $"hc{tag}@dev.liliaeditor.com");
        var bot = await SeedUserAsync($"user-live-{tag}-b", $"hc{tag}+launch@mail.grokbot.com");
        var owner = await SeedUserAsync($"user-test-{tag}-w", $"oussama.dinia+hc{tag}@example.org");
        using var scope = fx.Factory.Services.CreateScope();

        (await Queries(scope).UsersAsync($"hc{tag}")).Select(r => r.Id).Should().BeEquivalentTo([real], "Real is the default");
        (await Queries(scope).UsersAsync($"hc{tag}", AccountFilter.Real)).Should().ContainSingle().Which.Test.Should().BeFalse();
        var test = await Queries(scope).UsersAsync($"hc{tag}", AccountFilter.Test);
        test.Select(r => r.Id).Should().BeEquivalentTo([own, bot, owner]);
        test.Should().OnlyContain(r => r.Test);
        var all = await Queries(scope).UsersAsync($"hc{tag}", AccountFilter.All);
        all.Should().HaveCount(4);
        all.Single(r => r.Id == real).Test.Should().BeFalse();
    }

    [Fact]
    public async Task The_overview_and_the_filter_s_counts_leave_test_accounts_out_and_count_them_beside()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var before = await Queries(scope).OverviewAsync();
        var countsBefore = await Queries(scope).AccountCountsAsync();
        var tag = Tag();
        await SeedUserAsync($"user-live-{tag}-r", $"ov{tag}@example.org");
        await SeedUserAsync($"user-live-{tag}-t", $"ov{tag}@lilia.internal");
        var after = await Queries(scope).OverviewAsync();
        var countsAfter = await Queries(scope).AccountCountsAsync();

        (after.Users - before.Users).Should().Be(1, "the real one");
        (after.TestUsers - before.TestUsers).Should().Be(1, "the test one, beside");
        (after.NewUsers24h - before.NewUsers24h).Should().Be(1);
        (after.NewUsers7d - before.NewUsers7d).Should().Be(1);
        (countsAfter.Real - countsBefore.Real).Should().Be(1);
        (countsAfter.Test - countsBefore.Test).Should().Be(1);
        after.Users.Should().Be(countsAfter.Real, "the Overview and the Users filter count the same accounts");
        after.TestUsers.Should().Be(countsAfter.Test);
    }

    [Fact]
    public async Task Search_finds_an_account_by_part_of_its_id()
    {
        var part = Guid.NewGuid().ToString("N")[..8];
        var id = await SeedUserAsync($"user-live-{part}-4c1d-9e2f", $"reader.{Tag()}@example.org");
        using var scope = fx.Factory.Services.CreateScope();

        (await Queries(scope).UsersAsync(part)).Should().ContainSingle(r => r.Id == id);
        (await Queries(scope).UsersAsync(part.ToUpperInvariant())).Should().ContainSingle(r => r.Id == id);
        (await Queries(scope).UsersAsync(id)).Should().ContainSingle(r => r.Id == id, "the whole id still finds it");
        (await Queries(scope).UsersAsync($"{part}_")).Should().BeEmpty("what is typed is taken literally: _ is not a wildcard");
    }

    [Fact]
    public async Task Exports_are_counted_from_the_operations_log_by_format_and_by_source()
    {
        var tag = Tag();
        var id = await SeedUserAsync($"user-live-{tag}", $"ex{tag}@example.org");
        using var scope = fx.Factory.Services.CreateScope();
        var before = await Stats(scope).StatsAsync(7);
        var now = DateTime.UtcNow;
        await using (var db = fx.CreateDbContext())
        {
            db.Operations.AddRange(
                new Operation { Id = Guid.NewGuid(), UserId = id, Kind = "export.pdf", Format = "pdf", Source = "connector", Points = 5, CreatedAt = now },
                new Operation { Id = Guid.NewGuid(), UserId = id, Kind = "export.pdf", Format = "pdf", Source = "screens", Points = 5, CreatedAt = now },
                new Operation { Id = Guid.NewGuid(), UserId = id, Kind = "export.file", Format = "docx", Source = "screens", Points = 2, CreatedAt = now },
                // Not exports: a check through the connector, and an export job (which the count used to read).
                new Operation { Id = Guid.NewGuid(), UserId = id, Kind = "check", Format = "", Source = "connector", Points = 3, CreatedAt = now });
            db.Jobs.Add(new Job { Id = Guid.NewGuid(), TenantId = id, UserId = id, JobType = "EXPORT", Status = "completed", TargetFormat = "pdf", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        var after = await Stats(scope).StatsAsync(7);

        long Kpi(Stats s) => s.Kpis.Single(k => k.Name == "Exports").Value;
        long Count(IReadOnlyList<Slice> rows, string name) => rows.SingleOrDefault(r => r.Name == name)?.Count ?? 0;
        long Extra(IReadOnlyList<Slice> rows, string name) => rows.SingleOrDefault(r => r.Name == name)?.Extra ?? 0;

        (Kpi(after) - Kpi(before)).Should().Be(3, "three export operations; the job and the check aren't exports");
        (after.Daily.Single(x => x.Name == "Exports").Values[^1] - before.Daily.Single(x => x.Name == "Exports").Values[^1]).Should().Be(3);
        (Count(after.Exports, "pdf") - Count(before.Exports, "pdf")).Should().Be(2);
        (Extra(after.Exports, "pdf") - Extra(before.Exports, "pdf")).Should().Be(1, "one of the PDFs went through the connector");
        (Count(after.Exports, "docx") - Count(before.Exports, "docx")).Should().Be(1);
        (Count(after.ExportsBySource, "connector") - Count(before.ExportsBySource, "connector")).Should().Be(1);
        (Count(after.ExportsBySource, "screens") - Count(before.ExportsBySource, "screens")).Should().Be(2);

        int Step(Stats s, string name) => s.Funnel.Single(f => f.Name == name).Count;
        (Step(after, "Exported") - Step(before, "Exported")).Should().Be(1);
        (Step(after, AdminStats.ConnectorCheckStep) - Step(before, AdminStats.ConnectorCheckStep)).Should().Be(1);
        (Step(after, AdminStats.CleanCheckStep) - Step(before, AdminStats.CleanCheckStep)).Should().Be(0, "that step is the web editor's");
    }

    [Fact]
    public async Task Stats_count_real_accounts_only_and_give_the_test_accounts_beside()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var before = await Stats(scope).StatsAsync(7);
        var tag = Tag();
        var real = await SeedUserAsync($"user-live-{tag}-r", $"st{tag}@example.org");
        var test = await SeedUserAsync($"user-live-{tag}-t", $"st{tag}@liliaeditor.com");
        await using (var db = fx.CreateDbContext())
        {
            var now = DateTime.UtcNow;
            foreach (var id in new[] { real, test })
                db.Documents.Add(new Document { Id = Guid.NewGuid(), OwnerId = id, Title = "Draft", CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        var after = await Stats(scope).StatsAsync(7);

        long Kpi(Stats s, string name) => s.Kpis.Single(k => k.Name == name).Value;
        (Kpi(after, "Sign-ups") - Kpi(before, "Sign-ups")).Should().Be(1);
        (Kpi(after, "Active accounts") - Kpi(before, "Active accounts")).Should().Be(1);
        (after.Funnel[0].Count - before.Funnel[0].Count).Should().Be(1);
        (after.Plans.Sum(p => p.Count) - before.Plans.Sum(p => p.Count)).Should().Be(1);
        (after.TestAccounts - before.TestAccounts).Should().Be(1);
        (Kpi(after, "Documents created") - Kpi(before, "Documents created")).Should().Be(2, "volumes count every account");
        after.TopAuthors.Should().NotContain(a => a.UserId == test);
    }

    [Fact]
    public async Task Document_totals_are_the_live_ones_with_the_trash_apart_and_their_blocks()
    {
        var tag = Tag();
        var id = await SeedUserAsync($"user-live-{tag}", $"doc{tag}@example.org");
        using var scope = fx.Factory.Services.CreateScope();
        var before = await Queries(scope).OverviewAsync();
        await using (var db = fx.CreateDbContext())
        {
            var now = DateTime.UtcNow;
            var live = new Document { Id = Guid.NewGuid(), OwnerId = id, Title = "Live", CreatedAt = now, UpdatedAt = now };
            var trashed = new Document { Id = Guid.NewGuid(), OwnerId = id, Title = "Trashed", CreatedAt = now, UpdatedAt = now, DeletedAt = now };
            var playground = new Document { Id = Guid.NewGuid(), OwnerId = id, Title = "Playground", CreatedAt = now, UpdatedAt = now, IsPlayground = true };
            db.Documents.AddRange(live, trashed, playground);
            foreach (var (doc, n) in new[] { (live, 3), (trashed, 2), (playground, 4) })
                for (var i = 0; i < n; i++)
                    db.Blocks.Add(new Block { Id = Guid.NewGuid(), DocumentId = doc.Id, Type = "paragraph", SortOrder = i, CreatedAt = now, UpdatedAt = now });
            await db.SaveChangesAsync();
        }
        var after = await Queries(scope).OverviewAsync();

        (after.LiveDocuments - before.LiveDocuments).Should().Be(1, "not the trashed one, not the playground");
        (after.TrashedDocuments - before.TrashedDocuments).Should().Be(1);
        (after.LiveBlocks - before.LiveBlocks).Should().Be(3, "the live document's blocks only");
    }

    [Fact]
    public async Task Import_jobs_keep_failed_and_stuck_as_separate_numbers()
    {
        var tag = Tag();
        var id = await SeedUserAsync($"user-live-{tag}", $"imp{tag}@example.org");
        using var scope = fx.Factory.Services.CreateScope();
        var before = await Queries(scope).OverviewAsync();
        await using (var db = fx.CreateDbContext())
        {
            var now = DateTime.UtcNow;
            Job Job(string type, string status, DateTime updated) =>
                new() { Id = Guid.NewGuid(), TenantId = id, UserId = id, JobType = type, Status = status, SourceFormat = "pdf", CreatedAt = updated, UpdatedAt = updated };
            db.Jobs.AddRange(
                Job("IMPORT", "FAILED", now),
                Job("IMPORT", "PROCESSING", now.AddMinutes(-45)),   // stuck
                Job("IMPORT", "PROCESSING", now.AddMinutes(-5)),    // still at work
                Job("IMPORT", "COMPLETED", now.AddMinutes(-45)),
                Job("EXPORT", "FAILED", now));                      // not an import
            await db.SaveChangesAsync();
        }
        var after = await Queries(scope).OverviewAsync();

        (after.ImportJobsFailed7d - before.ImportJobsFailed7d).Should().Be(1);
        (after.ImportJobsStuck - before.ImportJobsStuck).Should().Be(1);
        (after.JobsFailed7d - before.JobsFailed7d).Should().Be(2, "every type, as before");
    }

    [Fact]
    public async Task The_operator_s_mark_wins_over_the_rule_needs_a_reason_and_is_logged()
    {
        var tag = Tag();
        var owner = await SeedUserAsync($"user-test-{tag}", $"oussama.dinia+mk{tag}@example.org");
        var tester = await SeedUserAsync($"user-live-{tag}", $"mk{tag}.friend@example.org");
        using var scope = fx.Factory.Services.CreateScope();
        var actions = scope.ServiceProvider.GetRequiredService<AdminActions>();
        const string admin = AdminFixture.AdminEmail;

        (await Queries(scope).UserAsync(owner))!.User.Test.Should().BeTrue("by the rule: the owner's name");
        (await actions.SetAccountMarkAsync(admin, owner, AccountMark.Real, null)).Ok.Should().BeFalse("no reason");
        (await actions.SetAccountMarkAsync(admin, owner, "staff", "The owner's own account")).Ok.Should().BeFalse("not a mark");
        (await actions.SetAccountMarkAsync(admin, "no-such-account", AccountMark.Real, "The owner's own account")).Ok.Should().BeFalse();

        (await actions.SetAccountMarkAsync(admin, owner, AccountMark.Real, "The owner's own account")).Ok.Should().BeTrue();
        (await actions.SetAccountMarkAsync(admin, owner, AccountMark.Real, "The owner's own account")).Ok.Should().BeFalse("already real");
        (await actions.SetAccountMarkAsync(admin, tester, AccountMark.Test, "A friend testing the launch")).Ok.Should().BeTrue();

        var page = (await Queries(scope).UserAsync(owner))!.User;
        page.Test.Should().BeFalse();
        page.Mark.Should().Be(AccountMark.Real);
        (await Queries(scope).UsersAsync($"mk{tag}", AccountFilter.Real)).Select(r => r.Id).Should().BeEquivalentTo([owner]);
        (await Queries(scope).UsersAsync($"mk{tag}", AccountFilter.Test)).Select(r => r.Id).Should().BeEquivalentTo([tester]);

        (await actions.SetAccountMarkAsync(admin, owner, null, "Back to the rule")).Ok.Should().BeTrue();
        (await Queries(scope).UserAsync(owner))!.User.Test.Should().BeTrue("the rule decides again");
        (await actions.SetAccountMarkAsync(admin, owner, null, "Back to the rule")).Ok.Should().BeFalse("nothing to remove");

        await using var db = fx.CreateDbContext();
        var log = await db.AdminActions.AsNoTracking().Where(a => a.TargetUserId == owner && a.Action == "account_mark").OrderBy(a => a.CreatedAt).ToListAsync();
        log.Should().HaveCount(2);
        log[0].AdminEmail.Should().Be(admin);
        log[0].Details!.RootElement.GetProperty("to").GetString().Should().Be("real");
        log[1].Details!.RootElement.GetProperty("to").GetString().Should().Be("rule");
    }

    [Fact]
    public async Task The_pages_show_the_badge_the_filter_and_what_each_number_counts()
    {
        var tag = Tag();
        var test = await SeedUserAsync($"user-live-{tag}-t", $"pg{tag}@liliaeditor.com");
        var real = await SeedUserAsync($"user-live-{tag}-r", $"pg{tag}@example.org");
        var client = fx.Client(AdminFixture.Token(AdminFixture.AdminEmail));

        var users = await client.GetStringAsync("/users");
        users.Should().Contain("admin-users-filter-option").And.Contain("data-filter=\"real\"").And.Contain("data-filter=\"test\"");
        users.Should().Contain($"pg{tag}@example.org").And.NotContain($"pg{tag}@liliaeditor.com", "the list opens on real accounts");

        var testPage = await client.GetStringAsync($"/users/{test}");
        testPage.Should().Contain("admin-user-test-badge").And.Contain("data-action=\"mark-real\"");
        var realPage = await client.GetStringAsync($"/users/{real}");
        realPage.Should().NotContain("admin-user-test-badge").And.Contain("data-action=\"mark-test\"");

        var overview = await client.GetStringAsync("/");
        overview.Should().Contain("Real accounts").And.Contain("last 24 hours").And.Contain("today (UTC)")
            .And.Contain("more in the Trash").And.Contain("data-tile=\"import-jobs-stuck\"");

        var stats = await client.GetStringAsync("/stats?days=7");
        stats.Should().Contain("First clean check (in the editor)").And.Contain("Checked through the connector")
            .And.Contain("admin-stats-accounts-note");
    }
}
