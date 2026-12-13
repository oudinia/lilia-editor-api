using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Stripe;
using Stripe.Checkout;
// Stripe.Checkout.Session collides with Lilia.Core.Entities.Session (auth).
using StripeCheckoutSession = Stripe.Checkout.Session;

namespace Lilia.Api.Services;

// =====================================================================
//  Centralized membership billing. The C# API owns the Stripe
//  integration end-to-end: Checkout, the customer portal, and the
//  subscription webhook. Stripe events drive the UserPlan table, which
//  EntitlementService already reads for quota / feature gating.
//
//  Design notes:
//   - One UserPlan row per user, updated in place. The "active row is
//     unique per user" partial index forbids a second active row, so we
//     never insert a duplicate — we upsert.
//   - Webhook dedup: Stripe delivers at-least-once. stripe_events has a
//     UNIQUE(stripe_event_id); a row with ProcessedAt set = already
//     handled, skip. A row without it = a prior attempt failed, retry.
//   - Stripe is the upstream source of truth; our tables mirror it.
// =====================================================================

public interface IBillingService
{
    /// <summary>Create a Stripe Checkout Session for a plan; returns the redirect URL.</summary>
    Task<string> CreateCheckoutSessionAsync(
        string userId, string planSlug, string billingInterval, CancellationToken ct = default);

    /// <summary>Create a Stripe Checkout for operation packs (1 to 20, adjustable on Stripe's page); returns the URL.</summary>
    Task<string> CreatePackCheckoutAsync(string userId, int quantity, CancellationToken ct = default);

    /// <summary>Create a Stripe Checkout for one Ask Lilia credit pack ("small" or "large"); returns the URL.</summary>
    Task<string> CreateAskPackCheckoutAsync(string userId, string pack, CancellationToken ct = default);

    /// <summary>
    /// What a credit pack's Checkout session came to, for the page Stripe returns the buyer to: the pack, what was
    /// paid, and whether its credits are added yet. Null when the session isn't this user's pack purchase.
    /// </summary>
    Task<AskPackPurchase?> GetAskPackPurchaseAsync(string userId, string sessionId, CancellationToken ct = default);

    /// <summary>
    /// Create a Stripe Checkout for Pro for 12 months, paid once (12 Dec 2026): the promotion's price when this account
    /// qualifies for a seat now, else the regular one; returns the URL.
    /// </summary>
    Task<string> CreateProPassCheckoutAsync(string userId, CancellationToken ct = default, string? currency = null);

    /// <summary>Create a Stripe billing-portal session for the user; returns the URL.</summary>
    Task<string> CreatePortalSessionAsync(string userId, CancellationToken ct = default);

    /// <summary>Verify + process a Stripe webhook payload. Idempotent.</summary>
    Task HandleWebhookAsync(string payload, string signatureHeader, CancellationToken ct = default);
}

/// <summary>
/// A credit pack purchase as the confirmation page shows it (29 Nov 2026). <see cref="Credited"/> is true once the
/// pack's row exists (the webhook wrote it); until then the pack and the amount come from Stripe's session, and are
/// null when Stripe couldn't be asked: the page then waits without them.
/// </summary>
public sealed record AskPackPurchase(string? Pack, int? Credits, long? AmountCents, string? Currency, bool Credited, DateTime? UseBy = null);

/// <summary>
/// Reads one Checkout session from Stripe. Its own service so the purchase page's tests answer in Stripe's place:
/// nothing in a test reaches Stripe.
/// </summary>
public interface IStripeSessionReader
{
    Task<StripeCheckoutSession> GetAsync(string sessionId, CancellationToken ct = default);
}

public sealed class StripeSessionReader(IOptions<StripeOptions> opts) : IStripeSessionReader
{
    public Task<StripeCheckoutSession> GetAsync(string sessionId, CancellationToken ct = default) =>
        new SessionService().GetAsync(sessionId, null, new RequestOptions { ApiKey = opts.Value.SecretKey }, ct);
}

/// <summary>
/// Opens a Checkout session at Stripe. Its own service so the pass's tests answer in Stripe's place (12 Dec 2026):
/// nothing in a test reaches Stripe.
/// </summary>
public interface IStripeCheckout
{
    Task<StripeCheckoutSession> CreateAsync(SessionCreateOptions options, RequestOptions request, CancellationToken ct = default);
    /// <summary>Expires an open Checkout at Stripe: nothing can pay it after (review of #822, round 3).</summary>
    Task ExpireAsync(string sessionId, RequestOptions request, CancellationToken ct = default);
}

public sealed class StripeCheckout : IStripeCheckout
{
    public Task<StripeCheckoutSession> CreateAsync(SessionCreateOptions options, RequestOptions request, CancellationToken ct = default) =>
        new SessionService().CreateAsync(options, request, ct);
    public Task ExpireAsync(string sessionId, RequestOptions request, CancellationToken ct = default) =>
        new SessionService().ExpireAsync(sessionId, null, request, ct);
}

/// <summary>
/// Cancels a subscription at Stripe (review of #822, 13 Dec 2026: a monthly Pro and a 12-month pass running together
/// charged for months already paid). Its own service so the tests answer in Stripe's place.
/// </summary>
public interface IStripeSubscriptions
{
    Task CancelAsync(string subscriptionId, RequestOptions request, CancellationToken ct = default);
}

public sealed class StripeSubscriptions : IStripeSubscriptions
{
    public Task CancelAsync(string subscriptionId, RequestOptions request, CancellationToken ct = default) =>
        new SubscriptionService().CancelAsync(subscriptionId, null, request, ct);
}

/// <summary>Billing can't proceed — not configured, bad request, or signature failure.</summary>
public class BillingException(string message) : Exception(message);

