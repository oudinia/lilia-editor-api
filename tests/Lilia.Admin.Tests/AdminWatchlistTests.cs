using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The watchlist against the database (1 Dec 2026): the accounts it lists and why, real accounts by default, the
/// behaviour read from steps, operations, compiles and import jobs, "Looks fine" written to admin_actions and hiding an
/// account until its score goes up, the page and the account page's card. The accounts mimic the day's sign-ups
/// (hackingisfunn@gmail.com through the connector) and ordinary people who must not show.
/// </summary>
[Collection("Admin")]
public class AdminWatchlistTests(AdminFixture fx)
{
    private HttpClient Client() => fx.Client(AdminFixture.Token(AdminFixture.AdminEmail));
    private static AdminWatchlist Watchlist(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AdminWatchlist>();

    private async Task<string> SeedUserAsync(string email, string? name = null, DateTime? created = null, Action<string, Lilia.Infrastructure.Data.LiliaDbContext>? more = null)
    {
        var id = $"user-live-wl-{Guid.NewGuid():N}"[..30];
        var at = created ?? DateTime.UtcNow.AddHours(-2);
        await using var db = fx.CreateDbContext();
        db.Users.Add(new User { Id = id, Email = email, Name = name, CreatedAt = at, UpdatedAt = at });
        more?.Invoke(id, db);
        await db.SaveChangesAsync();
        return id;
    }

    private static string Unique(string local, string domain = "gmail.com") => $"{local}.{Tag()}@{domain}";

    // Letters without vowels, so a random tag never spells a listed word (a hex tag's "a55" reads as "ass").
    private static string Tag() => string.Concat(Guid.NewGuid().ToString("N")[..8].Select(c => "qxzjvwyk"[Convert.ToInt32(c.ToString(), 16) % 8]));

    [Fact]
    public async Task The_day_s_connector_sign_up_is_listed_with_a_plain_reason_and_ordinary_people_are_not()
    {
        var hacker = await SeedUserAsync($"hackingisfunn{Tag()}@gmail.com", more: (id, db) =>
        {
            db.UserSteps.Add(new UserStep { UserId = id, At = DateTime.UtcNow.AddHours(-2), Kind = "connector.connected", Source = "connector", Detail = "Claude (abc)", SessionId = "srv-x" });
            db.Documents.Add(new Document { Id = Guid.NewGuid(), OwnerId = id, Title = "Secret title", CreatedAt = DateTime.UtcNow.AddHours(-1), UpdatedAt = DateTime.UtcNow.AddHours(-1) });
        });
        var curie = await SeedUserAsync(Unique("marie.curie", "sorbonne.fr"), "Marie Curie");
        var sharma = await SeedUserAsync(Unique("priya.sharma"), "Priya Sharma");
        var lilia = await SeedUserAsync(Unique("lilia.benali"), "Lilia Benali");

        using var scope = fx.Factory.Services.CreateScope();
        var rows = await Watchlist(scope).ListAsync();

        var row = rows.Should().ContainSingle(r => r.UserId == hacker).Which;
        row.Score.Should().Be(3);
        row.Reasons.Select(r => r.Text).Should().Equal("Address contains 'hacking'");
        row.Documents.Should().Be(1);
        row.LastActive.Should().NotBeNull();
        row.Test.Should().BeFalse();
        rows.Select(r => r.UserId).Should().NotContain([curie, sharma, lilia]);
        rows.Should().OnlyContain(r => r.Score > 0);
        rows.Select(r => r.CreatedAt).Should().BeInDescendingOrder("newest first");
    }

    [Fact]
    public async Task Test_accounts_are_left_out_unless_asked_for()
    {
        var test = await SeedUserAsync($"hack-{Tag()}@lilia.test");
        using var scope = fx.Factory.Services.CreateScope();
        (await Watchlist(scope).ListAsync()).Select(r => r.UserId).Should().NotContain(test);
        var all = await Watchlist(scope).ListAsync(includeTest: true);
        all.Should().ContainSingle(r => r.UserId == test).Which.Test.Should().BeTrue();
    }

    [Fact]
    public async Task Behaviour_is_read_from_steps_operations_compiles_and_imports()
    {
        var t0 = DateTime.UtcNow.AddHours(-3);
        // A seeded plan with a daily connector allowance (the migrations seed them).
        Plan plan;
        await using (var db = fx.CreateDbContext())
            plan = (await db.Plans.AsNoTracking().ToListAsync()).First(p => AdminConnector.ReadCap(p.Caps) is > 1);
        var cap = AdminConnector.ReadCap(plan.Caps)!.Value;

        var busy = await SeedUserAsync(Unique("jean.dupont"), created: t0, more: (id, db) =>
        {
            // 12 errors in 6 minutes, two of them 429s, and a failed connector call.
            for (var i = 0; i < 11; i++)
                db.UserSteps.Add(new UserStep { UserId = id, At = t0.AddSeconds(i * 30), Kind = "error", Source = "web", Route = "/api/documents/{id}", Status = i < 2 ? 429 : 500, SessionId = "tab-busy" });
            db.UserSteps.Add(new UserStep { UserId = id, At = t0.AddMinutes(6), Kind = "connector.call", Source = "connector", Route = "/api/mcp", Detail = "get_outline: error", SessionId = "srv-busy" });
            db.AiRequests.Add(new AiRequest { Id = Guid.NewGuid(), UserId = id, Status = "rate_limited", Model = "m", PromptHash = "h", CreatedAt = t0 });
            // The day's whole connector allowance in 4 minutes.
            db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = id, PlanId = plan.Id, Status = "active", StartedAt = t0.AddDays(-1), CreatedAt = t0, UpdatedAt = t0 });
            for (var i = 0; i < cap; i++)
                db.Operations.Add(new Operation { Id = Guid.NewGuid(), UserId = id, Kind = "read", Source = "connector", Points = 1,
                    CreatedAt = t0.Date.AddHours(9).AddSeconds(i * 240.0 / (cap - 1)) });
            // A compile that asked for /etc/passwd, and an import refused for its size.
            db.LaTeXCompilationEvents.Add(new LaTeXCompilationEvent { Id = Guid.NewGuid(), UserId = id, EventType = "validate_document", Success = false,
                ErrorCategory = "missing_file", ErrorToken = "/etc/passwd", ErrorRaw = "! secret raw error", OccurredAt = t0 });
            db.Jobs.Add(new Job { Id = Guid.NewGuid(), TenantId = id, UserId = id, JobType = "IMPORT", Status = "FAILED", SourceFormat = "zip",
                ErrorMessage = "Confidential.zip is too large (80 MB)", CreatedAt = t0, UpdatedAt = t0 });
        });
        // Three accounts made in one browser tab, minutes apart; a fourth in it, weeks older, doesn't count.
        var tab = $"tab-{Guid.NewGuid():N}";
        async Task<string> InTab(string local, DateTime at) => await SeedUserAsync(Unique(local), created: at, more: (id, db) =>
            db.UserSteps.Add(new UserStep { UserId = id, At = DateTime.UtcNow.AddMinutes(-30), Kind = "session.start", Source = "web", SessionId = tab }));
        var a = await InTab("alice.martin", t0);
        var b = await InTab("bob.durand", t0.AddMinutes(3));
        var c = await InTab("carla.ruiz", t0.AddMinutes(8));
        var old = await InTab("dan.moreau", t0.AddDays(-20));
        var calm = await SeedUserAsync(Unique("calm.person"), created: t0, more: (id, db) =>
        {
            for (var i = 0; i < 9; i++)   // 9 errors: under the burst
                db.UserSteps.Add(new UserStep { UserId = id, At = t0.AddSeconds(i * 20), Kind = "error", Source = "web", Status = 500, SessionId = "tab-calm" });
            db.LaTeXCompilationEvents.Add(new LaTeXCompilationEvent { Id = Guid.NewGuid(), UserId = id, EventType = "validate_document", Success = false,
                ErrorCategory = "undefined_control_sequence", ErrorToken = "\\foo", OccurredAt = t0 });
        });

