using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// The 12-month Pro pass's promotion windows (12 Dec 2026), set from the console: added with a reason, whole UTC days,
/// never overlapping, seats never below the passes already paid, ended at once when needed; each change recorded.
/// The windows live in the shared admin database, so each test uses its own far-future years.
/// </summary>
[Collection("Admin")]
public class AdminPromotionsTests(AdminFixture fx)
{
    private const string Admin = AdminFixture.AdminEmail;
    private static AdminPromotions Promotions(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AdminPromotions>();

    [Fact]
    public async Task A_window_is_added_in_whole_UTC_days_and_recorded_with_who_and_why()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var r = await Promotions(scope).SaveAsync(Admin, null, "Christmas 2091", new DateOnly(2091, 12, 20), new DateOnly(2092, 1, 6), 100, 400,
            "the owner: the Christmas window");
        r.Ok.Should().BeTrue(r.Message);

        await using var db = fx.CreateDbContext();
        var w = await db.Promotions.AsNoTracking().SingleAsync(p => p.Name == "Christmas 2091");
        w.StartsAt.Should().Be(new DateTime(2091, 12, 20, 0, 0, 0, DateTimeKind.Utc));
        w.EndsAt.Should().Be(new DateTime(2092, 1, 7, 0, 0, 0, DateTimeKind.Utc), "the last day is included");
        (w.Seats, w.AiCreditsPerMonth).Should().Be((100, 400));
        var log = await db.AdminActions.AsNoTracking().Where(a => a.Action == "promotion_add").OrderByDescending(a => a.CreatedAt).FirstAsync();
        (log.AdminEmail, log.Reason).Should().Be((Admin, "the owner: the Christmas window"));

        var row = (await Promotions(scope).ListAsync()).Single(p => p.Id == w.Id);
        (row.FirstDay, row.LastDay, row.State).Should().Be((new DateOnly(2091, 12, 20), new DateOnly(2092, 1, 6), "upcoming"));
    }

    [Fact]
    public async Task Overlapping_windows_a_missing_reason_and_backward_days_are_refused()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var p = Promotions(scope);
        (await p.SaveAsync(Admin, null, "April 2093", new DateOnly(2093, 4, 1), new DateOnly(2093, 5, 31), 100, 400, "spring window")).Ok.Should().BeTrue();

        (await p.SaveAsync(Admin, null, "Overlap", new DateOnly(2093, 5, 31), new DateOnly(2093, 6, 10), 100, 400, "overlapping")).Ok.Should().BeFalse();
        (await p.SaveAsync(Admin, null, "No reason", new DateOnly(2093, 9, 1), new DateOnly(2093, 9, 30), 100, 400, "")).Ok.Should().BeFalse();
        (await p.SaveAsync(Admin, null, "Backward", new DateOnly(2093, 9, 30), new DateOnly(2093, 9, 1), 100, 400, "backward days")).Ok.Should().BeFalse();
        (await p.SaveAsync(Admin, null, "Adjacent", new DateOnly(2093, 6, 1), new DateOnly(2093, 6, 10), 100, 400, "the day after")).Ok
            .Should().BeTrue("a window may start the day after another ends");
    }

    [Fact]
    public async Task Seats_never_go_below_the_passes_paid_and_an_open_window_ends_at_once()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var p = Promotions(scope);
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // Today's window would overlap other tests' only if they used today; they use far-future years.
        (await p.SaveAsync(Admin, null, "Open now", today.AddDays(-1), today.AddDays(3), 100, 400, "a window open now")).Ok.Should().BeTrue();
        await using var db = fx.CreateDbContext();
        var w = await db.Promotions.AsNoTracking().SingleAsync(x => x.Name == "Open now");
        var userId = $"promo-{Guid.NewGuid():N}"[..28];
        db.Users.Add(new User { Id = userId, Email = $"{userId}@lilia.test", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow });
        db.ProPasses.Add(new ProPass { Id = Guid.NewGuid(), UserId = userId, Offer = ProPass.PromotionOffer, PromotionId = w.Id, Status = ProPass.Paid,
            StripeSessionId = "cs_test_" + Guid.NewGuid().ToString("N"), PaidAt = DateTime.UtcNow });
        db.ProPasses.Add(new ProPass { Id = Guid.NewGuid(), UserId = userId, Offer = ProPass.PromotionOffer, PromotionId = w.Id, Status = ProPass.Paid,
            StripeSessionId = "cs_test_" + Guid.NewGuid().ToString("N"), PaidAt = DateTime.UtcNow });
        await db.SaveChangesAsync();

        (await p.SaveAsync(Admin, w.Id, "Open now", today.AddDays(-1), today.AddDays(3), 1, 400, "fewer seats")).Ok.Should().BeFalse();
        var listed = (await p.ListAsync()).Single(x => x.Id == w.Id);
        (listed.State, listed.Paid).Should().Be(("open", 2));

        (await p.EndNowAsync(Admin, w.Id, "the owner: stop it")).Ok.Should().BeTrue();
        await using var after = fx.CreateDbContext();
        (await after.Promotions.AsNoTracking().SingleAsync(x => x.Id == w.Id)).EndsAt.Should().BeOnOrBefore(DateTime.UtcNow);
        (await p.ListAsync()).Single(x => x.Id == w.Id).State.Should().Be("ended");

        // Ended now, the rest of its days are free: a new window may start today (review of #822).
        (await p.SaveAsync(Admin, null, "Open again", today, today.AddDays(3), 100, 400, "a new window the same day")).Ok.Should().BeTrue();
    }

    [Fact]
    public async Task Two_saves_at_the_same_moment_never_make_overlapping_windows()
    {
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(async i =>
        {
            using var scope = fx.Factory.Services.CreateScope();
            return await Promotions(scope).SaveAsync(Admin, null, $"Race {i}", new DateOnly(2097, 9, 1), new DateOnly(2097, 9, 30), 100, 400, "september window");
        }));
        results.Count(r => r.Ok).Should().Be(1);
        await using var db = fx.CreateDbContext();
        (await db.Promotions.CountAsync(x => x.StartsAt == new DateTime(2097, 9, 1, 0, 0, 0, DateTimeKind.Utc))).Should().Be(1);
    }

    [Fact]
    public async Task An_upcoming_window_without_passes_is_taken_off_entirely()
    {
        using var scope = fx.Factory.Services.CreateScope();
        var p = Promotions(scope);
        (await p.SaveAsync(Admin, null, "Black Friday 2095", new DateOnly(2095, 11, 24), new DateOnly(2095, 11, 30), 100, 400, "black friday")).Ok.Should().BeTrue();
        await using var db = fx.CreateDbContext();
        var id = (await db.Promotions.AsNoTracking().SingleAsync(x => x.Name == "Black Friday 2095")).Id;

        (await p.EndNowAsync(Admin, id, "set by mistake")).Ok.Should().BeTrue();
        (await db.Promotions.AsNoTracking().AnyAsync(x => x.Id == id)).Should().BeFalse();
    }
}