/// <summary>The account can't buy this now (an automatically renewing plan is active): a 409, with a code.</summary>
public class BillingConflictException(string code, string message) : BillingException(message)
{
    public string Code { get; } = code;
}

public class BillingService : IBillingService
{
    private readonly LiliaDbContext _db;
    private readonly StripeOptions _opts;
    private readonly ILogger<BillingService> _logger;
    private readonly OperationPacks _packs;
    private readonly IEmailService _email;
    private readonly IStripeSessionReader _sessions;
    private readonly IMemoryCache _cache;
    private readonly ProPasses _passes;
    private readonly IStripeCheckout _checkout;
    private readonly IStripeSubscriptions _subscriptions;

    public BillingService(LiliaDbContext db, IOptions<StripeOptions> opts, ILogger<BillingService> logger, OperationPacks packs,
        IEmailService email, IStripeSessionReader sessions, IMemoryCache cache, ProPasses passes, IStripeCheckout checkout,
        IStripeSubscriptions subscriptions)
    {
        _passes = passes;
        _checkout = checkout;
        _subscriptions = subscriptions;
        _db = db;
        _opts = opts.Value;
        _logger = logger;
        _packs = packs;
        _email = email;
        _sessions = sessions;
        _cache = cache;
    }

    /// <summary>The metadata kind a pack Checkout carries, so the webhook tells it from a membership.</summary>
    public const string PackKind = "ops_pack";

    // ── Operation packs (the owner, 14 Nov 2026) ─────────────────────

    public async Task<string> CreatePackCheckoutAsync(string userId, int quantity, CancellationToken ct = default)
    {
        RequireConfigured();
        if (string.IsNullOrEmpty(_opts.OperationsPackPriceId))
            throw new BillingException("Operation packs have no Stripe price configured.");
        if (quantity is < 1 or > OperationPacks.MaxPacks)
            throw new BillingException($"Choose 1 to {OperationPacks.MaxPacks} packs.");

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new BillingException("User not found.");
        var customerId = await EnsureStripeCustomerAsync(user, ct);

        var metadata = new Dictionary<string, string> { ["user_id"] = userId, ["kind"] = PackKind };
        var options = new SessionCreateOptions
        {
            Mode = "payment",
            Customer = customerId,
            ClientReferenceId = userId,
            LineItems =
            [
                new SessionLineItemOptions
                {
                    Price = _opts.OperationsPackPriceId,
                    Quantity = quantity,
                    // The buyer may change the number on Stripe's page; the webhook credits what was paid.
                    AdjustableQuantity = new SessionLineItemAdjustableQuantityOptions { Enabled = true, Minimum = 1, Maximum = OperationPacks.MaxPacks },
                },
            ],
            Metadata = metadata,
            PaymentIntentData = new SessionPaymentIntentDataOptions { Metadata = metadata },
            SuccessUrl = _opts.PacksSuccessUrl,
            CancelUrl = _opts.PacksCancelUrl,
        };
        var session = await new SessionService().CreateAsync(options, RequestOpts(), ct);
        _logger.LogInformation("Stripe pack checkout {SessionId} created — user {UserId}, {Quantity} pack(s)", session.Id, userId, quantity);
        return session.Url;
    }

    /// <summary>
    /// Credits a paid pack Checkout: the number of packs is what was paid for (the subtotal over the pack's price,
    /// since the buyer can change it on Stripe's page), with the bonus tiers, once per session. Ignored while unpaid
    /// (a delayed payment method is credited on checkout.session.async_payment_succeeded).
    /// </summary>
    internal async Task HandlePackCheckoutAsync(StripeCheckoutSession session, CancellationToken ct)
    {
        var userId = session.Metadata?.GetValueOrDefault("user_id") ?? session.ClientReferenceId;
        if (string.IsNullOrEmpty(userId)) { _logger.LogWarning("Pack checkout {SessionId}: no user", session.Id); return; }
        if (!string.Equals(session.PaymentStatus, "paid", StringComparison.Ordinal))
        {
            _logger.LogInformation("Pack checkout {SessionId}: payment {Status}, not credited yet", session.Id, session.PaymentStatus);
            return;
        }
        var unit = _opts.OperationsPackUnitCents;
        var subtotal = session.AmountSubtotal ?? 0;
        if (unit <= 0 || subtotal <= 0 || subtotal % unit != 0 || subtotal / unit is < 1 or > OperationPacks.MaxPacks)
            throw new BillingException($"Pack checkout {session.Id}: a subtotal of {subtotal} cents isn't a whole number of packs.");
        var packs = (int)(subtotal / unit);
        var credited = await _packs.GrantPurchaseAsync(userId, packs, session.Id, ct);
        _logger.LogInformation("Pack checkout {SessionId}: {Packs} pack(s) for {UserId} ({Operations} operations){Again}",
            session.Id, packs, userId, OperationPacks.OperationsFor(packs), credited ? "" : ", already credited");
    }

    // ── Ask Lilia credit packs (the owner, 28 Nov 2026) ──────────────

    /// <summary>The metadata kind an Ask Lilia credit pack's Checkout carries.</summary>
    public const string AskPackKind = "ask_pack";