        using var scope = fx.Factory.Services.CreateScope();
        var rows = (await Watchlist(scope).ListAsync()).ToDictionary(r => r.UserId);

        var busyRow = rows[busy];
        busyRow.Reasons.Select(r => r.Code).Should().BeEquivalentTo([AdminWatchlist.ErrorBurst, AdminWatchlist.Blocked, AdminWatchlist.ConnectorCap,
            AdminWatchlist.CompileFileAccess, AdminWatchlist.ImportRefused]);
        var text = busyRow.Reasons.ToDictionary(r => r.Code, r => r.Text);
        text[AdminWatchlist.ErrorBurst].Should().Be("12 errors in 10 minutes");
        text[AdminWatchlist.Blocked].Should().Be("Refused 3 times for too many requests");
        text[AdminWatchlist.ConnectorCap].Should().Be($"Used the day's {cap} connector actions in 4 min");
        text[AdminWatchlist.CompileFileAccess].Should().Be("Compile tried to read a file");
        text[AdminWatchlist.ImportRefused].Should().Be("Import refused: archive or size");
        busyRow.Score.Should().Be(2 + 2 + 2 + 4 + 2);
        busyRow.Reasons.First().Code.Should().Be(AdminWatchlist.CompileFileAccess, "the heaviest reason first");
        busyRow.Reasons.Should().NotContain(r => (r.Title ?? "").Contains("secret") || r.Text.Contains("Confidential"), "never a raw error or a file name");

