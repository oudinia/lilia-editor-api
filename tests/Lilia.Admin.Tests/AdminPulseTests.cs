using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The Pulse (10 Dec 2026): people grouped by Paris day and hour, each with their latest step in that hour, their step
/// count and the documents their steps named; the grid counts people per hour; "right now" is the last 15 minutes;
/// test accounts stay out unless asked; a document's last save shows under its owner; addresses are masked.
/// </summary>
[Collection("Admin")]
public class AdminPulseTests(AdminFixture fx)
{
    private static (DateOnly Day, int Hour) Slot(DateTime utc)
    {
        var local = Lilia.Admin.Fmt.ParisLocal(utc);
        return (DateOnly.FromDateTime(local), local.Hour);
    }

    [Fact]
    public async Task Groups_people_by_hour_with_their_latest_action_and_documents()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTime.UtcNow;
        string real = $"user-live-{tag}-r", bot = $"user-live-{tag}-t";
        Guid docA = Guid.NewGuid(), docB = Guid.NewGuid(), saved = Guid.NewGuid();
        var recent = now.AddMinutes(-2);
        var earlier = now.AddHours(-5);
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = real, Email = $"reader{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            db.Users.Add(new User { Id = bot, Email = $"act{tag}+x@mail.grokbot.com", CreatedAt = now, UpdatedAt = now });
            db.UserSteps.Add(new UserStep { UserId = real, At = recent.AddMinutes(-1), Kind = "document.open", Source = "web", DocumentId = docA });
            db.UserSteps.Add(new UserStep { UserId = real, At = recent, Kind = "editor.edit", Source = "web", DocumentId = docA });
            db.UserSteps.Add(new UserStep { UserId = real, At = earlier, Kind = "connector.call", Source = "connector", Detail = "get_outline: ok", DocumentId = docB });
            db.UserSteps.Add(new UserStep { UserId = real, At = now.AddDays(-12), Kind = "export", Source = "web" });
            db.UserSteps.Add(new UserStep { UserId = bot, At = recent, Kind = "session.start", Source = "web" });
            db.Documents.Add(new Document { Id = saved, OwnerId = real, Title = "Secret title", CreatedAt = now.AddDays(-1), UpdatedAt = now.AddMinutes(-1) });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var pulse = scope.ServiceProvider.GetRequiredService<AdminPulse>();

        var view = await pulse.LoadAsync(days: 7);

        var recentHour = view.Hours.Single(h => (h.Day, h.Hour) == Slot(recent));
        var me = recentHour.People.Single(p => p.UserId == real);
        me.LastWhat.Should().Be("Edited a document", "the latest step of that hour");
        me.Steps.Should().Be(Slot(recent.AddMinutes(-1)) == Slot(recent) ? 2 : 1);
        me.Documents.Should().Contain(docA);
        me.LastKind.Should().Be("editor.edit");
        me.Kinds.Should().NotBeNull().And.EndWith("editor.edit", "the hour's steps, oldest first, for the squares");
        me.StepList.Should().NotBeNull();
        me.StepList![^1].Should().Match<PulseStep>(x => x.Kind == "editor.edit" && x.What == "Edited a document" && x.DocumentId == docA,
            "an opened row lists the hour's steps, oldest first, newest last");
        view.DayPeople.Should().NotBeNull();
        view.DayPeople![Slot(recent).Day].Should().BeGreaterThanOrEqualTo(1, "each day says how many people came");
        me.Who.Should().NotContain($"reader{tag}@", "addresses are masked");

        var earlierHour = view.Hours.Single(h => (h.Day, h.Hour) == Slot(earlier));
        earlierHour.People.Single(p => p.UserId == real).Should().Match<PulsePerson>(p =>
            p.LastWhat == "App used a tool: get_outline: ok" && p.LastSource == "connector" && p.Documents.Contains(docB));

        view.Cells[Slot(recent)].People.Should().BeGreaterThanOrEqualTo(1);
        view.Now.Should().Contain(p => p.UserId == real && p.Documents.Contains(docA));
        view.Hours.SelectMany(h => h.People).Should().NotContain(p => p.UserId == bot, "test accounts are left out by default");
        view.Hours.SelectMany(h => h.Saved).Should().Contain(d => d.Id == saved && d.OwnerId == real, "a document's last save shows under its owner");
        view.Hours.SelectMany(h => h.People).Where(p => p.UserId == real).Should().NotContain(p => p.LastWhat == "Exported a document",
            "a 12-day-old step is outside 7 days");

        var withTest = await pulse.LoadAsync(days: 7, includeTest: true);
        withTest.Hours.SelectMany(h => h.People).Should().Contain(p => p.UserId == bot && p.Test);

