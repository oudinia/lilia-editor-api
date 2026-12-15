using System.Text;
using Lilia.Api.Services;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Controllers;

// =====================================================================
//  Membership billing endpoints. The C# API is the single Stripe
//  integration point — any storefront (lilia-cloud, editor, …) calls
//  these instead of talking to Stripe itself.
//
//    GET  /api/billing/plans     — public catalog of plans (anon)
//    GET  /api/plan              — your plan and how much of it is used (auth)
//    POST /api/billing/checkout  — start a Checkout for a plan (auth)
//    POST /api/billing/portal    — open the Stripe customer portal (auth)
//    GET  /api/billing/packs     — the author's connector operations and the pack offer (auth)
//    POST /api/billing/packs/checkout — start a Checkout for 1 to 20 operation packs (auth)
//    GET  /api/billing/ask-packs — the author's bought Ask Lilia credits, pack by pack, and the two packs on sale (auth)
//    POST /api/billing/ask-packs/checkout — start a Checkout for one credit pack (auth)
//    GET  /api/billing/ask-packs/purchase?session= — a pack purchase after paying: credited yet? (auth, the buyer only)
//    GET  /api/billing/pass      — Pro for 12 months, paid once: its price now, a promotion's, yours (anon or auth)
//    POST /api/billing/pass/checkout — start a Checkout for the 12-month pass (auth)
//    POST /api/billing/webhook   — Stripe subscription webhook (anon,
//                                  authenticated by the Stripe signature)
// =====================================================================

[ApiController]
[Route("api/billing")]
public class BillingController : ControllerBase
{
    private readonly IBillingService _billing;
    private readonly LiliaDbContext _db;
    private readonly ILogger<BillingController> _logger;

    public BillingController(IBillingService billing, LiliaDbContext db, ILogger<BillingController> logger)
    {
        _billing = billing;
        _db = db;
        _logger = logger;
    }

    private string? GetUserId() => User.FindFirst("sub")?.Value
        ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;

    /// <summary>
    /// Public catalog of active plans. Storefront pricing tables and
    /// in-app upgrade prompts call this to render plan cards. Includes
    /// caps + features so the same response drives the marketing page
    /// and the entitlement-aware UI on the editor side. No PII; safe to
    /// cache for ~5 min.
    /// </summary>
    [HttpGet("plans")]
    [AllowAnonymous]
    public async Task<IActionResult> GetPlans([FromServices] IConfiguration config, CancellationToken ct)
    {
        var rows = await _db.Plans
            .AsNoTracking()
            .Where(p => p.IsActive)
            .OrderBy(p => p.MonthlyPrice ?? 0m)
            .Select(p => new
            {
                id = p.Id,
                slug = p.Slug,
                displayName = p.DisplayName,
                monthlyPrice = p.MonthlyPrice,
                yearlyPrice = p.YearlyPrice,
                caps = p.Caps,
                features = p.Features,
            })
            .ToListAsync(ct);
        // Monthly connector credits (7 Dec 2026, launch-bot #312): the plans show one connector limit, the one in force,
        // monthly credits while Connector:MonthlyCredits is on, else the daily actions.
        var monthly = config.GetValue("Connector:MonthlyCredits", false);
        var hidden = monthly ? Lilia.Api.Mcp.ConnectorAllowance.CapKey : Lilia.Api.Mcp.ConnectorCredits.CapKey;
        // Pro's year is the 12-month pass, paid once (the owner, 12 Dec 2026; GET /api/billing/pass), not a yearly price.
        var plans = rows.Select(p => new
        {
            p.id, p.slug, p.displayName, p.monthlyPrice,
            yearlyPrice = p.slug == "pro" ? null : p.yearlyPrice,
            // One wallet (15 Dec 2026): exports are paid from the monthly credits, so the Word exports a month (unused
            // while the switch is on) aren't shown as a limit of their own.
            caps = monthly ? WithoutKey(p.caps, hidden, Lilia.Api.Services.EntitlementService.WordExportsCap) : WithoutKey(p.caps, hidden),
            p.features,
        }).ToList();

        Response.Headers.CacheControl = "public, max-age=300";
        return Ok(new { plans });
    }

    /// <summary>
    /// Your plan and how much of it is used: documents and imports as counts, Ask Lilia as how far
    /// through the month's allowance (never a balance). <c>enforced</c> is false while limits are
    /// only shown, not applied. The editor's plan surfaces read every number from here.
    /// </summary>
    [HttpGet("/api/plan")]
    [Authorize]
    public async Task<ActionResult<PlanUsageDto>> GetMyPlan([FromServices] IEntitlementService entitlements, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var usage = await entitlements.GetUsageAsync(userId, ct);
        return usage is null ? NotFound() : Ok(usage);
    }

