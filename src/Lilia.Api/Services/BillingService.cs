using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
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

    /// <summary>Create a Stripe billing-portal session for the user; returns the URL.</summary>
    Task<string> CreatePortalSessionAsync(string userId, CancellationToken ct = default);

    /// <summary>Verify + process a Stripe webhook payload. Idempotent.</summary>
    Task HandleWebhookAsync(string payload, string signatureHeader, CancellationToken ct = default);
}

/// <summary>Billing can't proceed — not configured, bad request, or signature failure.</summary>
public class BillingException(string message) : Exception(message);

public class BillingService : IBillingService
{
    private readonly LiliaDbContext _db;
    private readonly StripeOptions _opts;
    private readonly ILogger<BillingService> _logger;
    private readonly OperationPacks _packs;

    public BillingService(LiliaDbContext db, IOptions<StripeOptions> opts, ILogger<BillingService> logger, OperationPacks packs)
    {
        _db = db;
        _opts = opts.Value;
        _logger = logger;
        _packs = packs;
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
        var credited = await GrantAskPackAsync(userId, pack!, offer.Credits, session.Id, _opts.AskPacks.ExpiryMonths, ct);
        _logger.LogInformation("Ask pack checkout {SessionId}: {Pack} ({Credits} credits) for {UserId}{Again}",
            session.Id, pack, offer.Credits, userId, credited ? "" : ", already credited");
    }

    /// <summary>Writes the bought pack once per Checkout session: false when that session was already credited.</summary>
    internal async Task<bool> GrantAskPackAsync(string userId, string pack, int credits, string stripeSessionId, int expiryMonths, CancellationToken ct)
    {
        if (await _db.AskCreditPacks.AnyAsync(p => p.StripeSessionId == stripeSessionId, ct)) return false;
        var now = DateTime.UtcNow;
        _db.AskCreditPacks.Add(new AskCreditPack
        {
            Id = Guid.NewGuid(), UserId = userId, Pack = pack, Credits = credits, Used = 0,
            StripeSessionId = stripeSessionId, CreatedAt = now, ExpiresAt = now.AddMonths(Math.Max(1, expiryMonths)),
        });
        try
        {
            await _db.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException)
        {
            // The same session, credited by a webhook delivered at the same moment; anything else is a real failure.
            if (await _db.AskCreditPacks.AsNoTracking().AnyAsync(p => p.StripeSessionId == stripeSessionId, ct)) return false;
            throw;
        }
    }

    private static bool IsAskPackCheckout(StripeCheckoutSession session) =>
        string.Equals(session.Mode, "payment", StringComparison.Ordinal)
        && string.Equals(session.Metadata?.GetValueOrDefault("kind"), AskPackKind, StringComparison.Ordinal);

    private static bool IsPackCheckout(StripeCheckoutSession session) =>
        string.Equals(session.Mode, "payment", StringComparison.Ordinal)
        && string.Equals(session.Metadata?.GetValueOrDefault("kind"), PackKind, StringComparison.Ordinal);

    // ── Checkout ──────────────────────────────────────────────────────

    public async Task<string> CreateCheckoutSessionAsync(
        string userId, string planSlug, string billingInterval, CancellationToken ct = default)
    {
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
                    if (IsAskPackCheckout(completed)) await HandleAskPackCheckoutAsync(completed, ct);
                    else if (IsPackCheckout(completed)) await HandlePackCheckoutAsync(completed, ct);
                    else if (stripeEvent.Type == "checkout.session.completed") await HandleCheckoutCompletedAsync(completed, ct);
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

        // One UserPlan row per user, updated in place.
        var userPlan = await _db.UserPlans.FirstOrDefaultAsync(up => up.UserId == userId, ct);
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