        (await pulse.LoadAsync(days: 30)).Hours.SelectMany(h => h.People)
            .Should().Contain(p => p.UserId == real && p.LastWhat == "Exported a document", "30 days reaches it");
    }

    [Theory]
    [InlineData("editor.edit", "write")]
    [InlineData("document.open", "write")]
    [InlineData("export", "out")]
    [InlineData("connector.call", "ai")]
    [InlineData("connector.connected", "arrive")]
    [InlineData("ask", "ai")]
    [InlineData("error", "err")]
    [InlineData("session.start", "arrive")]
    public void A_step_kind_has_its_square_colour(string kind, string family) => PulseKinds.Family(kind).Should().Be(family);

    /// <summary>
    /// 11 Dec 2026 (the owner: "we can keep it but as a sign of being loaded in users, but not necessarily as active"):
    /// when Claude or ChatGPT only loads the connector (session start, tool and prompt lists), the person shows as loaded,
    /// not active: they stay in the hour, marked, and out of every active count.
    /// </summary>
    [Fact]
    public async Task A_connector_that_only_loaded_shows_as_loaded_not_active()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTime.UtcNow;
        string loader = $"user-live-{tag}-l", worker = $"user-live-{tag}-w";
        var at = now.AddMinutes(-3);
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = loader, Email = $"loader{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            db.Users.Add(new User { Id = worker, Email = $"worker{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            db.UserSteps.Add(new UserStep { UserId = loader, At = at.AddSeconds(-2), Kind = "session.start", Source = "connector", Detail = "Claude" });
            db.UserSteps.Add(new UserStep { UserId = loader, At = at.AddSeconds(-1), Kind = "connector.tools_listed", Source = "connector" });
            db.UserSteps.Add(new UserStep { UserId = loader, At = at, Kind = "connector.prompts_listed", Source = "connector" });
            db.UserSteps.Add(new UserStep { UserId = worker, At = at.AddSeconds(-1), Kind = "connector.tools_listed", Source = "connector" });
            db.UserSteps.Add(new UserStep { UserId = worker, At = at, Kind = "connector.call", Source = "connector", Detail = "get_outline: ok" });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var pulse = scope.ServiceProvider.GetRequiredService<AdminPulse>();
        var before = await pulse.LoadAsync(days: 1);

        var hour = before.Hours.Single(h => (h.Day, h.Hour) == Slot(at));
        hour.People.Single(p => p.UserId == loader).LoadedOnly.Should().BeTrue("only connector loads");
        hour.People.Single(p => p.UserId == worker).LoadedOnly.Should().BeFalse("a tool call is a real action");
        hour.People.Last().LoadedOnly.Should().BeTrue("loaded people come after the active ones");

        before.Now.Should().Contain(p => p.UserId == worker).And.NotContain(p => p.UserId == loader);
        before.NowLoaded.Should().NotBeNull().And.Contain(p => p.UserId == loader);
        before.Cells[Slot(at)].Names.Should().NotContain(n => n == hour.People.Single(p => p.UserId == loader).Who);
        before.Cells[Slot(at)].Loaded.Should().BeGreaterThanOrEqualTo(1);

        // Counts: adding a loader changes no active count; adding a worker would.
        await using (var db = fx.CreateDbContext())
        {
            var extra = $"user-live-{tag}-l2";
            db.Users.Add(new User { Id = extra, Email = $"loader2{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            db.UserSteps.Add(new UserStep { UserId = extra, At = at, Kind = "connector.tools_listed", Source = "connector" });
            await db.SaveChangesAsync();
        }
        var after = await pulse.LoadAsync(days: 1);
        after.Cells[Slot(at)].People.Should().Be(before.Cells[Slot(at)].People, "a load is not activity");
        after.Cells[Slot(at)].Loaded.Should().Be(before.Cells[Slot(at)].Loaded + 1);
        after.People.Should().Be(before.People);
        after.DayPeople![Slot(at).Day].Should().Be(before.DayPeople![Slot(at).Day]);
    }

    [Theory]
    [InlineData("connector.tools_listed", "connector", true)]
    [InlineData("connector.prompts_listed", "connector", true)]
    [InlineData("session.start", "connector", true)]
    [InlineData("session.start", "web", false)]
    [InlineData("connector.call", "connector", false)]
    [InlineData("connector.prompt", "connector", false)]
    [InlineData("connector.connected", "connector", false)]
    public void Only_the_connector_loads_are_load_only(string kind, string source, bool loadOnly) =>
        PulseKinds.LoadOnly(kind, source).Should().Be(loadOnly);
}