    public record ChooseEditableRequest(List<Guid>? DocumentIds);

    /// <summary>
    /// Over the plan's limit after a downgrade (launch redesign 4e): choose which documents stay editable, exactly as
    /// many as the plan holds, once a day. The others stay read-only, never deleted.
    /// </summary>
    [HttpPut("/api/plan/editable")]
    [Authorize]
    public async Task<IActionResult> ChooseEditable([FromBody] ChooseEditableRequest request,
        [FromServices] IEntitlementService entitlements, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var result = await entitlements.ChooseEditableAsync(userId, request?.DocumentIds ?? [], ct);
        return result.Error switch
        {
            null => NoContent(),
            "once_a_day" => StatusCode(StatusCodes.Status429TooManyRequests,
                new { code = "PLAN_CHOOSE_ONCE_A_DAY", message = result.Message, retryAt = result.RetryAt }),
            var code => BadRequest(new { code = "PLAN_CHOOSE_" + code.ToUpperInvariant(), message = result.Message }),
        };
    }

    public record CheckoutRequest(string PlanSlug, string? Interval);

    /// <summary>Start a Stripe Checkout for a membership plan.</summary>
    [HttpPost("checkout")]
    [Authorize]
    public async Task<IActionResult> Checkout([FromBody] CheckoutRequest req, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (string.IsNullOrWhiteSpace(req.PlanSlug))
            return BadRequest(new { error = "plan_slug_required" });

        try
        {
            var url = await _billing.CreateCheckoutSessionAsync(
                userId, req.PlanSlug, req.Interval ?? "month", ct);
            return Ok(new { url });
        }
        catch (BillingConflictException ex)
        {
            return Conflict(new { error = ex.Code, message = ex.Message });
        }
        catch (BillingException ex)
        {
            return StatusCode(503, new { error = "billing_unavailable", message = ex.Message });
        }
    }

    /// <summary>
    /// Pro for 12 months, one payment, no automatic renewal (the owner, 12 Dec 2026), for the plans dialog and Settings →
    /// Plan: what it costs now (<c>priceCents</c>: the promotion's price when a window is open, a seat is left and this
    /// account never held a pass; else the regular price), the open <c>promotion</c> with its last day (null without
    /// one), and, signed in, <c>current</c>: the end of the Pro months this account holds from passes. <c>blockedBy</c>
    /// "subscription": an automatically renewing plan is active; cancel it first. <c>onSale</c> is false until the
    /// pass's Stripe price is configured. No seat counts: the app shows a price and a date, never how many are left.
    /// </summary>
    [HttpGet("pass")]
    [AllowAnonymous]
    public async Task<IActionResult> Pass([FromServices] ProPasses passes, [FromServices] Microsoft.Extensions.Options.IOptions<StripeOptions> stripe,
        CancellationToken ct)
    {
        // Dollars for the United States, euros elsewhere (13 Dec 2026): the same rule the checkout uses.
        var quote = await passes.QuoteAsync(GetUserId(), DateTime.UtcNow, ct, ProPassCurrency.For(Request, stripe.Value.ProPass));
        Response.Headers.CacheControl = "private, no-store";
        Response.Headers.Vary = "CF-IPCountry";
        return Ok(new
        {
            onSale = quote.OnSale,
            months = quote.Months,
            currency = quote.Currency,
            regularCents = quote.RegularCents,
            priceCents = quote.PriceCents,
            promotion = quote.Promotion is { } p
                ? new { name = p.Name, priceCents = p.PriceCents, endsAt = p.EndsAt, lastDay = p.LastDay.ToString("yyyy-MM-dd") }
                : null,
            current = quote.CurrentEndsAt is { } end ? new { endsAt = end } : null,
            blockedBy = quote.BlockedBy,
        });
    }

    /// <summary>Start a Stripe Checkout for the 12-month Pro pass, at the price <c>GET /api/billing/pass</c> showed.</summary>
    [HttpPost("pass/checkout")]
    [Authorize]
    public async Task<IActionResult> PassCheckout([FromServices] Microsoft.Extensions.Options.IOptions<StripeOptions> stripe, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        try
        {
            return Ok(new { url = await _billing.CreateProPassCheckoutAsync(userId, ct, ProPassCurrency.For(Request, stripe.Value.ProPass)) });
        }
        catch (BillingConflictException ex)
        {
            return Conflict(new { error = ex.Code, message = ex.Message });
        }
        catch (BillingException ex)
        {
            return StatusCode(503, new { error = "billing_unavailable", message = ex.Message });
        }
    }

    public record PackCheckoutRequest(int Quantity);