    public async Task<string> CreateAskPackCheckoutAsync(string userId, string pack, CancellationToken ct = default)
    {
        RequireConfigured();
        var offer = _opts.AskPacks.Get(pack) ?? throw new BillingException("Choose the small or the large pack.");
        if (string.IsNullOrEmpty(offer.PriceId))
            throw new BillingException("Ask Lilia credit packs have no Stripe price configured.");
        var price = _opts.AskPacks.OfferOn(offer, DateTime.UtcNow) ? offer.OfferPriceId : offer.PriceId;

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new BillingException("User not found.");
        var customerId = await EnsureStripeCustomerAsync(user, ct);

        var metadata = new Dictionary<string, string> { ["user_id"] = userId, ["kind"] = AskPackKind, ["pack"] = pack };
        var options = new SessionCreateOptions
        {
            Mode = "payment",
            Customer = customerId,
            ClientReferenceId = userId,
            LineItems = [new SessionLineItemOptions { Price = price, Quantity = 1 }],
            Metadata = metadata,
            PaymentIntentData = new SessionPaymentIntentDataOptions { Metadata = metadata },
            // Stripe writes the session's id where {CHECKOUT_SESSION_ID} stands: the confirmation page asks for it.
            SuccessUrl = _opts.AskPacks.SuccessUrl,
            CancelUrl = _opts.AskPacks.CancelUrl,
        };
        var session = await new SessionService().CreateAsync(options, RequestOpts(), ct);
        _logger.LogInformation("Stripe Ask pack checkout {SessionId} created — user {UserId}, {Pack}", session.Id, userId, pack);
        return session.Url;
    }

    /// <summary>
    /// Credits a paid Ask Lilia pack: the pack's credits, valid for the configured months, once per Checkout session
    /// (a webhook delivered twice credits nothing more). Ignored while unpaid.
    /// </summary>
    internal async Task HandleAskPackCheckoutAsync(StripeCheckoutSession session, CancellationToken ct)
    {
        var userId = session.Metadata?.GetValueOrDefault("user_id") ?? session.ClientReferenceId;
        if (string.IsNullOrEmpty(userId)) { _logger.LogWarning("Ask pack checkout {SessionId}: no user", session.Id); return; }
        if (!string.Equals(session.PaymentStatus, "paid", StringComparison.Ordinal))
        {
            _logger.LogInformation("Ask pack checkout {SessionId}: payment {Status}, not credited yet", session.Id, session.PaymentStatus);
            return;
        }
        var pack = session.Metadata?.GetValueOrDefault("pack");
        var offer = _opts.AskPacks.Get(pack) ?? throw new BillingException($"Ask pack checkout {session.Id}: unknown pack '{pack}'.");
        // What was paid (the total, tax included when there is some), kept with the pack: Settings → Plan and the
        // receipt show it. A session without a total (none seen) falls back to its subtotal.
        var paid = session.AmountTotal ?? session.AmountSubtotal;
        var granted = await GrantAskPackAsync(userId, pack!, offer.Credits, session.Id, _opts.AskPacks.ExpiryMonths, ct,
            paid is > 0 ? paid : null, paid is > 0 ? session.Currency : null);
        _logger.LogInformation("Ask pack checkout {SessionId}: {Pack} ({Credits} credits) for {UserId}{Again}",
            session.Id, pack, offer.Credits, userId, granted is null ? ", already credited" : "");
        // The receipt goes with the grant, so once per pack: a webhook delivered again grants nothing and sends nothing.
        if (granted is not null) await SendAskPackReceiptAsync(granted);
    }

    /// <summary>Writes the bought pack once per Checkout session: null when that session was already credited.</summary>
    internal async Task<AskCreditPack?> GrantAskPackAsync(string userId, string pack, int credits, string stripeSessionId, int expiryMonths,
        CancellationToken ct, long? amountPaid = null, string? currency = null)
    {
        if (await _db.AskCreditPacks.AnyAsync(p => p.StripeSessionId == stripeSessionId, ct)) return null;
        var now = DateTime.UtcNow;
        var row = new AskCreditPack
        {
            Id = Guid.NewGuid(), UserId = userId, Pack = pack, Credits = credits, Used = 0,
            StripeSessionId = stripeSessionId, CreatedAt = now, ExpiresAt = now.AddMonths(Math.Max(1, expiryMonths)),
            // A currency is three letters (ISO 4217); anything else isn't kept, and the amount shows without one.
            AmountPaid = amountPaid, Currency = currency?.Trim() is { Length: 3 } code ? code.ToLowerInvariant() : null,
        };
        _db.AskCreditPacks.Add(row);
        try
        {
            await _db.SaveChangesAsync(ct);
            return row;
        }
        catch (DbUpdateException)
        {
            // The same session, credited by a webhook delivered at the same moment; anything else is a real failure.
            _db.Entry(row).State = EntityState.Detached;
            if (await _db.AskCreditPacks.AsNoTracking().AnyAsync(p => p.StripeSessionId == stripeSessionId, ct)) return null;
            throw;
        }
    }

    /// <summary>
    /// The receipt for a pack just credited (the owner, 29 Nov 2026: after paying he had a one-line thank-you and
    /// nothing in his inbox): the pack, what was paid, the credits now and their use-by date, in the account's
    /// language. Never fails the webhook: the credits are added whether or not the email leaves.
    /// </summary>
    private async Task SendAskPackReceiptAsync(AskCreditPack pack)
    {
        try
        {
            var user = await _db.Users.AsNoTracking().Where(u => u.Id == pack.UserId)
                .Select(u => new { u.Email, u.Locale }).FirstOrDefaultAsync();
            if (user is null || string.IsNullOrWhiteSpace(user.Email))
            {
                _logger.LogWarning("Ask pack {PackId}: no address for {UserId}, no receipt sent", pack.Id, pack.UserId);
                return;
            }
            var now = DateTime.UtcNow;
            var balance = await _db.AskCreditPacks.AsNoTracking().Where(p => p.UserId == pack.UserId && p.ExpiresAt > now)
                .SumAsync(p => (int?)(p.Credits - p.Used)) ?? 0;
            await _email.SendAskCreditsReceiptAsync(user.Email, user.Locale, pack.Credits, pack.AmountPaid, pack.Currency, balance, pack.ExpiresAt);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Ask pack {PackId}: the receipt to {UserId} was not sent (the credits are added)", pack.Id, pack.UserId);
        }
    }