        foreach (var id in new[] { a, b, c })
            rows[id].Reasons.Should().ContainSingle(r => r.Code == AdminWatchlist.SharedSession).Which.Text.Should().Be("Same browser tab as 2 other new accounts");
        rows.Should().NotContainKey(old);
        rows.Should().NotContainKey(calm);

        var one = await Watchlist(scope).ForUserAsync(b);
        one!.Reasons.Single().Text.Should().Be("Same browser tab as 2 other new accounts", "the account page finds the others in the tab too");
        (await Watchlist(scope).ForUserAsync(calm)).Should().BeNull();
    }

    [Fact]
    public async Task Looks_fine_is_recorded_hides_the_account_and_a_higher_score_brings_it_back()
    {
        var id = await SeedUserAsync(Unique("pwn.master"));
        using var scope = fx.Factory.Services.CreateScope();
        var watch = Watchlist(scope);

        var ok = await watch.LooksFineAsync("ops@lilia.test", id);
        ok.Ok.Should().BeTrue();
        (await watch.ListAsync()).Select(r => r.UserId).Should().NotContain(id);
        var reviewed = (await watch.ListAsync(WatchView.Reviewed)).Should().ContainSingle(r => r.UserId == id).Which;
        reviewed.Review!.AdminEmail.Should().Be("ops@lilia.test");
        reviewed.Review.Score.Should().Be(3);
        (await watch.ListAsync(WatchView.All)).Select(r => r.UserId).Should().Contain(id);

        await using (var db = fx.CreateDbContext())
        {
            var action = await db.AdminActions.SingleAsync(a => a.TargetUserId == id);
            action.Action.Should().Be(AdminWatchlist.ReviewAction);
            action.AdminEmail.Should().Be("ops@lilia.test");
            action.Details!.RootElement.GetProperty("score").GetInt32().Should().Be(3);
            // Something new: a compile asking to run a command.
            db.LaTeXCompilationEvents.Add(new LaTeXCompilationEvent { Id = Guid.NewGuid(), UserId = id, EventType = "validate_document", Success = false,
                ErrorToken = "\\write18", ErrorCategory = "undefined_control_sequence", OccurredAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var back = (await watch.ListAsync()).Should().ContainSingle(r => r.UserId == id).Which;
        back.NewSinceReview.Should().BeTrue();
        back.Score.Should().Be(7);
        back.Reasons.Select(r => r.Text).Should().Contain("Compile tried to run a command");

        (await watch.LooksFineAsync("ops@lilia.test", await SeedUserAsync(Unique("marie.curie")))).Ok.Should().BeFalse("not on the watchlist");
    }

    [Fact]
    public async Task The_page_lists_reasons_as_chips_in_cards_and_the_account_page_shows_its_card()
    {
        var id = await SeedUserAsync(Unique("lilia.support"), "Lilia Support");
        var html = await Client().GetStringAsync("/watchlist");

        html.Should().MatchRegex("data-testid=\"admin-nav-current\"[^>]*>Watchlist<");
        html.Should().Contain("data-testid=\"admin-nav-watchlist\"");
        html.Should().MatchRegex("<table class=\"cards\"[^>]*data-testid=\"admin-watchlist\"");
        var row = Regex.Match(html, $"<tr[^>]*data-user-id=\"{id}\".*?</tr>", RegexOptions.Singleline).Value;
        row.Should().Contain("data-testid=\"admin-watchlist-reason\"").And.Contain("Address contains &#x27;liliasupport&#x27;")
            .And.Contain("data-label=\"Score\"").And.Contain("data-testid=\"admin-watchlist-open\"")
            .And.Contain("data-action=\"ok:" + id + "\"");
        foreach (var cell in new[] { "Email", "Joined", "Reasons", "Score", "Documents", "Last active", "Review" })
            row.Should().Contain($"data-label=\"{cell}\"");
        html.Should().Contain("data-testid=\"admin-watchlist-include-test\"").And.Contain("data-testid=\"admin-watchlist-view-option\"");

        var page = await Client().GetStringAsync($"/users/{id}");
        page.Should().Contain("data-testid=\"admin-user-watchlist\"").And.Contain("Not reviewed yet");
        var plain = await Client().GetStringAsync($"/users/{await SeedUserAsync(Unique("marie.curie"))}");
        plain.Should().NotContain("data-testid=\"admin-user-watchlist\"");
    }
}