    /// <summary>
    /// The author's connector operations: the balance, and what a pack costs and gives (the owner, 14 Nov 2026), for
    /// Settings → Plan. <c>onSale</c> is false until the pack's Stripe price is configured.
    /// </summary>
    [HttpGet("packs")]
    [Authorize]
    public async Task<IActionResult> Packs([FromServices] OperationPacks packs, [FromServices] Microsoft.Extensions.Options.IOptions<StripeOptions> stripe, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        return Ok(new
        {
            // One pack for both since 9 Dec 2026 (the owner): the Ask Lilia credit packs pay for the connector too, and these
            // older operation packs are no longer sold. The row shows what is left of them; the Ask packs show in their own.
            balance = await packs.OperationBalanceAsync(userId, ct),
            onSale = false,
            priceCents = stripe.Value.OperationsPackUnitCents,
            perPack = OperationPacks.PerPack,
            maxPacks = OperationPacks.MaxPacks,
            tiers = new[]
            {
                new { fromPacks = 1, perPack = OperationPacks.OperationsFor(1) },
                new { fromPacks = 4, perPack = OperationPacks.OperationsFor(4) / 4 },
                new { fromPacks = 10, perPack = OperationPacks.OperationsFor(10) / 10 },
            },
        });
    }

    /// <summary>Start a Stripe Checkout for operation packs (1 to 20; the quantity can be changed on Stripe's page).</summary>
    [HttpPost("packs/checkout")]
    [Authorize]
    public async Task<IActionResult> PackCheckout([FromBody] PackCheckoutRequest req, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (req.Quantity is < 1 or > OperationPacks.MaxPacks)
            return BadRequest(new { error = "quantity_out_of_range", message = $"Choose 1 to {OperationPacks.MaxPacks} packs." });
        try
        {
            return Ok(new { url = await _billing.CreatePackCheckoutAsync(userId, req.Quantity, ct) });
        }
        catch (BillingException ex)
        {
            return StatusCode(503, new { error = "billing_unavailable", message = ex.Message });
        }
    }

    public record AskPackCheckoutRequest(string? Pack);

    /// <summary>
    /// Ask Lilia credit packs (the owner, 28 Nov 2026), for Settings → Plan and the Ask panel: the bought credits left
    /// and when the first of them expire, and the two packs with what they cost now (an offer price while it lasts)
    /// and normally. <c>onSale</c> is false until the packs' Stripe prices are configured.
    ///
    /// Since 29 Nov 2026 (the owner bought a pack and couldn't see his credits), on every plan, Beta and staff
    /// included: <c>owned</c>, one line per bought pack that still has credits and hasn't expired, in the order they
    /// are used (the one that expires first, first), each with the day it was bought, its credits, what is left, what
    /// was paid (absent on packs bought before the amount was kept) and its use-by date; and <c>unlimited</c>, true
    /// when the plan's Ask Lilia allowance has no monthly limit, so nothing is taken from these credits for now.
    /// </summary>
    [HttpGet("ask-packs")]
    [Authorize]
    public async Task<IActionResult> AskPacks([FromServices] IEntitlementService plans, [FromServices] Microsoft.Extensions.Options.IOptions<StripeOptions> stripe, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var o = stripe.Value.AskPacks;
        var now = DateTime.UtcNow;
        var usage = await plans.GetUsageAsync(userId, ct);
        var owned = await _db.AskCreditPacks.AsNoTracking()
            .Where(p => p.UserId == userId && p.ExpiresAt > now && p.Used < p.Credits)
            .OrderBy(p => p.ExpiresAt).ThenBy(p => p.CreatedAt)
            .Select(p => new { id = p.Id, pack = p.Pack, boughtAt = p.CreatedAt, credits = p.Credits, left = p.Credits - p.Used, amountCents = p.AmountPaid, currency = p.Currency, expiresAt = p.ExpiresAt })
            .ToListAsync(ct);
        object Pack(string id, AskPackOffer p)
        {
            var offer = o.OfferOn(p, now);
            return new { id, credits = p.Credits, priceCents = offer ? p.OfferCents : p.RegularCents, regularCents = p.RegularCents, offer = offer ? o.OfferName : null };
        }
        return Ok(new
        {
            balance = owned.Sum(p => p.left),
            expiresAt = owned.Count > 0 ? owned[0].expiresAt : (DateTime?)null,
            unlimited = usage?.Ask.Unlimited ?? false,
            owned,
            onSale = stripe.Value.IsConfigured && !string.IsNullOrEmpty(o.Small.PriceId) && !string.IsNullOrEmpty(o.Large.PriceId),
            expiryMonths = o.ExpiryMonths,
            packs = new[] { Pack("small", o.Small), Pack("large", o.Large) },
        });
    }

