using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Services;

/// <summary>
/// Connector operations bought in packs (the owner, 14 Nov 2026): €5 for 300 operations (3000 credits since 9 Dec 2026),
/// never expiring, the quantity chosen at checkout, and a bonus for bigger buys: 375 (3750) each from 4 packs, 450 (4500)
/// each from 10. A pack pays for the
/// heavy work through the connector (a check, an export, an import) once a Free account's daily allowance is used;
/// reads and edits stay free. The balance is the sum of <see cref="OperationCredit"/> rows.
///
/// <para>9 Dec 2026 (the owner: "5× and 8×", "just a ×10 for points"): connector credits are counted ten to one
/// (Free 100 a month, a PDF 10), so the rows were multiplied by 10 (migration <c>CreditsTimesTen</c>) and so are the
/// pack sizes. And one pack for both: the connector also spends the Ask Lilia credit packs (<see cref="AskCreditPack"/>,
/// 250 or 600, 12 months), a credit for a credit, after these older operation packs, which are no longer offered.
/// A spend row whose note is <c>ask-packs:N</c> took N credits from them; its refund gives them back.</para>
/// </summary>
public sealed class OperationPacks(LiliaDbContext db, ILogger<OperationPacks> logger, IMemoryCache? memory = null)
{
    public const int PerPack = 3000;

    /// <summary>
    /// Credits in one of the daily allowance's actions (9 Dec 2026): the daily paths (Free's actions a day and the PDF
    /// pages they meter) still count actions, so they spend ten pack credits for each.
    /// </summary>
    public const int PerDailyAction = 10;
    public const int MaxPacks = 20;

    /// <summary>The connector tools a pack pays for: a compile, a file, a parse.</summary>
    public static readonly IReadOnlySet<string> PaidTools = new HashSet<string>(StringComparer.Ordinal)
    {
        "check_document", "export_document", "import_document",
    };

    /// <summary>Operations for a purchase of <paramref name="packs"/> packs, with the bonus tiers.</summary>
    public static int OperationsFor(int packs) => packs <= 0 ? 0 : packs * (packs >= 10 ? 4500 : packs >= 4 ? 3750 : PerPack);

    /// <summary>What the packs hold: the operation packs' rows plus what is left of the Ask Lilia packs not expired.</summary>
    public async Task<int> BalanceAsync(string userId, CancellationToken ct = default) =>
        await OperationBalanceAsync(userId, ct) + await AskLeftAsync(userId, ct);

    /// <summary>The older operation packs alone (no longer offered since 9 Dec 2026), for Settings → Plan's row of them.</summary>
    public async Task<int> OperationBalanceAsync(string userId, CancellationToken ct = default) =>
        await db.OperationCredits.AsNoTracking().Where(c => c.UserId == userId).SumAsync(c => (int?)c.Delta, ct) ?? 0;

    private async Task<int> AskLeftAsync(string userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return await db.AskCreditPacks.AsNoTracking().Where(p => p.UserId == userId && p.ExpiresAt > now)
            .SumAsync(p => (int?)(p.Credits - p.Used), ct) ?? 0;
    }

    private const string AskNote = "ask-packs:";

