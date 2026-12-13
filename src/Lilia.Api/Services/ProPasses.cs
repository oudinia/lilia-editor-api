using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Lilia.Api.Services;

// =====================================================================
//  Pro for 12 months, one payment, no automatic renewal (the owner, 12 Dec 2026).
//
//  - €89, the "Thesis" offer, in place of the yearly subscription; Pro monthly stays a subscription.
//  - A first-year promotion at €49: only inside a promotion window an admin sets (none by default), to the window's
//    first 100 buyers, and only to an account that never held a pass. Its year has 400 Ask Lilia credits a month
//    (UserPlan.AiCreditsPerMonth) where Pro has 500; everything else is Pro.
//  - The months live on the account's UserPlan: Pro, active, EndsAt 12 months on (from the end of the months already
//    held, when bought again before they end). At EndsAt the entitlement checks treat the row as ended and the
//    account is on Free again, its documents kept; PassExpiryBackgroundService marks it cancelled within the hour.
//  - The 100 seats are counted under a row lock on the window: a seat is held from the Checkout's opening
//    (reserved, until the Checkout expires) and kept once paid, so two buyers at the same moment can't both take
//    the last one.
//
//  Stripe isn't called here: BillingService opens the Checkout and hands the paid session to GrantAsync.
// =====================================================================

/// <summary>What the pass costs this account now, and what it already holds.</summary>
public sealed record ProPassQuote(
    bool OnSale,
    int Months,
    string Currency,
    long RegularCents,
    /// <summary>What this account would pay now: the promotion's price when it qualifies, else the regular one.</summary>
    long PriceCents,
    ProPassPromotionQuote? Promotion,
    /// <summary>The end of the Pro months this account holds from passes; null without any.</summary>
    DateTime? CurrentEndsAt,
    /// <summary>"subscription" when an automatically renewing plan is active: cancel it first. Null: may buy.</summary>
    string? BlockedBy);

/// <summary>An open promotion window, as the app shows it: its price, and the day it ends.</summary>
public sealed record ProPassPromotionQuote(string Name, long PriceCents, DateTime EndsAt, DateOnly LastDay);

/// <summary>
/// A pass just granted by the webhook: whose, the terms it got, and the months it now runs to.
/// <see cref="ReplacedSubscription"/>: a renewing Stripe subscription that was running when the pass was paid (a race
/// the checkout's refusal can't close); the caller cancels it at Stripe.
/// </summary>
public sealed record ProPassGrant(string UserId, string Offer, DateTime StartsAt, DateTime EndsAt, string? ReplacedSubscription = null);

public sealed class ProPasses(LiliaDbContext db, IOptions<StripeOptions> stripe, ILogger<ProPasses> logger)
{
    private ProPassOptions Options => stripe.Value.ProPass;

    /// <summary>How long a seat stays held after its Checkout opens: Stripe's Checkout expires at 31 minutes.</summary>
    public static readonly TimeSpan CheckoutLifetime = TimeSpan.FromMinutes(31);
    public static readonly TimeSpan SeatHold = TimeSpan.FromMinutes(40);
    /// <summary>How long a reservation whose Checkout Stripe is still opening blocks a second one.</summary>
    public static readonly TimeSpan PendingCheckout = TimeSpan.FromMinutes(1);

    /// <summary>The window open at <paramref name="now"/>; the one that started first when two overlap.</summary>
    public Task<Promotion?> OpenWindowAsync(DateTime now, CancellationToken ct = default) =>
        db.Promotions.AsNoTracking().Where(p => p.StartsAt <= now && now < p.EndsAt)
            .OrderBy(p => p.StartsAt).ThenBy(p => p.CreatedAt).FirstOrDefaultAsync(ct);

    /// <summary>A window's seats taken: paid, and reserved while their Checkout can still be paid.</summary>
    public Task<int> SeatsTakenAsync(Guid promotionId, DateTime now, CancellationToken ct = default) =>
        db.ProPasses.AsNoTracking().CountAsync(p => p.PromotionId == promotionId
            && (p.Status == ProPass.Paid || (p.Status == ProPass.Reserved && p.ReservedUntil > now)), ct);