    /// <summary>Start a Stripe Checkout for one Ask Lilia credit pack.</summary>
    [HttpPost("ask-packs/checkout")]
    [Authorize]
    public async Task<IActionResult> AskPackCheckout([FromBody] AskPackCheckoutRequest req, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        if (req.Pack is not ("small" or "large"))
            return BadRequest(new { error = "unknown_pack", message = "Choose the small or the large pack." });
        try
        {
            return Ok(new { url = await _billing.CreateAskPackCheckoutAsync(userId, req.Pack, ct) });
        }
        catch (BillingException ex)
        {
            return StatusCode(503, new { error = "billing_unavailable", message = ex.Message });
        }
    }

    /// <summary>
    /// A credit pack purchase, for the page Stripe returns the buyer to (29 Nov 2026): the pack, what was paid, and
    /// <c>credited</c>, true once the webhook has added the credits; then also the credits the account has now
    /// (<c>balance</c>) and this pack's use-by date. The page asks every few seconds until <c>credited</c>.
    /// Only the buyer gets an answer: anyone else's session, or one that isn't a credit pack, is a 404. While Stripe
    /// can't be asked the answer is still 200, <c>credited: false</c> without the pack: the page waits.
    /// </summary>
    [HttpGet("ask-packs/purchase")]
    [Authorize]
    public async Task<IActionResult> AskPackPurchase([FromQuery] string? session, [FromServices] IEntitlementService plans, CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        // A Checkout session's id: cs_live_… or cs_test_…, letters, digits and underscores.
        if (string.IsNullOrEmpty(session) || session.Length > 255 || !session.StartsWith("cs_", StringComparison.Ordinal)
            || !session.All(c => char.IsAsciiLetterOrDigit(c) || c == '_'))
            return BadRequest(new { error = "unknown_session", message = "This isn't a payment's address." });
        var purchase = await _billing.GetAskPackPurchaseAsync(userId, session, ct);
        if (purchase is null) return NotFound(new { error = "unknown_session", message = "No credit pack purchase of yours has this address." });
        return Ok(new
        {
            pack = purchase.Pack,
            credits = purchase.Credits,
            amountCents = purchase.AmountCents,
            currency = purchase.Currency,
            credited = purchase.Credited,
            balance = purchase.Credited ? await plans.GetAskPackBalanceAsync(userId, ct) : (int?)null,
            useBy = purchase.UseBy,
        });
    }

    /// <summary>Open the Stripe customer portal to manage the membership.</summary>
    [HttpPost("portal")]
    [Authorize]
    public async Task<IActionResult> Portal(CancellationToken ct)
    {
        var userId = GetUserId();
        if (string.IsNullOrEmpty(userId)) return Unauthorized();

        try
        {
            var url = await _billing.CreatePortalSessionAsync(userId, ct);
            return Ok(new { url });
        }
        catch (BillingException ex)
        {
            return StatusCode(503, new { error = "billing_unavailable", message = ex.Message });
        }
    }

    /// <summary>
    /// Stripe subscription webhook. Anonymous — authenticated by the
    /// Stripe-Signature header, verified inside the billing service.
    /// 200 = handled / duplicate (Stripe stops retrying); 400 = signature
    /// failure; 500 = handler error (Stripe retries the delivery).
    /// </summary>
    [HttpPost("webhook")]
    [AllowAnonymous]
    public async Task<IActionResult> Webhook(CancellationToken ct)
    {
        // Re-read the raw body — the Stripe signature is over exact bytes.
        Request.EnableBuffering();
        using var reader = new StreamReader(Request.Body, Encoding.UTF8, leaveOpen: true);
        var payload = await reader.ReadToEndAsync(ct);
        Request.Body.Position = 0;

        var signature = Request.Headers["Stripe-Signature"].ToString();
        try
        {
            await _billing.HandleWebhookAsync(payload, signature, ct);
            return Ok(new { received = true });
        }
        catch (BillingException ex)
        {
            // Signature / config rejection — let Stripe retry.
            _logger.LogWarning("Stripe webhook rejected: {Message}", ex.Message);
            return BadRequest(new { error = "webhook_rejected" });
        }
        catch (Exception ex)
        {
            // Handler error — already logged + recorded on the stripe_events
            // row. 500 so Stripe retries the delivery.
            _logger.LogError(ex, "Stripe webhook handler error");
            return StatusCode(500, new { error = "handler_error" });
        }
    }

    /// <summary>The plan's caps as JSON, without one key.</summary>
    private static System.Text.Json.Nodes.JsonNode? WithoutKey(System.Text.Json.JsonDocument caps, params string[] keys)
    {
        var node = System.Text.Json.Nodes.JsonNode.Parse(caps.RootElement.GetRawText());
        if (node is System.Text.Json.Nodes.JsonObject o)
            foreach (var key in keys) o.Remove(key);
        return node;
    }
}
