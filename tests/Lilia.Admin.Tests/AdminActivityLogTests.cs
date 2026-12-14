using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The Activity log page's data (14 Dec 2026, activity_events): the feed newest first with masked addresses and its
/// filters (source, action, account id or email, setup calls hidden, test accounts apart), one person's timeline, and the
/// last 14 days: people who connected an app, people who did something, the actions, and the most used ones.
/// </summary>
[Collection("Admin")]
public class AdminActivityLogTests(AdminFixture fx)
{
    private static ActivityEntry Row(DateTime at, string user, string source, string action, string? result = "ok", Guid? doc = null) =>
        new() { At = at, UserId = user, Source = source, Action = action, Result = result, DocumentId = doc, App = source == "mcp" ? "Claude" : null, ElapsedMs = result is null ? null : 30 };

    private async Task<(string Real, string Other, string Bot, Guid Doc, string Tag)> SeedAsync()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTime.UtcNow;
        string real = $"user-live-{tag}-r", other = $"user-live-{tag}-o", bot = $"user-live-{tag}-t";
        var doc = Guid.NewGuid();
        await using var db = fx.CreateDbContext();
        db.Users.Add(new User { Id = real, Email = $"reader{tag}@example.org", CreatedAt = now, UpdatedAt = now });
        db.Users.Add(new User { Id = other, Email = $"writer{tag}@example.org", CreatedAt = now, UpdatedAt = now });
        db.Users.Add(new User { Id = bot, Email = $"act{tag}+x@mail.grokbot.com", CreatedAt = now, UpdatedAt = now });
        db.ActivityEvents.AddRange(
            Row(now.AddMinutes(-10), real, "mcp", "initialize", result: null),
            Row(now.AddMinutes(-9), real, "mcp", "tools/list", result: null),
            Row(now.AddMinutes(-8), real, "mcp", $"add_block_{tag}", doc: doc),
            Row(now.AddMinutes(-7), real, "mcp", $"add_block_{tag}", result: "limit", doc: doc),
            Row(now.AddMinutes(-6), other, "web", $"PUT /api/documents/{{id}}/{tag}", result: "200", doc: doc),
            Row(now.AddMinutes(-5), other, "hub", "JoinDocument", doc: doc),
            Row(now.AddMinutes(-4), bot, "mcp", $"add_block_{tag}"),
            Row(now.AddDays(-20), real, "mcp", $"add_block_{tag}"));
        await db.SaveChangesAsync();
        return (real, other, bot, doc, tag);
    }

    private AdminActivityLog Log(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AdminActivityLog>();

    [Fact]
    public async Task The_feed_is_newest_first_masked_and_filters_by_source_action_account_and_setup()
    {
        var (real, other, bot, doc, tag) = await SeedAsync();
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope);

        var mine = (await log.FeedAsync(new ActivityLogFilter(Take: 1000))).Where(r => r.UserId == real || r.UserId == other).ToList();
        mine.Select(r => r.Action).Should().Equal("JoinDocument", $"PUT /api/documents/{{id}}/{tag}", $"add_block_{tag}", $"add_block_{tag}", "tools/list", "initialize", $"add_block_{tag}");
        mine.Should().OnlyContain(r => !r.Who.Contains($"reader{tag}@") && !r.Who.Contains($"writer{tag}@") && !r.Test);
        mine.Where(r => r.Setup).Select(r => r.Outcome).Should().Equal("setup", "setup");
        mine.Single(r => r.Result == "limit").Tone.Should().Be("warn");
        mine.Single(r => r.Result == "200").Tone.Should().Be("ok");

        (await log.FeedAsync(new ActivityLogFilter(Take: 1000))).Should().NotContain(r => r.UserId == bot, "test accounts are left out by default");
        (await log.FeedAsync(new ActivityLogFilter(IncludeTest: true, Take: 1000))).Should().Contain(r => r.UserId == bot && r.Test);

        (await log.FeedAsync(new ActivityLogFilter(Source: "web", Take: 1000))).Should().OnlyContain(r => r.Source == "web")
            .And.Contain(r => r.UserId == other);
        (await log.FeedAsync(new ActivityLogFilter(Action: tag))).Select(r => r.UserId).Distinct().Should().BeEquivalentTo([real, other]);
        (await log.FeedAsync(new ActivityLogFilter(User: $"writer{tag}"))).Should().OnlyContain(r => r.UserId == other).And.HaveCount(2);
        (await log.FeedAsync(new ActivityLogFilter(User: real))).Should().OnlyContain(r => r.UserId == real).And.HaveCount(5);
        (await log.FeedAsync(new ActivityLogFilter(User: real, HideSetup: true))).Should().HaveCount(3).And.OnlyContain(r => !r.Setup);
        (await log.FeedAsync(new ActivityLogFilter(User: "%"))).Should().BeEmpty("the search is text, not a pattern");
        (await log.FeedAsync(new ActivityLogFilter(Take: 3))).Should().HaveCount(3);
    }

    [Fact]
    public async Task A_person_s_timeline_has_all_their_actions_newest_first()
    {
        var (real, _, _, doc, _) = await SeedAsync();
        using var scope = fx.Factory.Services.CreateScope();
        var rows = await Log(scope).TimelineAsync(real);
        rows.Should().HaveCount(5).And.OnlyContain(r => r.UserId == real);
        rows.Should().BeInDescendingOrder(r => r.At);
        rows.Where(r => r.DocumentId == doc).Should().HaveCount(2);
    }

    [Fact]
    public async Task The_last_14_days_count_people_who_connected_people_who_did_something_and_the_top_actions()
    {
        var (_, _, _, _, tag) = await SeedAsync();
        using var scope = fx.Factory.Services.CreateScope();
        var summary = await Log(scope).SummaryAsync();

        summary.Days.Should().HaveCount(14);
        summary.Days.Should().BeInDescendingOrder(d => d.Day);
        // Other tests write today's rows too: at least this test's people and actions are counted. Today and yesterday
        // together, as the rows are minutes old and a Paris midnight may fall between them.
        var recent = summary.Days.Take(2).ToList();
        recent.Max(d => d.Connected).Should().BeGreaterThanOrEqualTo(1);
        recent.Sum(d => d.Active).Should().BeGreaterThanOrEqualTo(2);
        recent.Sum(d => d.Actions).Should().BeGreaterThanOrEqualTo(4);
        summary.TopActions.Should().HaveCountLessThanOrEqualTo(15);
        summary.TopActions.Should().BeInDescendingOrder(a => a.Count);
        summary.TopActions.Should().NotContain(a => a.Action == "initialize" || a.Action == "tools/list", "setup calls aren't actions");

        // This test's tool, alone: two calls today by the real account (the test account's and the 20-day-old one don't count).
        var mine = summary.TopActions.SingleOrDefault(a => a.Action == $"add_block_{tag}");
        if (mine is not null) mine.Count.Should().Be(2);
        (await Log(scope).SummaryAsync(includeTest: true)).Days.Take(2).Sum(d => d.Actions).Should().BeGreaterThan(recent.Sum(d => d.Actions));
    }

    [Fact]
    public async Task Copied_history_rows_count_as_connector_and_their_setup_calls_hide()
    {
        // 14 Dec 2026: rows copied from user_steps and audit_logs have source "history"; a connector step's action
        // starts with "mcp ".
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTime.UtcNow;
        var user = $"user-live-{tag}-h";
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = user, Email = $"past{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            db.ActivityEvents.AddRange(
                Row(now.AddMinutes(-3), user, "history", "mcp tools/list", result: null),
                Row(now.AddMinutes(-2), user, "history", "mcp list_documents"),
                Row(now.AddMinutes(-1), user, "history", "audit document.create", result: null));
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope);

        var rows = await log.TimelineAsync(user);
        rows.Single(r => r.Action == "mcp tools/list").Setup.Should().BeTrue();
        rows.Where(r => r.Action != "mcp tools/list").Should().OnlyContain(r => !r.Setup);
        (await log.FeedAsync(new ActivityLogFilter(User: user, HideSetup: true))).Select(r => r.Action)
            .Should().BeEquivalentTo(["mcp list_documents", "audit document.create"]);
        (await log.FeedAsync(new ActivityLogFilter(Source: "history", User: user))).Should().HaveCount(3);

        ActivityEntry.IsConnector("history", "mcp list_documents").Should().BeTrue();
        ActivityEntry.IsConnector("history", "audit document.create").Should().BeFalse();
        ActivityEntry.IsConnector("mcp", "get_outline").Should().BeTrue();
        ActivityEntry.IsSetup("mcp", "tools/list").Should().BeTrue();
        ActivityEntry.IsSetup("history", "tools/list").Should().BeFalse();
    }
}
