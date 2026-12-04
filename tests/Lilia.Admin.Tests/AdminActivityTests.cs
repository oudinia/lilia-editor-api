using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The activity log (4 Dec 2026): steps newest first, in plain words, masked addresses, real accounts by default, test
/// accounts on request, "connections only" keeps arrivals, and an old step falls outside the window.
/// </summary>
[Collection("Admin")]
public class AdminActivityTests(AdminFixture fx)
{
    [Fact]
    public async Task Lists_recent_steps_newest_first_masked_with_test_accounts_apart()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTime.UtcNow;
        string real = $"user-live-{tag}-r", bot = $"user-live-{tag}-t";
        await using (var db = fx.CreateDbContext())
        {
            db.Users.Add(new User { Id = real, Email = $"reader{tag}@example.org", CreatedAt = now, UpdatedAt = now });
            db.Users.Add(new User { Id = bot, Email = $"act{tag}+x@mail.grokbot.com", CreatedAt = now, UpdatedAt = now });
            db.UserSteps.Add(new UserStep { UserId = real, At = now.AddMinutes(-3), Kind = "session.start", Source = "web" });
            db.UserSteps.Add(new UserStep { UserId = real, At = now.AddMinutes(-1), Kind = "connector.call", Source = "connector", Detail = "get_outline" });
            db.UserSteps.Add(new UserStep { UserId = real, At = now.AddDays(-3), Kind = "export", Source = "web" });
            db.UserSteps.Add(new UserStep { UserId = bot, At = now.AddMinutes(-2), Kind = "session.start", Source = "web" });
            await db.SaveChangesAsync();
        }
        using var scope = fx.Factory.Services.CreateScope();
        var activity = scope.ServiceProvider.GetRequiredService<AdminActivity>();

        var mine = (await activity.ListAsync(hours: 24)).Where(r => r.UserId == real).ToList();
        mine.Select(r => r.What).Should().Equal("App used a tool: get_outline", "Started a session");
        mine.Should().OnlyContain(r => !r.Who.Contains($"reader{tag}@") && !r.Test, "addresses are masked; a real account");
        (await activity.ListAsync(hours: 24)).Should().NotContain(r => r.UserId == bot, "test accounts are left out by default");
        (await activity.ListAsync(hours: 24, includeTest: true)).Should().Contain(r => r.UserId == bot && r.Test);
        (await activity.ListAsync(hours: 24, connectionsOnly: true)).Where(r => r.UserId == real).Select(r => r.Kind).Should().Equal("session.start");
        (await activity.ListAsync(hours: 24 * 7)).Where(r => r.UserId == real).Should().HaveCount(3, "the 3-day-old export is inside 7 days");
    }
}
