using FluentAssertions;
using Lilia.Admin.Components.Layout;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The Activity log's cards and people list (14 Dec 2026, the owner: "I prefer clicking on a card and going to list of
/// activities and users. Sortable by most recent."): the numbers on the cards, the people behind each card, the three
/// orders, test accounts apart unless asked, copied history rows counted and setup calls never counted as actions.
/// Each test runs on its own day in 2025 with a fixed clock, so the rows other tests write (today's) stay out of its
/// 14 days and the counts are exact.
/// </summary>
[Collection("Admin")]
public class AdminActivityPeopleTests(AdminFixture fx)
{
    private sealed class FixedClock(DateTime utc) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utc, TimeSpan.Zero);
    }

    private sealed record Seeded(string Alice, string Bob, string Carol, string Dan, string Eve, string Old, string Bot, string Tag);

    private static ActivityEntry Row(DateTime at, string user, string source, string action, string? app = null, string? result = "ok") =>
        new() { At = at, UserId = user, Source = source, Action = action, App = app, Result = result };

    /// <summary>
    /// Noon in Paris on <paramref name="now"/>'s day. Alice: connector today (one setup call, one action) and 3 days ago.
    /// Bob: new 5 days ago, editor saves 2 days ago. Carol: only an app's setup call, yesterday. Dan: new yesterday, nothing
    /// done. Eve: copied history rows today (one action, one setup call). Old: active 20 days ago only. Bot: a test
    /// account, new, one action today.
    /// </summary>
    private async Task<Seeded> SeedAsync(DateTime now)
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        string U(string who) => $"user-live-{tag}-{who}";
        var s = new Seeded(U("alice"), U("bob"), U("carol"), U("dan"), U("eve"), U("old"), U("bot"), tag);
        await using var db = fx.CreateDbContext();
        void Add(string id, string email, DateTime created) =>
            db.Users.Add(new User { Id = id, Email = email, CreatedAt = created, UpdatedAt = created });
        Add(s.Alice, $"alice{tag}@example.org", now.AddDays(-30));
        Add(s.Bob, $"bob{tag}@example.org", now.AddDays(-5));
        Add(s.Carol, $"carol{tag}@example.org", now.AddDays(-20));
        Add(s.Dan, $"dan{tag}@example.org", now.AddDays(-1));
        Add(s.Eve, $"eve{tag}@example.org", now.AddDays(-40));
        Add(s.Old, $"old{tag}@example.org", now.AddDays(-60));
        Add(s.Bot, $"bot{tag}+x@mail.grokbot.com", now.AddDays(-2));
        db.ActivityEvents.AddRange(
            Row(now.AddHours(-2), s.Alice, "mcp", "initialize", "Claude", result: null),
            Row(now.AddHours(-1), s.Alice, "mcp", "add_block", "Claude"),
            Row(now.AddDays(-3), s.Alice, "mcp", "get_outline", "Claude"),
            Row(now.AddDays(-2), s.Bob, "web", "PUT /api/documents/{id}", result: "200"),
            Row(now.AddDays(-2).AddMinutes(1), s.Bob, "hub", "JoinDocument"),
            Row(now.AddDays(-1), s.Carol, "mcp", "tools/list", "ChatGPT", result: null),
            Row(now.AddMinutes(-40), s.Eve, "history", "mcp tools/list", result: null),
            Row(now.AddMinutes(-30), s.Eve, "history", "mcp list_documents"),
            Row(now.AddDays(-20), s.Old, "mcp", "add_block", "Claude"),
            Row(now.AddMinutes(-10), s.Bot, "mcp", "add_block", "Claude"));
        db.Documents.Add(new Document { Id = Guid.NewGuid(), OwnerId = s.Alice, Title = "One", CreatedAt = now, UpdatedAt = now });
        db.Documents.Add(new Document { Id = Guid.NewGuid(), OwnerId = s.Alice, Title = "Two", CreatedAt = now, UpdatedAt = now });
        db.Documents.Add(new Document { Id = Guid.NewGuid(), OwnerId = s.Alice, Title = "Gone", CreatedAt = now, UpdatedAt = now, DeletedAt = now });
        await db.SaveChangesAsync();
        return s;
    }

    private static DateTime ParisNoon(int year, int month, int day) =>
        Fmt.ParisDayStartUtc(new DateOnly(year, month, day)).AddHours(12);

    private AdminActivityLog Log(IServiceScope scope, DateTime now) => new(
        scope.ServiceProvider.GetRequiredService<IDbContextFactory<LiliaDbContext>>(), new FixedClock(now),
        scope.ServiceProvider.GetRequiredService<IConfiguration>());

    [Fact]
    public async Task The_cards_count_real_people_today_and_over_14_days_and_the_switch_adds_test_accounts()
    {
        var now = ParisNoon(2025, 1, 12);
        await SeedAsync(now);
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope, now);

        // Today: Alice and Eve (history counts); Carol's setup call doesn't. Connected: Alice, Carol, Eve. Did something:
        // Alice, Bob, Eve. New: Bob and Dan. Actions today: Alice's add_block and Eve's list_documents.
        (await log.CardsAsync()).Should().Be(new ActivityLogCards(ActiveToday: 2, Connected: 3, Active: 3, NewAccounts: 2, ActionsToday: 2));
        (await log.CardsAsync(includeTest: true)).Should().Be(new ActivityLogCards(3, 4, 4, 3, 3));
    }

    [Fact]
    public async Task Each_card_s_people_are_the_ones_it_counts()
    {
        var now = ParisNoon(2025, 4, 12);
        var s = await SeedAsync(now);
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope, now);

        async Task<List<string>> Ids(ActivityPeopleFilter filter, bool test = false) =>
            (await log.PeopleAsync(filter, includeTest: test)).People.Select(p => p.UserId).ToList();

        (await Ids(ActivityPeopleFilter.Today)).Should().Equal(s.Eve, s.Alice);
        (await Ids(ActivityPeopleFilter.Connected)).Should().Equal(s.Eve, s.Alice, s.Carol);
        (await Ids(ActivityPeopleFilter.Active)).Should().Equal(s.Eve, s.Alice, s.Bob);
        (await Ids(ActivityPeopleFilter.New)).Should().Equal([s.Bob, s.Dan], "Dan has done nothing: last");
        (await Ids(ActivityPeopleFilter.All)).Should().Equal(s.Eve, s.Alice, s.Carol, s.Bob);

        var cards = await log.CardsAsync();
        (await Ids(ActivityPeopleFilter.Today)).Should().HaveCount(cards.ActiveToday);
        (await Ids(ActivityPeopleFilter.Connected)).Should().HaveCount(cards.Connected);
        (await Ids(ActivityPeopleFilter.Active)).Should().HaveCount(cards.Active);
        (await Ids(ActivityPeopleFilter.New)).Should().HaveCount(cards.NewAccounts);

        (await Ids(ActivityPeopleFilter.Today, test: true)).Should().Equal(s.Bot, s.Eve, s.Alice);
        (await log.PeopleAsync(ActivityPeopleFilter.Today, includeTest: true)).People.Should().ContainSingle(p => p.Test).Which.UserId.Should().Be(s.Bot);
        (await Ids(ActivityPeopleFilter.New, test: true)).Should().Equal(s.Bot, s.Bob, s.Dan);
    }

    [Fact]
    public async Task The_list_sorts_by_most_recent_by_default_then_joined_or_actions()
    {
        var now = ParisNoon(2025, 7, 12);
        var s = await SeedAsync(now);
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope, now);

        async Task<List<string>> Ids(ActivityPeopleSort sort) =>
            (await log.PeopleAsync(ActivityPeopleFilter.All, sort)).People.Select(p => p.UserId).ToList();

        (await log.PeopleAsync()).Sort.Should().Be(ActivityPeopleSort.Recent);
        (await Ids(ActivityPeopleSort.Recent)).Should().Equal(s.Eve, s.Alice, s.Carol, s.Bob);
        (await Ids(ActivityPeopleSort.Joined)).Should().Equal(s.Bob, s.Carol, s.Alice, s.Eve);
        // Alice and Bob have two actions each: the most recent first.
        (await Ids(ActivityPeopleSort.Actions)).Should().Equal(s.Alice, s.Bob, s.Eve, s.Carol);

        AdminActivityLog.ParseSort(null).Should().Be(ActivityPeopleSort.Recent);
        AdminActivityLog.ParseSort("JOINED").Should().Be(ActivityPeopleSort.Joined);
        AdminActivityLog.ParseSort("actions").Should().Be(ActivityPeopleSort.Actions);
        AdminActivityLog.ParseSort("'; drop table users --").Should().Be(ActivityPeopleSort.Recent);
        AdminActivityLog.ParseFilter("connected").Should().Be(ActivityPeopleFilter.Connected);
        AdminActivityLog.ParseFilter("nonsense").Should().Be(ActivityPeopleFilter.All);
    }

    [Fact]
    public async Task A_row_has_the_last_action_the_counts_apps_and_documents_with_history_counted_and_setup_apart()
    {
        var now = ParisNoon(2025, 10, 12);
        var s = await SeedAsync(now);
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope, now);

        var all = (await log.PeopleAsync()).People.ToDictionary(p => p.UserId);
        var alice = all[s.Alice];
        alice.Who.Should().NotContain($"alice{s.Tag}@", "addresses are masked");
        alice.Test.Should().BeFalse();
        alice.LastActionAt.Should().Be(now.AddHours(-1));
        alice.LastAction.Should().Be("add_block");
        (alice.LastConnectedAt, alice.LastConnectedApp).Should().Be((now.AddHours(-2), "Claude"));
        alice.LastAt.Should().Be(now.AddHours(-1));
        alice.Actions.Should().Be(2);
        alice.Connections.Should().Be(1);
        alice.Apps.Should().Equal("Claude");
        alice.Documents.Should().Be(2, "the trashed one doesn't count");
        alice.Joined.Should().Be(now.AddDays(-30));

        var carol = all[s.Carol];
        // Only an app connecting: no last action ("— nothing yet" on the page), connected yesterday.
        (carol.LastAction, carol.LastActionAt, carol.Actions, carol.Connections).Should().Be(((string?)null, (DateTime?)null, 0, 1));
        (carol.LastConnectedAt, carol.LastConnectedApp, carol.LastAt).Should().Be((now.AddDays(-1), "ChatGPT", now.AddDays(-1)));
        carol.Apps.Should().Equal("ChatGPT");

        var eve = all[s.Eve];
        (eve.LastAction, eve.LastSource, eve.Actions, eve.Connections).Should().Be(("mcp list_documents", "history", 1, 1));
        (eve.LastConnectedAt, eve.LastConnectedApp).Should().Be((now.AddMinutes(-40), (string?)null));

        // Today only: Alice's action 3 days ago is outside it.
        var today = (await log.PeopleAsync(ActivityPeopleFilter.Today)).People.Single(p => p.UserId == s.Alice);
        (today.Actions, today.Connections).Should().Be((1, 1));

        all.Should().NotContainKey(s.Old, "20 days ago is outside the 14");
        all.Should().NotContainKey(s.Bot, "test accounts are left out by default");
        var dan = (await log.PeopleAsync(ActivityPeopleFilter.New)).People.Single(p => p.UserId == s.Dan);
        (dan.LastAt, dan.LastAction, dan.Actions).Should().Be(((DateTime?)null, (string?)null, 0));
    }

    [Fact]
    public async Task The_last_action_ignores_newer_setup_calls_and_connections_count_like_the_timeline()
    {
        var now = ParisNoon(2025, 3, 12);
        var s = await SeedAsync(now);
        var frank = $"user-live-{s.Tag}-frank";
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = frank, Email = $"frank{s.Tag}@example.org", CreatedAt = now.AddDays(-30), UpdatedAt = now });
            db.ActivityEvents.AddRange(
                Row(now.AddHours(-3), frank, "mcp", "list_documents", "Claude"),
                Row(now.AddHours(-1), frank, "mcp", "initialize", "Claude", result: null),
                Row(now.AddMinutes(-10), frank, "mcp", "initialize", "Claude", result: null),
                Row(now.AddMinutes(-9), frank, "mcp", "tools/list", "Claude", result: null),
                Row(now.AddMinutes(-9), frank, "mcp", "tools/list", "ChatGPT", result: null),
                Row(now.AddMinutes(-8).AddSeconds(-30), frank, "mcp", "prompts/list", "Claude", result: null),
                Row(now.AddDays(-2), frank, "history", "mcp tools/list", result: null));
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope, now);

        var person = (await log.PeopleAsync()).People.Single(p => p.UserId == frank);
        (person.LastAction, person.LastActionAt).Should().Be(("list_documents", (DateTime?)now.AddHours(-3)), "a newer setup call is not an action");
        (person.LastConnectedAt, person.LastConnectedApp).Should().Be((now.AddMinutes(-8).AddSeconds(-30), "Claude"));
        person.Actions.Should().Be(1);
        // Claude an hour ago, Claude 10 minutes ago (three calls), ChatGPT, the copied one: four connections, as on the timeline.
        person.Connections.Should().Be(4);
        (await log.TimelineAsync(frank)).Connections.Should().HaveCount(person.Connections);
        (await log.PeopleAsync(ActivityPeopleFilter.Connected)).People.Select(p => p.UserId).First().Should().Be(frank, "the newest row of either kind sorts first");
    }

    [Fact]
    public async Task The_feed_can_show_today_only()
    {
        var now = ParisNoon(2024, 10, 12);
        var s = await SeedAsync(now);
        using var scope = fx.Factory.Services.CreateScope();
        var log = Log(scope, now);

        var rows = await log.FeedAsync(new ActivityLogFilter(User: s.Alice, Since: log.Window().Today));
        rows.Select(r => r.Action).Should().Equal("add_block");
        (await log.FeedAsync(new ActivityLogFilter(User: s.Alice))).Should().HaveCount(2);
        (await log.ConnectionsAsync(new ActivityLogFilter(User: s.Alice, Since: log.Window().Today)))
            .Should().ContainSingle().Which.Title.Should().Be("Connected from Claude");
    }

    [Fact]
    public async Task The_pages_show_the_cards_the_list_and_its_sort_links()
    {
        var client = fx.Client(AdminFixture.Token(AdminFixture.AdminEmail));

        var page = await client.GetStringAsync("/activity-log");
        foreach (var card in new[] { "today", "connected", "active", "new", "actions-today" })
            page.Should().MatchRegex($"<a class=\"tile\" href=\"[^\"]+\" data-testid=\"admin-activitylog-card\" data-card=\"{card}\"");
        page.Should().Contain("href=\"activity-log/people?filter=today\"").And.Contain("href=\"activity-log?when=today#feed\"");
        (await client.GetStringAsync("/activity-log?test=1")).Should().Contain("href=\"activity-log/people?filter=connected&amp;test=1\"");

        var people = await client.GetStringAsync("/activity-log/people?filter=today&sort=joined");
        people.Should().Contain("People active today");
        people.Should().MatchRegex("class=\"pill on\" href=\"activity-log/people\\?filter=today&amp;sort=joined\" aria-current=\"true\" data-testid=\"admin-activitypeople-sort-joined\"");
        people.Should().Contain("data-testid=\"admin-activitypeople-sort-recent\"").And.Contain("data-testid=\"admin-activitypeople-sort-actions\"");

        MainLayout.PageName("activity-log/people?filter=new").Should().Be("People");
        MainLayout.PageName("activity-log/user-live-1").Should().Be("Activity log");
    }
}