    /// <summary>What Stripe said of a pack's session, kept a few minutes: the page asks every few seconds while it waits.</summary>
    private sealed record AskPackSession(string UserId, string? Pack, long? AmountCents, string? Currency);

    public async Task<AskPackPurchase?> GetAskPackPurchaseAsync(string userId, string sessionId, CancellationToken ct = default)
    {
        // The stored pack first: once the webhook has written it, Stripe isn't asked at all.
        var row = await _db.AskCreditPacks.AsNoTracking().FirstOrDefaultAsync(p => p.StripeSessionId == sessionId, ct);
        if (row is not null)
            return row.UserId == userId
                ? new AskPackPurchase(row.Pack, row.Credits, row.AmountPaid, row.Currency, Credited: true, UseBy: row.ExpiresAt)
                : null;

        // Not credited yet: the pack and the amount come from Stripe. Without them the page still waits (the credits
        // arrive by the webhook either way), so Stripe not answering is never an error here.
        var waiting = new AskPackPurchase(null, null, null, null, Credited: false);
        if (!_opts.IsConfigured) return waiting;
        var key = "ask-pack-session:" + sessionId;
        if (!_cache.TryGetValue(key, out AskPackSession? known) || known is null)
        {
            StripeCheckoutSession session;
            try
            {
                session = await _sessions.GetAsync(sessionId, ct);
            }
            catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
            {
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Ask pack purchase {SessionId}: Stripe couldn't be asked", sessionId);
                return waiting;
            }
            // Someone else's session, or one that isn't a credit pack: as if it didn't exist.
            if (!IsAskPackCheckout(session)) return null;
            known = new AskPackSession(session.Metadata?.GetValueOrDefault("user_id") ?? session.ClientReferenceId ?? "",
                session.Metadata?.GetValueOrDefault("pack"), session.AmountTotal ?? session.AmountSubtotal, session.Currency);
            _cache.Set(key, known, TimeSpan.FromMinutes(10));
        }
        if (!string.Equals(known.UserId, userId, StringComparison.Ordinal)) return null;
        return new AskPackPurchase(known.Pack, _opts.AskPacks.Get(known.Pack)?.Credits, known.AmountCents is > 0 ? known.AmountCents : null,
            known.AmountCents is > 0 ? known.Currency : null, Credited: false);
    }

    private static bool IsAskPackCheckout(StripeCheckoutSession session) =>
        string.Equals(session.Mode, "payment", StringComparison.Ordinal)
        && string.Equals(session.Metadata?.GetValueOrDefault("kind"), AskPackKind, StringComparison.Ordinal);

    private static bool IsPackCheckout(StripeCheckoutSession session) =>
        string.Equals(session.Mode, "payment", StringComparison.Ordinal)
        && string.Equals(session.Metadata?.GetValueOrDefault("kind"), PackKind, StringComparison.Ordinal);

    // ── Pro for 12 months, paid once (the owner, 12 Dec 2026) ───────

    /// <summary>The metadata kind a 12-month Pro pass's Checkout carries.</summary>
    public const string ProPassKind = "pro_pass";

    public async Task<string> CreateProPassCheckoutAsync(string userId, CancellationToken ct = default, string? currency = null)
    {
        RequireConfigured();
        var o = _opts.ProPass;
        if (!o.OnSale(_opts)) throw new BillingException("The 12-month Pro pass has no Stripe price configured.");
        var now = DateTime.UtcNow;
        var quote = await _passes.QuoteAsync(userId, now, ct, currency);
        // Review of #822: a pass never replaces another paid plan. It is bought once that plan has ended.
        if (quote.BlockedBy == "subscription")
            throw new BillingConflictException("PASS_HAS_SUBSCRIPTION",
                "Your monthly Pro renews by itself. Cancel it in Manage plan; Pro for 12 months can be bought once it has ended.");
        if (quote.BlockedBy == "plan")
            throw new BillingConflictException("PASS_HAS_PLAN",
                "Your current plan is still running. Pro for 12 months can be bought once it has ended.");
        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new BillingException("User not found.");

        // A Checkout of this account's still open: the buyer goes back to it, never to a second one (review of #822: two
        // open Checkouts were both paid at the promotion price, and a one-seat window sold twice).
        var (openUrl, closedId) = await OpenCheckoutAsync(userId, now, ct);
        if (openUrl is not null) return openUrl;

        // The seat (or the regular price) is decided and held before Stripe is asked. Refused (409 PASS_CHECKOUT_PENDING)
        // while another Checkout of this account is being opened or may still be open: the page asks again in a moment
        // and is then sent to that one (review of #822, round 3: two clicks a second apart opened two €49 Checkouts).
        var pass = await _passes.ReserveAsync(userId, now, ct, closedId);
        var promotion = pass.Offer == Core.Entities.ProPass.PromotionOffer;
        var metadata = new Dictionary<string, string>
        {
            ["user_id"] = userId, ["kind"] = ProPassKind, ["pass_id"] = pass.Id.ToString(), ["offer"] = pass.Offer,
            ["currency"] = quote.Currency,
        };
        var options = new SessionCreateOptions
        {
            Mode = "payment",
            ClientReferenceId = userId,
            LineItems = [new SessionLineItemOptions { Price = promotion ? o.PromotionPriceId : o.PriceId, Quantity = 1 }],
            // The server's choice of currency (13 Dec 2026): the price's own (euros) or its USD option. Stripe charges
            // exactly this, so the buyer pays what the page showed.
            Currency = quote.Currency,
            Metadata = metadata,
            PaymentIntentData = new SessionPaymentIntentDataOptions { Metadata = metadata },
            // The seat is held for as long as this Checkout can be paid.
            ExpiresAt = now + ProPasses.CheckoutLifetime,
            SuccessUrl = o.SuccessUrl,
            CancelUrl = o.CancelUrl,
        };
        // A known Stripe customer pays as themselves; a new one is made by the Checkout (no extra call to Stripe here),
        // and the webhook keeps its id on the account for the portal.
        if (!string.IsNullOrEmpty(user.PaymentsCustomerId)) options.Customer = user.PaymentsCustomerId;
        else
        {
            options.CustomerEmail = string.IsNullOrWhiteSpace(user.Email) ? null : user.Email;
            options.CustomerCreation = "always";
        }

        StripeCheckoutSession session;
        try
        {
            session = await _checkout.CreateAsync(options, RequestOpts(), ct);
        }
        catch
        {
            await _passes.ReleaseAsync(pass.Id, null, CancellationToken.None);
            throw;
        }
        if (!await _passes.AttachSessionAsync(pass.Id, session.Id, ct))
        {
            // Stripe took so long that this reservation was given up and another opened meanwhile: this Checkout must
            // never be payable. It is expired at Stripe, and the buyer goes to the open one.
            try
            {
                await _checkout.ExpireAsync(session.Id, RequestOpts(), CancellationToken.None);
                _logger.LogWarning("Stripe Pro pass checkout {SessionId} for {UserId} expired at once: its reservation was released while Stripe opened it",
                    session.Id, userId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Stripe Pro pass checkout {SessionId} for {UserId} could NOT be expired: expire it in the Stripe dashboard",
                    session.Id, userId);
            }
            var (other, _) = await OpenCheckoutAsync(userId, DateTime.UtcNow, ct);
            return other ?? throw new BillingConflictException("PASS_CHECKOUT_PENDING",
                "Your payment page is being opened. Try again in a moment.");
        }
        _logger.LogInformation("Stripe Pro pass checkout {SessionId} created — user {UserId}, {Offer}", session.Id, userId, pass.Offer);
        return session.Url;
    }

