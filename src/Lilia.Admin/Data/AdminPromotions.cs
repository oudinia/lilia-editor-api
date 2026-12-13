using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>A promotion window as the console lists it, with its seats taken (paid, and held by an open Checkout).</summary>
public sealed record PromotionRow(Guid Id, string Name, DateOnly FirstDay, DateOnly LastDay, DateTime StartsAt, DateTime EndsAt,
    int Seats, int AiCreditsPerMonth, int Paid, int Held, string State);

/// <summary>
/// The promotion windows of the 12-month Pro pass (the owner, 12 Dec 2026: €49 for the first year, to a window's first
/// buyers, at 400 Ask Lilia credits a month). Set here, never by a deploy: the API reads the windows at each price
/// shown and each Checkout. None exists by default; the owner starts the first once the accessibility work is live.
/// A window runs from its first day 00:00 UTC through its last day (to the next day 00:00 UTC). Windows can't overlap.
/// Every change needs a reason and is written to admin_actions with the operator's email.
/// </summary>
public sealed class AdminPromotions(IDbContextFactory<LiliaDbContext> factory, AdminActions actions, TimeProvider clock)
{
    public const int MaxSeats = 10_000;
    public const int MaxCredits = 10_000;
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private static DateTime Midnight(DateOnly day) => day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

    public async Task<IReadOnlyList<PromotionRow>> ListAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = Now;
        var windows = await db.Promotions.OrderByDescending(p => p.StartsAt).ToListAsync(ct);
        var counts = await db.ProPasses.Where(p => p.PromotionId != null)
            .GroupBy(p => p.PromotionId!.Value)
            .Select(g => new
            {
                Id = g.Key,
                Paid = g.Count(p => p.Status == ProPass.Paid),
                Held = g.Count(p => p.Status == ProPass.Reserved && p.ReservedUntil > now),
            })
            .ToDictionaryAsync(x => x.Id, ct);
        return windows.Select(w =>
        {
            var c = counts.GetValueOrDefault(w.Id);
            var state = now < w.StartsAt ? "upcoming" : now < w.EndsAt ? "open" : "ended";
            return new PromotionRow(w.Id, w.Name, DateOnly.FromDateTime(w.StartsAt), DateOnly.FromDateTime(w.EndsAt.AddTicks(-1)),
                w.StartsAt, w.EndsAt, w.Seats, w.AiCreditsPerMonth, c?.Paid ?? 0, c?.Held ?? 0, state);
        }).ToList();
    }

    /// <summary>Adds a window (<paramref name="id"/> null) or changes one: its name, days, seats and credits.</summary>
    public async Task<ActionResult> SaveAsync(string admin, Guid? id, string? name, DateOnly firstDay, DateOnly lastDay, int seats,
        int aiCreditsPerMonth, string? reason, CancellationToken ct = default)
    {
        if (CheckReason(reason) is { } bad) return new(false, bad);
        name = name?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 100) return new(false, "Name the window (100 characters at most).");
        if (lastDay < firstDay) return new(false, "The last day comes on or after the first day.");
        if (seats is < 0 or > MaxSeats) return new(false, $"Seats: 0 to {MaxSeats}.");
        if (aiCreditsPerMonth is < 0 or > MaxCredits) return new(false, $"Ask Lilia credits a month: 0 to {MaxCredits}.");
        var (starts, ends) = (Midnight(firstDay), Midnight(lastDay.AddDays(1)));

        await using var db = await factory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // One save at a time (review of #822: two saves at the same moment could both pass the overlap check). The lock
        // lets the API keep reading the windows; it ends with the transaction.
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE promotions IN SHARE ROW EXCLUSIVE MODE", ct);
        // Only what is still to come can overlap: a window ended now ("End now") leaves the rest of its day free, so a new
        // window may start that same day.
        var now = Now;
        var from = starts > now ? starts : now;
        if (from < ends && await db.Promotions.AnyAsync(p => p.Id != id && p.StartsAt < ends && from < p.EndsAt, ct))
            return new(false, "This window overlaps another one: change or end that one first.");
        Promotion? row;
        if (id is { } existing)
        {
            row = await db.Promotions.AsTracking().FirstOrDefaultAsync(p => p.Id == existing, ct);
            if (row is null) return new(false, "No such window.");
            var paid = await db.ProPasses.CountAsync(p => p.PromotionId == existing && p.Status == ProPass.Paid, ct);
            if (seats < paid) return new(false, $"{paid} passes are already paid in this window: seats can't go below that.");
        }
        else
        {
            row = new Promotion { Id = Guid.NewGuid(), CreatedAt = Now };
            db.Promotions.Add(row);
        }
        var before = id is null ? null : new { row.Name, row.StartsAt, row.EndsAt, row.Seats, row.AiCreditsPerMonth };
        row.Name = name;
        row.StartsAt = starts;
        row.EndsAt = ends;
        row.Seats = seats;
        row.AiCreditsPerMonth = aiCreditsPerMonth;
        row.UpdatedAt = Now;
        actions.Log(db, admin, id is null ? "promotion_add" : "promotion_change", null, reason!, new
        {
            promotion = row.Id, before,
            after = new { row.Name, row.StartsAt, row.EndsAt, row.Seats, row.AiCreditsPerMonth },
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(true, id is null ? $"Window \"{name}\" added: {firstDay:d MMM yyyy} to {lastDay:d MMM yyyy}." : $"Window \"{name}\" saved.");
    }

    /// <summary>Closes an open window now (or takes an upcoming one off): the regular price shows from the next request.</summary>
    public async Task<ActionResult> EndNowAsync(string admin, Guid id, string? reason, CancellationToken ct = default)
    {
        if (CheckReason(reason) is { } bad) return new(false, bad);
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = await db.Promotions.AsTracking().FirstOrDefaultAsync(p => p.Id == id, ct);
        if (row is null) return new(false, "No such window.");
        var now = Now;
        if (row.EndsAt <= now) return new(false, "This window has already ended.");
        var hasPasses = await db.ProPasses.AnyAsync(p => p.PromotionId == id, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (row.StartsAt > now && !hasPasses)
        {
            db.Promotions.Remove(row);
            actions.Log(db, admin, "promotion_remove", null, reason!, new { promotion = id, row.Name, row.StartsAt, row.EndsAt });
        }
        else
        {
            // ends_at > starts_at holds: an upcoming window with passes (none can exist) would keep a one-tick window.
            row.EndsAt = now > row.StartsAt ? now : row.StartsAt.AddTicks(1);
            row.UpdatedAt = now;
            actions.Log(db, admin, "promotion_end", null, reason!, new { promotion = id, row.Name, endedAt = row.EndsAt });
        }
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(true, $"Window \"{row.Name}\" ended.");
    }

    private static string? CheckReason(string? reason) =>
        string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 5 ? "Write a reason (5 characters or more): it is kept with the action." : null;
}
