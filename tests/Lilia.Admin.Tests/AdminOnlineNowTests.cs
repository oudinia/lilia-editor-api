using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// "Online now" on the overview (4 Dec 2026): real accounts with a step or an app action in the last 5 minutes, test
/// accounts apart; an older step doesn't count, and one person counts once however many steps they made.
/// </summary>
[Collection("Admin")]
public class AdminOnlineNowTests(AdminFixture fx)
{
    [Fact]
    public async Task Counts_recent_real_accounts_once_and_test_accounts_apart()
    {
        var tag = Guid.NewGuid().ToString("N")[..10];
        var now = DateTime.UtcNow;
        string real1 = $"user-live-{tag}-a", real2 = $"user-live-{tag}-b", old = $"user-live-{tag}-c", bot = $"user-live-{tag}-t";
        using var scope = fx.Factory.Services.CreateScope();
        var queries = scope.ServiceProvider.GetRequiredService<AdminQueries>();
        var before = await queries.OnlineNowAsync();

        await using (var db = fx.CreateDbContext())
        {
            foreach (var (id, email) in new[] { (real1, $"on{tag}a@example.org"), (real2, $"on{tag}b@example.org"), (old, $"on{tag}c@example.org"), (bot, $"on{tag}+x@mail.grokbot.com") })
                db.Users.Add(new User { Id = id, Email = email, CreatedAt = now, UpdatedAt = now });
            db.UserSteps.Add(new UserStep { UserId = real1, At = now.AddMinutes(-1), Kind = "session.start" });
            db.UserSteps.Add(new UserStep { UserId = real1, At = now.AddMinutes(-2), Kind = "document.open" });
            db.Operations.Add(new Operation { Id = Guid.NewGuid(), UserId = real2, Kind = "read", Source = "connector", CreatedAt = now.AddMinutes(-3) });
            db.UserSteps.Add(new UserStep { UserId = old, At = now.AddMinutes(-30), Kind = "session.start" });
            db.UserSteps.Add(new UserStep { UserId = bot, At = now.AddMinutes(-1), Kind = "session.start" });
            await db.SaveChangesAsync();
        }

        var after = await queries.OnlineNowAsync();
        (after.Real - before.Real).Should().Be(2, "real1 (two steps, once) and real2 (an app action); not the 30-minute-old one");
        (after.Test - before.Test).Should().Be(1, "the launch bot's account is counted apart");
    }
}
