using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Lilia.Api.Features.Steps.Contracts;
using Lilia.Api.Features.Steps.Services;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Api.Tests.Features.Steps;

/// <summary>
/// A person's journey on a real database (30 Nov 2026): the background writer, the whole request pipeline, the entry
/// endpoint, the retention rules (30 days, errors and milestones 90, summaries 90, and the roll-up) and erasure.
/// </summary>
public class UserStepsDatabaseTests : IntegrationTestBase
{
    public UserStepsDatabaseTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static string NewUser(string tag) => $"steps-{tag}-{Guid.NewGuid():N}"[..30];

    /// <summary>The writer runs every ~2 s: wait for the steps to arrive.</summary>
    private async Task<List<UserStep>> StepsOf(string userId, Func<List<UserStep>, bool> enough)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            await using var db = CreateDbContext();
            var steps = await db.UserSteps.AsNoTracking().Where(s => s.UserId == userId).OrderBy(s => s.Id).ToListAsync();
            if (enough(steps) || DateTime.UtcNow > until) return steps;
            await Task.Delay(250);
        }
    }

    [Fact]
    public async Task A_document_created_from_the_web_is_a_step_with_its_template_session_and_timing()
    {
        var user = NewUser("web");
        await SeedUserAsync(user);
        var client = CreateClientAs(user);
        client.DefaultRequestHeaders.Add(StepSession.WebHeader, "tab-abcdef123456");

        var res = await client.PostAsJsonAsync("/api/documents?title=Private+thesis", new { title = "Private thesis" });
        res.IsSuccessStatusCode.Should().BeTrue();

        var steps = await StepsOf(user, s => s.Any(x => x.Kind == StepKinds.DocumentCreate));
        steps.Should().Contain(s => s.Kind == StepKinds.SessionStart && s.SessionId == "tab-abcdef123456" && s.Source == StepSources.Web);
        var create = steps.Single(s => s.Kind == StepKinds.DocumentCreate);
        create.Route.Should().Be("/api/documents");
        create.Status.Should().BeInRange(200, 201);
        create.DurationMs.Should().NotBeNull();
        create.SessionId.Should().Be("tab-abcdef123456");
        steps.Should().NotContain(s => (s.Route ?? "").Contains("thesis", StringComparison.OrdinalIgnoreCase)
            || (s.Detail ?? "").Contains("thesis", StringComparison.OrdinalIgnoreCase), "never the title or the query");
    }

    [Fact]
    public async Task The_entry_point_is_validated_and_recorded_once()
    {
        var user = NewUser("entry");
        await SeedUserAsync(user);
        var client = CreateClientAs(user);

        (await client.PostAsJsonAsync("/api/me/steps/entry", new { path = "https://evil.example/x" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var ok = await client.PostAsJsonAsync("/api/me/steps/entry",
            new { path = "/new?example=ieee-paper&email=ada@example.org", utmSource = "newsletter", @ref = "chatgpt", referrerHost = "www.chatgpt.com" });
        ok.StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await client.PostAsJsonAsync("/api/me/steps/entry", new { path = "/connect" })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var steps = await StepsOf(user, s => s.Any(x => x.Kind == StepKinds.Entry));
        await Task.Delay(2500);   // a second one would have arrived by now
        steps = await StepsOf(user, _ => true);
        var entry = steps.Where(s => s.Kind == StepKinds.Entry).Should().ContainSingle().Subject;
        entry.Route.Should().Be("/new?example=ieee-paper");
        entry.Detail.Should().Be("utm=newsletter; ref=chatgpt; from=chatgpt.com");
        string.Join("|", steps.Select(s => s.Route + s.Detail)).Should().NotContain("ada@");
    }

    [Fact]
    public async Task The_writer_skips_a_first_only_step_the_person_already_has()
    {
        var user = NewUser("first");
        await using var db = CreateDbContext();
        UserStepQueue.QueuedStep Connected() => new(new UserStep
        {
            UserId = user, At = DateTime.UtcNow, Kind = StepKinds.ConnectorConnected, Source = StepSources.Connector, Detail = "Claude (abc)",
        }, true);

        (await UserStepWriter.WriteAsync(db, [Connected()], default)).Should().Be(1);
        (await UserStepWriter.WriteAsync(db, [Connected()], default)).Should().Be(0);
        (await db.UserSteps.CountAsync(s => s.UserId == user)).Should().Be(1);
    }

    [Fact]
    public async Task Retention_rolls_up_then_keeps_30_days_errors_and_milestones_90_and_summaries_90()
    {
        var user = NewUser("ret");
        var now = new DateTime(2027, 3, 15, 4, 0, 0, DateTimeKind.Utc);
        UserStep Step(int daysAgo, string kind, int? status = null, int ms = 10) => new()
        {
            UserId = user, At = now.Date.AddDays(-daysAgo).AddHours(9), Kind = kind, Source = StepSources.Web, Status = status, DurationMs = ms,
        };
        await using (var db = CreateDbContext())
        {
            // Older than any other test's steps, so the roll-up's window starts here.
            db.UserSteps.AddRange(
                Step(31, StepKinds.EditorEdit), Step(31, StepKinds.EditorEdit), Step(31, StepKinds.Error, 500),
                Step(29, StepKinds.DocumentOpen),
                Step(40, StepKinds.AccountCreated), Step(95, StepKinds.Error, 500), Step(95, StepKinds.EmailConfirmed));
            db.UserStepDays.Add(new UserStepDay { UserId = user, Day = DateOnly.FromDateTime(now.AddDays(-91)), Kind = StepKinds.EditorEdit, Count = 3 });
            await db.SaveChangesAsync();
        }

        await using (var db = CreateDbContext())
        {
            var result = await StepRetention.RunAsync(db, now);
            result.TableBytes.Should().BeGreaterThan(0);
        }

        await using var check = CreateDbContext();
        var left = (await check.UserSteps.Where(s => s.UserId == user).ToListAsync()).Select(s => new { s.Kind, Days = (now.Date - s.At.ToUniversalTime().Date).Days }).ToList();
        left.Should().BeEquivalentTo(new[]
        {
            new { Kind = StepKinds.Error, Days = 31 },
            new { Kind = StepKinds.DocumentOpen, Days = 29 },
            new { Kind = StepKinds.AccountCreated, Days = 40 },
        }, "ordinary steps past 30 days go, errors and milestones stay 90, and nothing past 90");
        var days = await check.UserStepDays.Where(d => d.UserId == user).ToListAsync();
        days.Should().NotContain(d => d.Day == DateOnly.FromDateTime(now.AddDays(-91)), "summaries past 90 days go");
        var day31 = DateOnly.FromDateTime(now.AddDays(-31));
        days.Single(d => d.Day == day31 && d.Kind == StepKinds.EditorEdit).Should().BeEquivalentTo(new { Count = 2, Errors = 0, TotalMs = 20L });
        days.Single(d => d.Day == day31 && d.Kind == StepKinds.Error).Errors.Should().Be(1);
        days.Single(d => d.Day == DateOnly.FromDateTime(now.AddDays(-29)) && d.Kind == StepKinds.DocumentOpen).Count.Should().Be(1);

        // Run again: the same numbers, nothing doubled.
        await using (var db = CreateDbContext()) await StepRetention.RunAsync(db, now);
        await using var again = CreateDbContext();
        (await again.UserStepDays.SingleAsync(d => d.UserId == user && d.Day == day31 && d.Kind == StepKinds.EditorEdit)).Count.Should().Be(2);
    }

    [Fact]
    public async Task Erasing_an_account_deletes_its_steps_and_summaries()
    {
        var user = NewUser("erase");
        await SeedUserAsync(user);
        await using (var db = CreateDbContext())
        {
            db.UserSteps.Add(new UserStep { UserId = user, At = DateTime.UtcNow, Kind = StepKinds.SessionStart, Source = StepSources.Web });
            db.UserStepDays.Add(new UserStepDay { UserId = user, Day = DateOnly.FromDateTime(DateTime.UtcNow), Kind = StepKinds.SessionStart, Count = 1 });
            var u = await db.Users.FirstAsync(x => x.Id == user);
            u.DeletionRequestedAt = DateTime.UtcNow.AddDays(-31);
            await db.SaveChangesAsync();
        }
        using (var scope = Fixture.Factory.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<AccountDeletionService>().EraseDueAsync(DateTime.UtcNow);

        await using var check = CreateDbContext();
        (await check.UserSteps.CountAsync(s => s.UserId == user)).Should().Be(0);
        (await check.UserStepDays.CountAsync(d => d.UserId == user)).Should().Be(0);
    }
}