    /// <summary>The promotion is the first year's: an account that ever paid for a pass pays the regular price.</summary>
    private Task<bool> HadPassAsync(string userId, CancellationToken ct) =>
        db.ProPasses.AsNoTracking().AnyAsync(p => p.UserId == userId && p.Status == ProPass.Paid, ct);

    /// <summary>
    /// The account's live plan row: active, and, for a pass, not past its end. Only a pass ends at its EndsAt here;
    /// any other row is as before (a subscription's row ends when Stripe says so).
    /// </summary>
    private Task<UserPlan?> LivePlanAsync(string userId, DateTime now, bool track, CancellationToken ct)
    {
        var q = db.UserPlans.Include(p => p.Plan).Where(p => p.UserId == userId && p.Status == "active"
            && (p.EndsAt == null || p.EndsAt > now || p.ExternalRef == null || !p.ExternalRef.StartsWith("cs_")));
        return (track ? q : q.AsNoTracking()).OrderByDescending(p => p.StartedAt).FirstOrDefaultAsync(ct);
    }

    /// <summary>A Stripe subscription row (sub_…) that renews by itself: a pass on top of it would be paid twice.</summary>
    public static bool IsSubscription(UserPlan? plan) =>
        plan?.ExternalRef?.StartsWith("sub_", StringComparison.Ordinal) == true && !plan.CancelAtPeriodEnd;

    /// <summary>
    /// Why this account can't buy a pass now (review of #822, 13 Dec 2026: a pass replaced the plan the account had):
    /// "subscription" while a monthly Pro renews by itself; "plan" while any other paid plan runs (a monthly plan set to
    /// cancel, Pro Plus, a plan an admin gave). Null: Free, or a pass (which a new pass extends).
    /// </summary>
    private static string? BlockedBy(UserPlan? live) =>
        live is null || IsPass(live) || live.Plan?.Slug == "free" ? null : IsSubscription(live) ? "subscription" : "plan";

    /// <summary>A pass row: its ExternalRef is the Checkout session that last paid for it.</summary>
    public static bool IsPass(UserPlan? plan) => plan?.ExternalRef?.StartsWith("cs_", StringComparison.Ordinal) == true;

    /// <summary>What the pass costs this account now, in <paramref name="currency"/> (euros when not given).</summary>
    public async Task<ProPassQuote> QuoteAsync(string? userId, DateTime now, CancellationToken ct = default, string? currency = null)
    {
        var o = Options;
        currency = o.CentsFor(currency, false) is null ? o.Currency.ToLowerInvariant() : currency!.ToLowerInvariant();
        var regular = o.CentsFor(currency, false)!.Value;
        var promotionPrice = o.CentsFor(currency, true)!.Value;
        var onSale = o.OnSale(stripe.Value);
        DateTime? currentEnd = null;
        string? blockedBy = null;
        var eligible = true;
        if (!string.IsNullOrEmpty(userId))
        {
            var live = await LivePlanAsync(userId, now, track: false, ct);
            if (IsPass(live)) currentEnd = live!.EndsAt;
            blockedBy = BlockedBy(live);
            eligible = !await HadPassAsync(userId, ct);
        }
        ProPassPromotionQuote? promo = null;
        if (onSale && o.PromotionOnSale(stripe.Value) && eligible && await OpenWindowAsync(now, ct) is { } window
            && await SeatsTakenAsync(window.Id, now, ct) < window.Seats)
            promo = new ProPassPromotionQuote(window.Name, promotionPrice, window.EndsAt, LastDayOf(window));
        return new ProPassQuote(onSale, o.Months, currency, regular, promo?.PriceCents ?? regular, promo,
            currentEnd, blockedBy);
    }

    /// <summary>The window's last day: the day before its (exclusive) end, as the app writes "until 6 January".</summary>
    public static DateOnly LastDayOf(Promotion window) => DateOnly.FromDateTime(window.EndsAt.AddTicks(-1));