    /// <summary>
    /// Takes up to <paramref name="count"/> credits from the Ask Lilia packs, the one that expires first first, each
    /// with one guarded update so a turn of Ask Lilia spending the same pack at once never takes it below zero. The
    /// credits taken.
    /// </summary>
    private async Task<int> TakeFromAskPacksAsync(string userId, int count, CancellationToken ct)
    {
        if (count <= 0) return 0;
        var now = DateTime.UtcNow;
        var packs = await db.AskCreditPacks.AsNoTracking().Where(p => p.UserId == userId && p.ExpiresAt > now && p.Used < p.Credits)
            .OrderBy(p => p.ExpiresAt).ThenBy(p => p.CreatedAt).Select(p => new { p.Id, Left = p.Credits - p.Used }).ToListAsync(ct);
        var taken = 0;
        foreach (var pack in packs)
        {
            var take = Math.Min(count - taken, pack.Left);
            if (take <= 0) break;
            var id = pack.Id;
            var done = await db.AskCreditPacks.Where(p => p.Id == id && p.Used + take <= p.Credits)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Used, p => p.Used + take), ct);
            if (done == 1) taken += take;
        }
        return taken;
    }

    /// <summary>Gives <paramref name="count"/> credits back to the Ask Lilia packs in the order spends take them: the one that
    /// expires first, first.</summary>
    private async Task GiveBackToAskPacksAsync(string userId, int count)
    {
        var now = DateTime.UtcNow;
        var packs = await db.AskCreditPacks.AsNoTracking().Where(p => p.UserId == userId && p.ExpiresAt > now && p.Used > 0)
            .OrderBy(p => p.ExpiresAt).ThenBy(p => p.CreatedAt).Select(p => new { p.Id, p.Used }).ToListAsync();
        foreach (var pack in packs)
        {
            if (count <= 0) break;
            var back = Math.Min(count, pack.Used);
            var id = pack.Id;
            if (await db.AskCreditPacks.Where(p => p.Id == id && p.Used >= back)
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.Used, p => p.Used - back)) == 1)
                count -= back;
        }
    }

    /// <summary>
    /// The balance for the credits counter on every connector reply (8 Dec 2026), kept in memory for a minute so a read
    /// costs no query. Every spend, refund and purchase here forgets it; a change made elsewhere (the admin) shows within
    /// the minute. Never used to decide a spend: those read the rows.
    /// </summary>
    public async Task<int> CachedBalanceAsync(string userId, CancellationToken ct = default)
    {
        if (memory is null) return await BalanceAsync(userId, ct);
        if (memory.TryGetValue(BalanceKey(userId), out int cached)) return cached;
        var balance = await BalanceAsync(userId, ct);
        memory.Set(BalanceKey(userId), balance, TimeSpan.FromMinutes(1));
        return balance;
    }

    private static string BalanceKey(string userId) => $"ops-balance:{userId}";

    private void Forget(string userId) => memory?.Remove(BalanceKey(userId));

    /// <summary>Spends one operation for <paramref name="tool"/>; the spend's id, or null when the balance is empty.</summary>
    public Task<Guid?> TrySpendAsync(string userId, string tool, CancellationToken ct = default) => TrySpendAsync(userId, tool, 1, ct);

    /// <summary>
    /// Spends exactly <paramref name="count"/> operations as one row, or nothing when the balance is short (monthly
    /// credits, 7 Dec 2026). Whole credits only: since 8 Dec 2026 the connector prices in quarter credits and keeps what a
    /// whole credit leaves over as change (<c>ConnectorAllowance</c>). The row's id, for <see cref="RefundAsync"/>; null when not spent.
    /// </summary>
    public async Task<Guid?> TrySpendAsync(string userId, string tool, int count, CancellationToken ct = default)
    {
        if (count <= 0) return null;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // One spend at a time per account, so two calls at once can't take the last operation twice.
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({"ops:" + userId}))", ct);
        var balance = await db.OperationCredits.Where(c => c.UserId == userId).SumAsync(c => (int?)c.Delta, ct) ?? 0;
        var fromOps = Math.Min(count, Math.Max(0, balance));
        var fromAsk = count - fromOps;
        if (fromAsk > 0 && await AskLeftAsync(userId, ct) < fromAsk) return null;
        if (fromAsk > 0 && await TakeFromAskPacksAsync(userId, fromAsk, ct) is var took && took < fromAsk)
        {
            await tx.RollbackAsync(ct);
            return null;
        }
        var spend = new OperationCredit
        {
            Id = Guid.NewGuid(), UserId = userId, Delta = -fromOps, Reason = "spend", Tool = tool, CreatedAt = DateTime.UtcNow,
            Note = fromAsk > 0 ? AskNote + fromAsk : null,
        };
        db.OperationCredits.Add(spend);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        Forget(userId);
        return spend.Id;
    }

    /// <summary>
    /// Spends up to <paramref name="count"/> operations at once, for pages a PDF or scan import read (10 credits a page,
    /// the owner, 20 Nov 2026), as one row; the number spent, at most the balance (PDF and scan import, 20 Nov 2026).
    /// </summary>
    public async Task<int> SpendAsync(string userId, string tool, int count, CancellationToken ct = default)
    {
        if (count <= 0) return 0;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        if (db.Database.IsNpgsql())
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({"ops:" + userId}))", ct);
        var balance = await db.OperationCredits.Where(c => c.UserId == userId).SumAsync(c => (int?)c.Delta, ct) ?? 0;
        var fromOps = Math.Min(count, Math.Max(0, balance));
        var fromAsk = await TakeFromAskPacksAsync(userId, count - fromOps, ct);
        var spent = fromOps + fromAsk;
        if (spent == 0) return 0;
        db.OperationCredits.Add(new OperationCredit
        {
            Id = Guid.NewGuid(), UserId = userId, Delta = -fromOps, Reason = "spend", Tool = tool, CreatedAt = DateTime.UtcNow,
            Note = fromAsk > 0 ? AskNote + fromAsk : null,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        Forget(userId);
        return spent;
    }

    /// <summary>Gives back a spend whose call failed (once: a spend has at most one refund).</summary>
    public async Task RefundAsync(Guid spendId)
    {
        try
        {
            var spend = await db.OperationCredits.AsNoTracking().FirstOrDefaultAsync(c => c.Id == spendId && c.Reason == "spend");
            if (spend is null) return;
            db.OperationCredits.Add(new OperationCredit
            {
                Id = Guid.NewGuid(), UserId = spend.UserId, Delta = -spend.Delta, Reason = "refund", Tool = spend.Tool,
                RefundOf = spendId, CreatedAt = DateTime.UtcNow, Note = spend.Note,
            });
            await db.SaveChangesAsync(CancellationToken.None);
            // The part taken from the Ask Lilia packs goes back to them (after the refund row, which makes it once).
            if (spend.Note is { } note && note.StartsWith(AskNote, StringComparison.Ordinal)
                && int.TryParse(note[AskNote.Length..], out var fromAsk) && fromAsk > 0)
                await GiveBackToAskPacksAsync(spend.UserId, fromAsk);
            Forget(spend.UserId);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "[Packs] Refund of {SpendId} not written (already refunded?)", spendId);
        }
    }

    /// <summary>
    /// Credits a purchase once per Checkout session: false when that session was already credited (a webhook
    /// delivered twice), true when credited now.
    /// </summary>
    public async Task<bool> GrantPurchaseAsync(string userId, int packs, string stripeSessionId, CancellationToken ct = default)
    {
        if (packs is < 1 or > MaxPacks) throw new ArgumentOutOfRangeException(nameof(packs), packs, $"1 to {MaxPacks} packs");
        if (await db.OperationCredits.AnyAsync(c => c.StripeSessionId == stripeSessionId, ct)) return false;
        db.OperationCredits.Add(new OperationCredit
        {
            Id = Guid.NewGuid(), UserId = userId, Delta = OperationsFor(packs), Reason = "purchase",
            StripeSessionId = stripeSessionId, Note = $"{packs} pack{(packs == 1 ? "" : "s")}", CreatedAt = DateTime.UtcNow,
        });
        try
        {
            await db.SaveChangesAsync(ct);
            Forget(userId);
            return true;
        }
        catch (DbUpdateException)
        {
            // The same session, credited by a webhook delivered at the same moment; anything else is a real failure.
            if (await db.OperationCredits.AsNoTracking().AnyAsync(c => c.StripeSessionId == stripeSessionId, ct)) return false;
            throw;
        }
    }
}