    /// <summary>
    /// The account's Checkout that is still open at Stripe: its address, to send the buyer back to it (never to a second
    /// one). Otherwise the newest noted Checkout's id when Stripe says it can't be paid any more (expired or unknown),
    /// which the next reservation releases. A payment being confirmed is a 409; Stripe not answering, a 503.
    /// </summary>
    private async Task<(string? Url, string? ClosedId)> OpenCheckoutAsync(string userId, DateTime now, CancellationToken ct)
    {
        if (await _passes.OpenReservationAsync(userId, now, ct) is not { StripeSessionId: { } openId }) return (null, null);
        StripeCheckoutSession? open = null;
        try
        {
            open = await _sessions.GetAsync(openId, ct);
        }
        catch (StripeException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.NotFound)
        {
            // Unknown to Stripe: nothing can pay it.
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Pro pass checkout for {UserId}: Stripe couldn't say whether {SessionId} is open", userId, openId);
            throw new BillingException("Stripe couldn't be asked about your open payment page. Try again in a minute.");
        }
        if (open is { Status: "open" } && !string.IsNullOrEmpty(open.Url))
        {
            _logger.LogInformation("Stripe Pro pass checkout {SessionId} reused for {UserId}", openId, userId);
            return (open.Url, null);
        }
        if (open is { Status: "complete" })
            throw new BillingConflictException("PASS_PAYMENT_PENDING",
                "Your payment for Pro for 12 months is being confirmed. Your plan changes as soon as it is.");
        return (null, openId);
    }

    /// <summary>
    /// A 12-month Pro pass's Checkout, completed: paid grants the months (once per session); not yet paid (a bank
    /// debit) keeps the promotion seat held until the payment settles.
    /// </summary>
    internal async Task HandleProPassCheckoutAsync(StripeCheckoutSession session, CancellationToken ct)
    {
        var userId = session.Metadata?.GetValueOrDefault("user_id") ?? session.ClientReferenceId;
        if (string.IsNullOrEmpty(userId)) { _logger.LogWarning("Pro pass checkout {SessionId}: no user", session.Id); return; }
        Guid? passId = Guid.TryParse(session.Metadata?.GetValueOrDefault("pass_id"), out var id) ? id : null;
        if (!string.Equals(session.PaymentStatus, "paid", StringComparison.Ordinal))
        {
            await _passes.HoldAsync(passId, session.Id, DateTime.UtcNow.AddDays(14), ct);
            _logger.LogInformation("Pro pass checkout {SessionId}: payment {Status}, not granted yet", session.Id, session.PaymentStatus);
            return;
        }
        // What was paid, against what was sold (review of #822): a mismatch is granted all the same (the money is taken)
        // and logged as an error for the admins.
        var o = _opts.ProPass;
        var sold = session.Metadata?.GetValueOrDefault("offer");
        // In the currency the session was paid in (euros or dollars, the same numbers, 13 Dec 2026); any other is a mismatch.
        var expected = o.CentsFor(session.Currency, sold == Core.Entities.ProPass.PromotionOffer);
        if (expected is null || session.AmountTotal != expected)
            _logger.LogError("Pro pass checkout {SessionId}: {UserId} paid {Amount} {Currency} for the {Offer} pass, which costs {Expected} in that currency",
                session.Id, userId, session.AmountTotal, session.Currency, sold ?? "(unknown)", expected?.ToString() ?? "(not sold in it)");
        var grant = await _passes.GrantAsync(userId, session.Id, passId, session.AmountTotal ?? session.AmountSubtotal, session.Currency,
            DateTime.UtcNow, ct);
        await KeepCustomerAsync(userId, session.CustomerId, ct);
        if (grant?.ReplacedSubscription is { } replaced)
            await CancelConflictingSubscriptionAsync(replaced, userId, "a 12-month pass was paid while it renewed", ct);
        if (grant is null) _logger.LogInformation("Pro pass checkout {SessionId}: already granted", session.Id);
        else _logger.LogInformation("Pro pass checkout {SessionId}: {Offer} pass for {UserId}, Pro until {EndsAt:yyyy-MM-dd}",
            session.Id, grant.Offer, userId, grant.EndsAt);
    }