    /// <summary>
    /// The account's reserved pass whose Checkout may still be open (review of #822: a second click opened a second
    /// Checkout while the first stayed payable, and both were paid at the promotion price). The caller asks Stripe
    /// whether it is open and, if so, sends the buyer back to it instead of opening another.
    /// </summary>
    public Task<ProPass?> OpenReservationAsync(string userId, DateTime now, CancellationToken ct = default) =>
        db.ProPasses.AsNoTracking().Where(p => p.UserId == userId && p.Status == ProPass.Reserved && p.StripeSessionId != null && p.ReservedUntil > now)
            .OrderByDescending(p => p.CreatedAt).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Opens a pass for this account's Checkout: a promotion seat when a window is open, a seat is left and the
    /// account never held a pass, else the regular price. The seat count and the new row are one transaction under
    /// a lock on the window's row, so the window never sells more than its seats. The account's earlier unpaid
    /// Checkouts give their seats back first (clicking twice holds one seat, not two).
    /// </summary>
    public async Task<ProPass> ReserveAsync(string userId, DateTime now, CancellationToken ct = default, string? closedSessionId = null)
    {
        var o = Options;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // One reservation at a time per account (review of #822, round 3): two clicks wait for each other here.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM users WHERE id = {userId} FOR UPDATE", ct);
        // Another Checkout of this account is being opened (no session noted yet, under a minute old), or is noted and
        // may still be open (not the one Stripe just said is closed): refused, and the page asks again in a moment.
        var recent = now - PendingCheckout;
        if (await db.ProPasses.AnyAsync(p => p.UserId == userId && p.Status == ProPass.Reserved
                && ((p.StripeSessionId == null && p.CreatedAt > recent)
                    || (p.StripeSessionId != null && p.StripeSessionId != closedSessionId && p.ReservedUntil > now)), ct))
            throw new BillingConflictException("PASS_CHECKOUT_PENDING", "Your payment page is being opened. Try again in a moment.");
        // The rest can't be paid any more: their seats come back.
        await db.ProPasses.Where(p => p.UserId == userId && p.Status == ProPass.Reserved)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProPass.Released), ct);

        var row = new ProPass { Id = Guid.NewGuid(), UserId = userId, Offer = ProPass.Regular, Status = ProPass.Reserved,
            ReservedUntil = now + SeatHold, CreatedAt = now };
        if (o.PromotionOnSale(stripe.Value) && await OpenWindowAsync(now, ct) is { } window && !await HadPassAsync(userId, ct))
        {
            // The lock: a second buyer's count waits here until this transaction ends, then sees this seat.
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM promotions WHERE id = {window.Id} FOR UPDATE", ct);
            if (await SeatsTakenAsync(window.Id, now, ct) < window.Seats)
            {
                row.Offer = ProPass.PromotionOffer;
                row.PromotionId = window.Id;
            }
        }
        db.ProPasses.Add(row);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return row;
    }

    /// <summary>
    /// Notes the Checkout opened for a reserved pass, which the webhook finds it by. False when the reservation was
    /// released meanwhile (review of #822, round 3): the caller expires that Checkout at Stripe.
    /// </summary>
    public async Task<bool> AttachSessionAsync(Guid passId, string sessionId, CancellationToken ct = default) =>
        await db.ProPasses.Where(p => p.Id == passId && p.Status == ProPass.Reserved)
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.StripeSessionId, sessionId), ct) == 1;

    /// <summary>Gives a reserved pass's seat back: its Checkout couldn't open, or expired unpaid.</summary>
    public async Task ReleaseAsync(Guid? passId, string? sessionId, CancellationToken ct = default) =>
        await db.ProPasses.Where(p => p.Status == ProPass.Reserved
                && ((passId != null && p.Id == passId) || (sessionId != null && p.StripeSessionId == sessionId)))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, ProPass.Released), ct);

    /// <summary>
    /// A Checkout completed but not yet paid (a bank debit): its seat stays held until the payment settles or fails.
    /// </summary>
    public async Task HoldAsync(Guid? passId, string sessionId, DateTime until, CancellationToken ct = default) =>
        await db.ProPasses.Where(p => p.Status == ProPass.Reserved && ((passId != null && p.Id == passId) || p.StripeSessionId == sessionId))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.ReservedUntil, until), ct);

    /// <summary>
    /// Grants a paid pass: Pro until 12 months on, from the end of the months already held when bought before they
    /// end. Once per Checkout session, under a lock on the pass's row, so the two events Stripe sends for one payment
    /// (completed, then async_payment_succeeded) grant once. Null when this session was already granted. A promotion
    /// pass also sets the year's Ask Lilia credits (400). A paid promotion pass keeps its seat even if its hold had
    /// lapsed: the buyer paid the promotion price.
    /// </summary>
    public async Task<ProPassGrant?> GrantAsync(string userId, string sessionId, Guid? passId, long? amountPaid, string? currency,
        DateTime now, CancellationToken ct = default)
    {
        var o = Options;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // The account first (review of #822: two payments at the same moment both read the same end and gave 12 months,
        // not 24): one grant at a time per account, whatever its plan rows.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM users WHERE id = {userId} FOR UPDATE", ct);
        // Locked, not composed over (EF would wrap the FOR UPDATE in a subquery): the session's row first.
        var found = await db.ProPasses
            .FromSqlInterpolated($"SELECT * FROM pro_passes WHERE stripe_session_id = {sessionId} OR id = {passId ?? Guid.Empty} FOR UPDATE")
            .ToListAsync(ct);
        var pass = found.OrderBy(p => p.StripeSessionId == sessionId ? 0 : 1).FirstOrDefault();
        if (pass is { Status: ProPass.Paid }) return null;
        if (pass is not null && pass.UserId != userId)
            throw new BillingException($"Pro pass checkout {sessionId}: the pass belongs to another account.");
        if (pass is null)
        {
            // A paid session without its row (its reservation failed to note the session): the regular pass.
            pass = new ProPass { Id = Guid.NewGuid(), UserId = userId, Offer = ProPass.Regular, CreatedAt = now };
            db.ProPasses.Add(pass);
        }

        // The promotion's terms only for a seat still held, in an account that holds no other paid pass, while the window
        // has a seat for it (review of #822). Anything else that was sold at the promotion price (a Checkout released by
        // a second click and paid anyway, a second promotion pass) is granted at the regular terms, and logged as an
        // error for the admins: the buyer paid the promotion price for a regular pass.
        var promotionTerms = false;
        if (pass.Offer == ProPass.PromotionOffer && pass.PromotionId is { } windowId)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT 1 FROM promotions WHERE id = {windowId} FOR UPDATE", ct);
            var seats = await db.Promotions.Where(p => p.Id == windowId).Select(p => (int?)p.Seats).FirstOrDefaultAsync(ct) ?? 0;
            var paidSeats = await db.ProPasses.CountAsync(p => p.PromotionId == windowId && p.Status == ProPass.Paid && p.Id != pass.Id, ct);
            var otherPass = await db.ProPasses.AnyAsync(p => p.UserId == userId && p.Status == ProPass.Paid && p.Id != pass.Id, ct);
            promotionTerms = pass.Status == ProPass.Reserved && !otherPass && paidSeats < seats;
            if (!promotionTerms)
            {
                logger.LogError("Pro pass {SessionId}: sold at the promotion price to {UserId} but granted at the regular terms ({Why}); " +
                    "consider refunding the difference or the payment", sessionId, userId,
                    pass.Status != ProPass.Reserved ? "its Checkout had been released" : otherPass ? "the account already holds a paid pass" : "the window's seats are all paid");
                pass.Offer = ProPass.Regular;
                pass.PromotionId = null;
            }
        }

        var pro = await db.Plans.FirstOrDefaultAsync(p => p.Slug == "pro", ct)
            ?? throw new BillingException("The Pro plan is missing.");
        var live = await LivePlanAsync(userId, now, track: true, ct);
        var extending = live is not null && live.PlanId == pro.Id && IsPass(live) && live.EndsAt > now;
        var start = extending ? live!.EndsAt!.Value : now;
        var end = start.AddMonths(Math.Max(1, o.Months));

        UserPlan row;
        string? replacedSubscription = null;
        if (extending)
        {
            row = live!;
        }
        else
        {
            // The checkout refuses a pass while another paid plan runs; reaching here with one is a race (a Checkout opened
            // before that plan started). The pass is paid, so it is granted; a renewing subscription is handed back to
            // be cancelled at Stripe, and anything else replaced is logged for the admins.
            if (IsSubscription(live))
            {
                replacedSubscription = live!.ExternalRef;
                logger.LogError("Pro pass {SessionId}: paid while subscription {Sub} renews for {UserId}; the pass replaces it and the subscription is cancelled at Stripe",
                    sessionId, live.ExternalRef, userId);
            }
            else if (live is not null && !IsPass(live) && live.Plan?.Slug != "free")
                logger.LogError("Pro pass {SessionId}: paid while plan {Plan} ({Ref}) runs for {UserId}; the pass replaces it",
                    sessionId, live.Plan?.Slug, live.ExternalRef, userId);
            // Whatever plan row is still marked active (a plan past its end included) ends now: one active row per account.
            var stale = await db.UserPlans.Where(p => p.UserId == userId && p.Status == "active").ToListAsync(ct);
            foreach (var s in stale)
            {
                s.Status = "cancelled";
                if (s.EndsAt is null || s.EndsAt > now) s.EndsAt = now;
                s.CancelAtPeriodEnd = false;
                s.UpdatedAt = now;
            }
            if (stale.Count > 0) await db.SaveChangesAsync(ct);
            row = new UserPlan { Id = Guid.NewGuid(), UserId = userId, PlanId = pro.Id, Status = "active", StartedAt = now, CreatedAt = now };
            db.UserPlans.Add(row);
        }
        row.EndsAt = end;
        row.CurrentPeriodStart = extending ? row.CurrentPeriodStart ?? row.StartedAt : now;
        row.CurrentPeriodEnd = end;
        row.CancelAtPeriodEnd = false;
        row.ExternalRef = sessionId;
        row.UpdatedAt = now;
        if (promotionTerms && pass.PromotionId is { } promotionId)
        {
            var credits = await db.Promotions.Where(p => p.Id == promotionId).Select(p => (int?)p.AiCreditsPerMonth).FirstOrDefaultAsync(ct);
            row.AiCreditsPerMonth = credits ?? 400;
            row.AiCreditsUntil = end;
        }
        else if (!extending)
        {
            row.AiCreditsPerMonth = null;
            row.AiCreditsUntil = null;
        }
        // Extending a promotion year at the regular price keeps the promotion's credits until that year ends, then Pro's.

        pass.Status = ProPass.Paid;
        pass.StripeSessionId = sessionId;
        pass.PaidAt = now;
        pass.StartsAt = start;
        pass.EndsAt = end;
        pass.AmountPaid = amountPaid is > 0 ? amountPaid : null;
        pass.Currency = currency?.Trim() is { Length: 3 } code ? code.ToLowerInvariant() : null;
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new ProPassGrant(userId, pass.Offer, start, end, replacedSubscription);
    }

    /// <summary>Marks the passes past their end cancelled, so every reader of "active" plans sees them ended.</summary>
    public async Task<int> EndExpiredAsync(DateTime now, CancellationToken ct = default) =>
        await db.UserPlans.Where(p => p.Status == "active" && p.EndsAt != null && p.EndsAt <= now
                && p.ExternalRef != null && p.ExternalRef.StartsWith("cs_"))
            .ExecuteUpdateAsync(s => s.SetProperty(p => p.Status, "cancelled").SetProperty(p => p.UpdatedAt, now), ct);
}

/// <summary>
/// Ends the 12-month passes past their end every hour (12 Dec 2026). The entitlement checks already treat them as
/// ended at the minute; this makes the admin console's counts and every other reader of "active" agree.
/// </summary>
public sealed class PassExpiryBackgroundService(IServiceScopeFactory scopes, ILogger<PassExpiryBackgroundService> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var ended = await scope.ServiceProvider.GetRequiredService<ProPasses>().EndExpiredAsync(DateTime.UtcNow, stoppingToken);
                if (ended > 0) logger.LogInformation("[ProPass] {Count} pass(es) reached their end: back on Free", ended);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "[ProPass] Ending expired passes failed");
            }
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { break; }
        }
    }
}
