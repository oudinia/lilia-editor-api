using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The Activity log page's data (14 Dec 2026, activity_events): the feed newest first with masked addresses and its
/// filters (source, action, account id or email, test accounts apart), one person's timeline, and the last 14 days: people
/// who connected an app, people who did something, the actions, and the most used ones. Since the owner's "Keep those
/// apart" (14 Dec 2026), an app's setup calls are never in the feed or the actions: they are connections, grouped apart.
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
    public async Task The_feed_is_newest_first_masked_and_filters_by_source_action_account_and_kind()
    {
        var (real, other, bot, doc, tag) = await SeedAsync();
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope);

        var mine = (await log.FeedAsync(new ActivityLogFilter(Take: 1000))).Where(r => r.UserId == real || r.UserId == other).ToList();
        mine.Select(r => r.Action).Should().Equal("JoinDocument", $"PUT /api/documents/{{id}}/{tag}", $"add_block_{tag}", $"add_block_{tag}", $"add_block_{tag}");
        mine.Should().OnlyContain(r => !r.Who.Contains($"reader{tag}@") && !r.Who.Contains($"writer{tag}@") && !r.Test);
        var both = (await log.FeedAsync(new ActivityLogFilter(User: real, Rows: ActivityRows.All))).ToList();
        both.Where(r => r.Setup).Select(r => r.Outcome).Should().Equal("setup", "setup");
        mine.Single(r => r.Result == "limit").Tone.Should().Be("warn");
        mine.Single(r => r.Result == "200").Tone.Should().Be("ok");

        (await log.FeedAsync(new ActivityLogFilter(Take: 1000))).Should().NotContain(r => r.UserId == bot, "test accounts are left out by default");
        (await log.FeedAsync(new ActivityLogFilter(IncludeTest: true, Take: 1000))).Should().Contain(r => r.UserId == bot && r.Test);

        (await log.FeedAsync(new ActivityLogFilter(Source: "web", Take: 1000))).Should().OnlyContain(r => r.Source == "web")
            .And.Contain(r => r.UserId == other);
        (await log.FeedAsync(new ActivityLogFilter(Action: tag))).Select(r => r.UserId).Distinct().Should().BeEquivalentTo([real, other]);
        (await log.FeedAsync(new ActivityLogFilter(User: $"writer{tag}"))).Should().OnlyContain(r => r.UserId == other).And.HaveCount(2);
        (await log.FeedAsync(new ActivityLogFilter(User: real))).Should().OnlyContain(r => r.UserId == real && !r.Setup).And.HaveCount(3);
        (await log.FeedAsync(new ActivityLogFilter(User: real, Rows: ActivityRows.Connections))).Select(r => r.Action).Should().Equal("tools/list", "initialize");
        both.Should().HaveCount(5);
        (await log.FeedAsync(new ActivityLogFilter(User: "%"))).Should().BeEmpty("the search is text, not a pattern");
        (await log.FeedAsync(new ActivityLogFilter(Take: 3))).Should().HaveCount(3);
    }

    [Fact]
    public async Task A_person_s_timeline_has_what_they_did_newest_first_and_their_connections_apart()
    {
        var (real, _, _, doc, tag) = await SeedAsync();
        using var scope = fx.Factory.Services.CreateScope();
        var timeline = await Log(scope).TimelineAsync(real);
        timeline.Who.Should().NotBeNullOrEmpty().And.NotContain($"reader{tag}@");
        var rows = timeline.Actions;
        rows.Should().HaveCount(3).And.OnlyContain(r => r.UserId == real && !r.Setup);
        rows.Should().BeInDescendingOrder(r => r.At);
        rows.Where(r => r.DocumentId == doc).Should().HaveCount(2);

        // initialize and tools/list a minute apart: one connection.
        var connection = timeline.Connections.Should().ContainSingle().Subject;
        (connection.Title, connection.Detail, connection.Calls, connection.App).Should().Be(("Connected from Claude", "initialize, tools list", 2, "Claude"));
        connection.End.Should().BeAfter(connection.Start);
    }

    [Fact]
    public async Task The_default_feed_never_holds_a_setup_call_live_or_copied()
    {
        await SeedAsync();
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTime.UtcNow;
        var user = $"user-live-{tag}-s";
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = user, Email = $"setup{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            // A second apart, in the order an app sends them.
            for (var i = 0; i < ActivityEntry.SetupActions.Length; i++)
            {
                db.ActivityEvents.Add(Row(now.AddSeconds(-30 + i), user, "mcp", ActivityEntry.SetupActions[i], result: null));
                db.ActivityEvents.Add(Row(now.AddSeconds(-30 + i), user, "history", ActivityEntry.HistorySetupActions[i], result: null));
            }
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope);

        foreach (var filter in new[] { new ActivityLogFilter(Take: 1000), new ActivityLogFilter(IncludeTest: true, Take: 1000),
                     new ActivityLogFilter(Source: "mcp", Take: 1000), new ActivityLogFilter(Source: "history", Take: 1000),
                     new ActivityLogFilter(Action: "list", Take: 1000), new ActivityLogFilter(User: user), new ActivityLogFilter(Since: now.AddMinutes(-1)) })
            (await log.FeedAsync(filter)).Should().NotContain(r => r.Setup || ActivityEntry.IsSetup(r.Source, r.Action), $"{filter} lists actions only");

        (await log.FeedAsync(new ActivityLogFilter(User: user, Rows: ActivityRows.Connections))).Should().HaveCount(12).And.OnlyContain(r => r.Setup);
        var connections = await log.ConnectionsAsync(new ActivityLogFilter(User: user));
        // Live (Claude) and copied (no app): one connection each.
        connections.Should().HaveCount(2);
        connections.Single(c => c.App == "Claude").Steps.Should().Equal("initialize", "tools list", "prompts list", "resources list", "resource templates list", "log level");
        connections.Single(c => c.App is null).Title.Should().Be("Connected an app");
        (await log.TimelineAsync(user)).Actions.Should().BeEmpty();
    }

    [Fact]
    public void Setup_calls_of_one_app_within_two_minutes_of_each_other_are_one_connection()
    {
        var t0 = new DateTime(2026, 12, 14, 6, 32, 0, DateTimeKind.Utc);
        ActivityLogRow Call(int seconds, string action, string? app = "Claude", string user = "u1", string source = "mcp") =>
            new(t0.AddSeconds(seconds), user, "someone", source, action, null, app, null, null, ActivityEntry.IsSetup(source, action), false);

        var connections = AdminActivityLog.Connections([
            Call(0, "initialize"), Call(30, "tools/list"), Call(60, "prompts/list"), Call(90, "tools/list"),
            Call(40, "tools/list", app: "ChatGPT"),
            Call(600, "initialize"), Call(690, "tools/list"),
            Call(1200, "initialize"), Call(1290, "tools/list"), Call(1380, "prompts/list"),
            Call(0, "initialize", user: "u2"),
            Call(-86400, "mcp tools/list", app: null, source: "history"),
            Call(5, "list_documents"), // not a setup call: never in a connection
        ]);

        connections.Select(c => (c.UserId, c.App, c.Start, c.Calls, c.Detail)).Should().Equal(
            ("u1", "Claude", t0.AddSeconds(1200), 3, "initialize, tools list, prompts list"), // chained: each within 2 min of the one before
            ("u1", "Claude", t0.AddSeconds(600), 2, "initialize, tools list"),                // 9 min after the first: a new one
            ("u1", "Claude", t0, 4, "initialize, tools list, prompts list"),                  // a repeated step once
            ("u1", "ChatGPT", t0.AddSeconds(40), 1, "tools list"),                             // another app: apart
            ("u2", "Claude", t0, 1, "initialize"),                                             // another person: apart
            ("u1", (string?)null, t0.AddSeconds(-86400), 1, "tools list"));                    // copied history
        connections[0].Title.Should().Be("Connected from Claude");
        connections[5].Title.Should().Be("Connected an app");
        AdminActivityLog.StepName("mcp resources/templates/list").Should().Be("resource templates list");
    }

    [Fact]
    public async Task Each_kind_has_its_own_page_actions_never_hold_setup_calls_and_connections_hold_only_them()
    {
        // 14 Dec 2026 (the owner: "Separate pages per category better."): Actions, Connections and People are their own
        // pages behind a tab bar; a person's timeline is two tabs.
        var (real, _, _, _, tag) = await SeedAsync();
        var client = fx.Client(AdminFixture.Token(AdminFixture.AdminEmail));

        var actions = await client.GetStringAsync("/activity-log");
        actions.Should().Contain($"add_block_{tag}");
        actions.Should().NotContain("tools/list").And.NotContain("initialize").And.NotContain("tools list");
        actions.Should().NotContain("data-testid=\"admin-activitylog-connection\"").And.NotContain("Show connections");
        actions.Should().Contain("data-testid=\"admin-activitylog-source-history\"", "the source filter stays");
        Tabs(actions, "actions", test: false);

        var connections = await client.GetStringAsync("/activity-log/connections");
        connections.Should().Contain("data-testid=\"admin-activitylog-connection\"");
        connections.Should().Contain("<strong>Connected from Claude</strong>").And.Contain("(initialize, tools list)");
        connections.Should().NotContain($"add_block_{tag}").And.NotContain("data-testid=\"admin-activitylog-row\"");
        connections.Should().Contain($"href=\"activity-log/{real}\"");
        Tabs(connections, "connections", test: false);

        var did = await client.GetStringAsync($"/activity-log/{real}");
        did.Should().Contain($"add_block_{tag}").And.Contain("data-testid=\"admin-activitylog-row\"");
        did.Should().NotContain("initialize").And.NotContain("tools list").And.NotContain("data-testid=\"admin-activitylog-connection\"");
        did.Should().MatchRegex($"class=\"tab on\" href=\"activity-log/{real}\" aria-current=\"page\" data-testid=\"admin-activityperson-tabs-did\">What they did \\(3\\)<");
        did.Should().Contain($"href=\"activity-log/{real}/connections\" data-testid=\"admin-activityperson-tabs-connections\">Connections (1)<");
        Tabs(did, "people", test: false);

        var theirs = await client.GetStringAsync($"/activity-log/{real}/connections");
        theirs.Should().Contain("<strong>Connected from Claude</strong>").And.Contain("(initialize, tools list)");
        theirs.Should().NotContain($"add_block_{tag}").And.NotContain("data-testid=\"admin-activitylog-row\"");
        theirs.Should().Contain("class=\"tab on\" href=\"activity-log/" + real + "/connections\" aria-current=\"page\"");

        var people = await client.GetStringAsync("/activity-log/people?test=1");
        people.Should().Contain("<th>Last action</th>").And.Contain("<th>Last connected</th>").And.Contain("<th>Connections</th>");
        people.Should().NotContain("Setup calls").And.NotContain("tools/list");
        Tabs(people, "people", test: true);
    }

    [Fact]
    public async Task The_tabs_keep_the_test_switch_in_every_link()
    {
        var (real, _, bot, _, _) = await SeedAsync();
        var client = fx.Client(AdminFixture.Token(AdminFixture.AdminEmail));

        var actions = await client.GetStringAsync("/activity-log?test=1");
        Tabs(actions, "actions", test: true);
        actions.Should().Contain($"href=\"activity-log/{bot}?test=1\"", "a row's person link keeps the switch");
        actions.Should().Contain("href=\"activity-log/people?filter=today&amp;test=1\"", "the cards keep it too");
        actions.Should().Contain("href=\"activity-log/connections?test=1\" data-testid=\"admin-activitylog-to-connections\"");

        var connections = await client.GetStringAsync("/activity-log/connections?test=1");
        Tabs(connections, "connections", test: true);
        connections.Should().Contain("class=\"pill on\" href=\"activity-log/connections\" aria-label=\"Include test accounts: on\"");
        (await client.GetStringAsync("/activity-log/connections")).Should()
            .Contain("href=\"activity-log/connections?test=1\" aria-label=\"Include test accounts: off\"");

        var theirs = await client.GetStringAsync($"/activity-log/{real}/connections?test=1");
        Tabs(theirs, "people", test: true);
        theirs.Should().Contain($"href=\"activity-log/{real}?test=1\" data-testid=\"admin-activityperson-tabs-did\"");
        theirs.Should().Contain("href=\"activity-log/people?test=1\" data-testid=\"admin-activitylog-people-back\"");

        (await client.GetStringAsync("/activity-log/people?test=1")).Should().Contain($"href=\"activity-log/{bot}?test=1\"");
    }

    /// <summary>The Activity log's tab bar: three links in order, the current one marked, each keeping the switch.</summary>
    private static void Tabs(string page, string current, bool test)
    {
        var q = test ? "?test=1" : "";
        var tabs = new[] { ("actions", "activity-log", "Actions"), ("connections", "activity-log/connections", "Connections"), ("people", "activity-log/people", "People") };
        var at = -1;
        foreach (var (key, href, label) in tabs)
        {
            var on = key == current;
            var link = $"<a class=\"tab {(on ? "on" : "")}\" href=\"{href}{q}\"{(on ? " aria-current=\"page\"" : "")} data-testid=\"admin-activitylog-tabs-{key}\">{label}</a>";
            page.Should().Contain(link);
            page.IndexOf(link, StringComparison.Ordinal).Should().BeGreaterThan(at, "the tabs are in order");
            at = page.IndexOf(link, StringComparison.Ordinal);
        }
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
    public async Task Copied_history_rows_count_as_connector_and_their_setup_calls_are_connections()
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
        rows.Actions.Select(r => r.Action).Should().Equal("audit document.create", "mcp list_documents");
        rows.Connections.Should().ContainSingle().Which.Detail.Should().Be("tools list");
        (await log.FeedAsync(new ActivityLogFilter(User: user))).Select(r => r.Action)
            .Should().BeEquivalentTo(["mcp list_documents", "audit document.create"]);
        (await log.FeedAsync(new ActivityLogFilter(Source: "history", User: user))).Should().HaveCount(2);
        (await log.FeedAsync(new ActivityLogFilter(Source: "history", User: user, Rows: ActivityRows.All))).Should().HaveCount(3);

        ActivityEntry.IsConnector("history", "mcp list_documents").Should().BeTrue();
        ActivityEntry.IsConnector("history", "audit document.create").Should().BeFalse();
        ActivityEntry.IsConnector("mcp", "get_outline").Should().BeTrue();
        ActivityEntry.IsSetup("mcp", "tools/list").Should().BeTrue();
        ActivityEntry.IsSetup("history", "tools/list").Should().BeFalse();
    }
}