    /// <summary>
    /// Cancels at Stripe a subscription that would charge for months a 12-month pass already covers (review of #822),
    /// with an error in the log for the admins (its last payment may be owed back). A failure is logged, not thrown:
    /// the webhook must still answer, and the admins act on the log.
    /// </summary>
    private async Task CancelConflictingSubscriptionAsync(string subscriptionId, string userId, string why, CancellationToken ct)
    {
        try
        {
            await _subscriptions.CancelAsync(subscriptionId, RequestOpts(), ct);
            _logger.LogError("Stripe subscription {SubId} of {UserId} cancelled at Stripe: {Why}. Check whether its last payment is owed back",
                subscriptionId, userId, why);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Stripe subscription {SubId} of {UserId} could NOT be cancelled at Stripe ({Why}): cancel it in the Stripe dashboard",
                subscriptionId, userId, why);
        }
    }

    /// <summary>The Stripe customer a Checkout made, kept on the account (the portal needs it).</summary>
    private async Task KeepCustomerAsync(string userId, string? customerId, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(customerId)) return;
        await _db.Users.Where(u => u.Id == userId && (u.PaymentsCustomerId == null || u.PaymentsCustomerId == ""))
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.PaymentsCustomerId, customerId), ct);
    }

    private static bool IsProPassCheckout(StripeCheckoutSession session) =>
        string.Equals(session.Mode, "payment", StringComparison.Ordinal)
        && string.Equals(session.Metadata?.GetValueOrDefault("kind"), ProPassKind, StringComparison.Ordinal);

    // ── Checkout ──────────────────────────────────────────────────────

    public async Task<string> CreateCheckoutSessionAsync(
        string userId, string planSlug, string billingInterval, CancellationToken ct = default)
    {
        // The owner, 12 Dec 2026: Pro's year is the 12-month pass, paid once (€89), in place of the €99 yearly subscription.
        if (string.Equals(planSlug, "pro", StringComparison.OrdinalIgnoreCase)
            && string.Equals(billingInterval, "year", StringComparison.OrdinalIgnoreCase))
            throw new BillingConflictException("PRO_YEARLY_REPLACED",
                "Pro's yearly subscription is replaced by Pro for 12 months, paid once, with no automatic renewal.");
        RequireConfigured();

        var plan = await _db.Plans.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Slug == planSlug && p.IsActive, ct)
            ?? throw new BillingException($"Unknown or inactive plan '{planSlug}'.");

        var yearly = string.Equals(billingInterval, "year", StringComparison.OrdinalIgnoreCase);
        var priceId = yearly ? plan.StripeYearlyPriceId : plan.StripeMonthlyPriceId;
        if (string.IsNullOrEmpty(priceId))
            throw new BillingException(
                $"Plan '{planSlug}' has no Stripe {(yearly ? "yearly" : "monthly")} price configured.");

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new BillingException("User not found.");

        // A 12-month pass already paid for (12 Dec 2026): a subscription would charge for months held.
        var now = DateTime.UtcNow;
        if (await _db.UserPlans.AsNoTracking().AnyAsync(p => p.UserId == userId && p.Status == "active" && p.EndsAt > now
                && p.ExternalRef != null && p.ExternalRef.StartsWith("cs_"), ct))
            throw new BillingConflictException("PASS_ACTIVE", "You have Pro for 12 months already: nothing renews, and you can add 12 months near its end.");

        var customerId = await EnsureStripeCustomerAsync(user, ct);

        var metadata = new Dictionary<string, string>
        {
            ["user_id"] = userId,
            ["plan_slug"] = planSlug,
        };
        var options = new SessionCreateOptions
        {
            Mode = "subscription",
            Customer = customerId,
            ClientReferenceId = userId,
            LineItems = [new SessionLineItemOptions { Price = priceId, Quantity = 1 }],
            SubscriptionData = new SessionSubscriptionDataOptions { Metadata = metadata },
            Metadata = metadata,
            SuccessUrl = _opts.CheckoutSuccessUrl,
            CancelUrl = _opts.CheckoutCancelUrl,
            AllowPromotionCodes = true,
        };

        var session = await new SessionService().CreateAsync(options, RequestOpts(), ct);
        _logger.LogInformation(
            "Stripe checkout session {SessionId} created — user {UserId}, plan {Plan}/{Interval}",
            session.Id, userId, planSlug, yearly ? "year" : "month");
        return session.Url;
    }

    // ── Customer portal ───────────────────────────────────────────────

    public async Task<string> CreatePortalSessionAsync(string userId, CancellationToken ct = default)
    {
        RequireConfigured();

        var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, ct)
            ?? throw new BillingException("User not found.");
        if (string.IsNullOrEmpty(user.PaymentsCustomerId))
            throw new BillingException("No billing account for this user yet.");

        var session = await new Stripe.BillingPortal.SessionService().CreateAsync(
            new Stripe.BillingPortal.SessionCreateOptions
            {
                Customer = user.PaymentsCustomerId,
                ReturnUrl = _opts.PortalReturnUrl,
            },
            RequestOpts(), ct);
        return session.Url;
    }

    // ── Webhook ───────────────────────────────────────────────────────

    public async Task HandleWebhookAsync(string payload, string signatureHeader, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(_opts.WebhookSecret))
            throw new BillingException("Stripe webhook secret not configured.");

        Event stripeEvent;
        try
        {
            stripeEvent = ParseWebhookEvent(payload, signatureHeader, _opts.WebhookSecret);
        }
        catch (StripeException ex)
        {
            _logger.LogWarning(ex, "Stripe webhook signature verification failed");
            throw new BillingException("Webhook signature verification failed.");
        }

        // Dedup. A processed row = Stripe re-delivery, skip. An unprocessed
        // row = a previous attempt failed, retry it. No row = first sight.
        var ledger = await _db.StripeEvents
            .FirstOrDefaultAsync(e => e.StripeEventId == stripeEvent.Id, ct);
        if (ledger is { ProcessedAt: not null })
        {
            _logger.LogDebug("Stripe webhook {EventId} ({Type}) already processed — skip",
                stripeEvent.Id, stripeEvent.Type);
            return;
        }
        if (ledger is null)
        {
            ledger = new StripeEvent { StripeEventId = stripeEvent.Id, EventType = stripeEvent.Type };
            _db.StripeEvents.Add(ledger);
            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                // UNIQUE(stripe_event_id) violation — a concurrent
                // delivery won the race. That instance owns processing.
                _logger.LogDebug("Stripe webhook {EventId}: concurrent delivery — skip", stripeEvent.Id);
                return;
            }
        }
        else
        {
            ledger.Error = null; // clear the prior failure before retry
        }

        try
        {
            switch (stripeEvent.Type)
            {
                case "checkout.session.completed":
                case "checkout.session.async_payment_succeeded":
                    var completed = (StripeCheckoutSession)stripeEvent.Data.Object;
                    if (IsProPassCheckout(completed)) await HandleProPassCheckoutAsync(completed, ct);
                    else if (IsAskPackCheckout(completed)) await HandleAskPackCheckoutAsync(completed, ct);
                    else if (IsPackCheckout(completed)) await HandlePackCheckoutAsync(completed, ct);
                    else if (stripeEvent.Type == "checkout.session.completed") await HandleCheckoutCompletedAsync(completed, ct);
                    break;
                case "checkout.session.expired":
                case "checkout.session.async_payment_failed":
                    // A pass's Checkout that will never be paid gives its promotion seat back at once (else at its hold's end).
                    var unpaid = (StripeCheckoutSession)stripeEvent.Data.Object;
                    if (IsProPassCheckout(unpaid))
                        await _passes.ReleaseAsync(Guid.TryParse(unpaid.Metadata?.GetValueOrDefault("pass_id"), out var pid) ? pid : null, unpaid.Id, ct);
                    break;
                case "customer.subscription.created":
                case "customer.subscription.updated":
                    await UpsertSubscriptionAsync((Subscription)stripeEvent.Data.Object, ct);
                    break;
                case "customer.subscription.deleted":
                    await CancelSubscriptionAsync((Subscription)stripeEvent.Data.Object, ct);
                    break;
                default:
                    _logger.LogDebug("Stripe webhook: ignoring event type {Type}", stripeEvent.Type);
                    break;
            }
            ledger.ProcessedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Stripe webhook handler failed for {EventId} ({Type})",
                stripeEvent.Id, stripeEvent.Type);
            ledger.Error = ex.Message;
            await _db.SaveChangesAsync(ct);
            throw; // controller returns 500 so Stripe retries the delivery
        }
    }

    // ── Webhook handlers ──────────────────────────────────────────────

    /// <summary>
    /// Checks the signature and reads the event. The event's API version is the one fixed on the webhook endpoint
    /// in Stripe (2025-04-30.basil), not the library's: Stripe.net refused it by default, so every webhook answered
    /// 400 and the first credit pack paid on 29 Nov 2026 added nothing. The signature is still verified; only the
    /// version check is off. The fields read here (ids, metadata, status, periods) are the same in both versions.
    /// </summary>
    public static Event ParseWebhookEvent(string payload, string signatureHeader, string secret) =>
        EventUtility.ConstructEvent(payload, signatureHeader, secret, throwOnApiVersionMismatch: false);

    private async Task HandleCheckoutCompletedAsync(StripeCheckoutSession session, CancellationToken ct)
    {
        // Subscription-mode checkout: the subscription itself arrives via
        // customer.subscription.created (which does the plan assignment).
        // Here we just make sure the Stripe customer id is on the user.
        if (string.IsNullOrEmpty(session.SubscriptionId)) return;
        var userId = session.Metadata?.GetValueOrDefault("user_id") ?? session.ClientReferenceId;
        if (string.IsNullOrEmpty(userId)) return;

        var user = await _db.Users.FirstOrDefaultAsync(u => u.Id == userId, ct);
        if (user is not null && string.IsNullOrEmpty(user.PaymentsCustomerId)
            && !string.IsNullOrEmpty(session.CustomerId))
        {
            user.PaymentsCustomerId = session.CustomerId;
            await _db.SaveChangesAsync(ct);
        }
    }

    private async Task UpsertSubscriptionAsync(Subscription sub, CancellationToken ct)
    {
        var userId = await ResolveUserIdAsync(sub, ct);
        if (userId is null)
        {
            _logger.LogWarning("Stripe subscription {SubId}: cannot resolve a Lilia user — skipped", sub.Id);
            return;
        }

        var item = sub.Items?.Data?.FirstOrDefault();
        var priceId = item?.Price?.Id;
        var plan = priceId is null ? null : await _db.Plans.FirstOrDefaultAsync(
            p => p.StripeMonthlyPriceId == priceId || p.StripeYearlyPriceId == priceId, ct);
        if (plan is null)
        {
            _logger.LogWarning("Stripe subscription {SubId}: price {Price} maps to no Plan — skipped",
                sub.Id, priceId ?? "(none)");
            return;
        }

        // One UserPlan row per user, updated in place: the subscription's own row first. Since 12 Dec 2026 an account
        // may hold a 12-month pass (ExternalRef cs_…): a subscription's late events (a cancelled monthly Pro ending after
        // a pass was bought) must not overwrite it, so a running pass is left alone and the event only logged.
        var userPlan = await _db.UserPlans.FirstOrDefaultAsync(up => up.UserId == userId && up.ExternalRef == sub.Id, ct);
        if (userPlan is null)
        {
            var now = DateTime.UtcNow;
            if (await _db.UserPlans.AnyAsync(up => up.UserId == userId && up.Status == "active" && up.EndsAt > now
                    && up.ExternalRef != null && up.ExternalRef.StartsWith("cs_"), ct))
            {
                // A subscription that would charge on top of a running pass (a monthly Checkout finished after the pass,
                // review of #822) is cancelled at Stripe; one already ending or ended is only logged.
                if (sub.Status is "active" or "trialing" or "past_due" or "unpaid" or "incomplete" && !sub.CancelAtPeriodEnd)
                    await CancelConflictingSubscriptionAsync(sub.Id, userId, "it started while a 12-month pass runs", ct);
                else if (sub.Status is "canceled" or "incomplete_expired")
                    _logger.LogWarning("Stripe subscription {SubId} ({Status}): {UserId} holds a running 12-month pass; the event is not applied",
                        sub.Id, sub.Status, userId);
                else
                    // Already set to end, but it charged a period on top of the pass (review of #822, round 3): the admins act.
                    _logger.LogError("Stripe subscription {SubId} ({Status}, set to end) of {UserId} runs while a 12-month pass runs: " +
                        "it charged a period the pass covers; check whether that payment is owed back", sub.Id, sub.Status, userId);
                return;
            }
            userPlan = await _db.UserPlans.OrderByDescending(up => up.Status == "active").ThenByDescending(up => up.UpdatedAt)
                .FirstOrDefaultAsync(up => up.UserId == userId, ct);
        }
        if (userPlan is null)
        {
            userPlan = new UserPlan { Id = Guid.NewGuid(), UserId = userId, StartedAt = DateTime.UtcNow };
            _db.UserPlans.Add(userPlan);
        }
        userPlan.PlanId = plan.Id;
        userPlan.Status = MapStatus(sub.Status);
        userPlan.ExternalRef = sub.Id;
        userPlan.CurrentPeriodStart = item?.CurrentPeriodStart;
        userPlan.CurrentPeriodEnd = item?.CurrentPeriodEnd;
        userPlan.CancelAtPeriodEnd = sub.CancelAtPeriodEnd;
        userPlan.EndsAt = sub.CancelAtPeriodEnd ? item?.CurrentPeriodEnd : null;
        // A promotion pass's credits belong to that pass, not to a subscription taken later on the same row.
        userPlan.AiCreditsPerMonth = null;
        userPlan.AiCreditsUntil = null;
        userPlan.UpdatedAt = DateTime.UtcNow;

        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("UserPlan upserted — user {UserId} → {Plan} ({Status})",
            userId, plan.Slug, userPlan.Status);
    }

    private async Task CancelSubscriptionAsync(Subscription sub, CancellationToken ct)
    {
        var userPlan = await _db.UserPlans.FirstOrDefaultAsync(up => up.ExternalRef == sub.Id, ct);
        if (userPlan is null) return;
        userPlan.Status = "cancelled";
        userPlan.EndsAt = sub.EndedAt ?? sub.Items?.Data?.FirstOrDefault()?.CurrentPeriodEnd;
        userPlan.CancelAtPeriodEnd = false;
        userPlan.UpdatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync(ct);
        _logger.LogInformation("UserPlan cancelled — user {UserId} (sub {SubId})", userPlan.UserId, sub.Id);
    }

    // ── Helpers ───────────────────────────────────────────────────────

    private async Task<string?> ResolveUserIdAsync(Subscription sub, CancellationToken ct)
    {
        // Prefer the metadata stamped at checkout; fall back to the
        // customer-id mapping on the User row.
        var metaUser = sub.Metadata?.GetValueOrDefault("user_id");
        if (!string.IsNullOrEmpty(metaUser)) return metaUser;
        if (string.IsNullOrEmpty(sub.CustomerId)) return null;
        return await _db.Users.Where(u => u.PaymentsCustomerId == sub.CustomerId)
            .Select(u => u.Id).FirstOrDefaultAsync(ct);
    }

    private async Task<string> EnsureStripeCustomerAsync(User user, CancellationToken ct)
    {
        if (!string.IsNullOrEmpty(user.PaymentsCustomerId)) return user.PaymentsCustomerId;

        var customer = await new CustomerService().CreateAsync(new CustomerCreateOptions
        {
            Email = user.Email,
            Name = user.Name,
            Metadata = new Dictionary<string, string> { ["user_id"] = user.Id },
        }, RequestOpts(), ct);

        user.PaymentsCustomerId = customer.Id;
        await _db.SaveChangesAsync(ct);
        return customer.Id;
    }

    /// <summary>Map a Stripe subscription status to a UserPlan.Status value.</summary>
    private static string MapStatus(string stripeStatus) => stripeStatus switch
    {
        "active" => "active",
        "trialing" => "trial",
        "past_due" => "past_due",
        "unpaid" => "past_due",
        "incomplete" => "past_due",
        "canceled" => "cancelled",
        "incomplete_expired" => "cancelled",
        _ => "active",
    };

    private RequestOptions RequestOpts() => new() { ApiKey = _opts.SecretKey };

    private void RequireConfigured()
    {
        if (!_opts.IsConfigured)
            throw new BillingException("Billing is not configured (Stripe:SecretKey missing).");
    }
}
