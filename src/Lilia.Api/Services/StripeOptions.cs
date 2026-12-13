namespace Lilia.Api.Services;

/// <summary>
/// Stripe configuration, bound from the <c>Stripe</c> config section.
/// Secrets come from user-secrets (local) or DO env vars (prod):
/// <c>Stripe__SecretKey</c>, <c>Stripe__WebhookSecret</c>.
///
/// An empty <see cref="SecretKey"/> means billing is not configured —
/// the checkout/portal endpoints return a clear 503 rather than crash,
/// so the API runs fine before Stripe is wired up.
/// </summary>
public class StripeOptions
{
    public string SecretKey { get; set; } = "";
    public string WebhookSecret { get; set; } = "";

    /// <summary>Stripe Checkout redirect targets. Stripe appends the
    /// session id to the success URL when it contains {CHECKOUT_SESSION_ID}.</summary>
    public string CheckoutSuccessUrl { get; set; } = "https://editor.liliaeditor.com/billing/success";
    public string CheckoutCancelUrl { get; set; } = "https://editor.liliaeditor.com/billing/cancel";

    /// <summary>Where the Stripe billing portal returns the user.</summary>
    public string PortalReturnUrl { get; set; } = "https://editor.liliaeditor.com/settings/billing";

    /// <summary>
    /// The "Lilia operations pack" one-time price (the owner, 14 Nov 2026: €5 for 300 operations; Lilia adds the bonus),
    /// set by ops/stripe-prices.sh or <c>Stripe__OperationsPackPriceId</c>. Empty: packs aren't on sale yet.
    /// </summary>
    public string OperationsPackPriceId { get; set; } = "";

    /// <summary>The pack's price in cents: the count of packs paid for is the subtotal over it.</summary>
    public long OperationsPackUnitCents { get; set; } = 500;

    /// <summary>Where a pack purchase returns the author: Settings → Plan (its address is /settings/billing), which shows the new balance.</summary>
    public string PacksSuccessUrl { get; set; } = "https://editor.liliaeditor.com/settings/billing?packs=bought";
    public string PacksCancelUrl { get; set; } = "https://editor.liliaeditor.com/settings/billing";

    /// <summary>Ask Lilia credit packs (the owner, 28 Nov 2026): two one-time prices, each with an optional offer price.</summary>
    public AskPackOptions AskPacks { get; set; } = new();

    /// <summary>Pro for 12 months, paid once (the owner, 12 Dec 2026): the regular price and the promotion's.</summary>
    public ProPassOptions ProPass { get; set; } = new();

    public bool IsConfigured => !string.IsNullOrWhiteSpace(SecretKey);
}

/// <summary>
/// Ask Lilia credit packs: small (250 credits, €5) and large (600 credits, €10), bought once, valid
/// <see cref="ExpiryMonths"/> months, used after the month's allowance (the owner, 28 Nov 2026). An offer (Black
/// Friday 2026: €3.99 and €8) applies while <see cref="OfferUntil"/> is in the future and a pack has an offer price.
/// The price ids are set on the server (<c>Stripe__AskPacks__Small__PriceId</c>…); without them packs aren't on sale.
/// </summary>
public class AskPackOptions
{
    public AskPackOffer Small { get; set; } = new() { Credits = 250, RegularCents = 500 };
    public AskPackOffer Large { get; set; } = new() { Credits = 600, RegularCents = 1000 };
    public int ExpiryMonths { get; set; } = 12;
    /// <summary>The offer's name, as the interface is told it (e.g. black_friday_2026).</summary>
    public string OfferName { get; set; } = "";
    /// <summary>The offer ends at this moment (UTC); null: no offer.</summary>
    public DateTime? OfferUntil { get; set; }
    /// <summary>
    /// Where a paid pack returns the buyer: the confirmation page (29 Nov 2026), which waits for the credits and then
    /// shows them. Stripe replaces <c>{CHECKOUT_SESSION_ID}</c> with the session's id; without it the page can't say
    /// which purchase it confirms. Set on a server as <c>Stripe__AskPacks__SuccessUrl</c>.
    /// </summary>
    public string SuccessUrl { get; set; } = "https://editor.liliaeditor.com/billing/credits?session={CHECKOUT_SESSION_ID}";
    public string CancelUrl { get; set; } = "https://editor.liliaeditor.com/settings/billing";

    public AskPackOffer? Get(string? pack) => pack switch { "small" => Small, "large" => Large, _ => null };

    /// <summary>The offer applies to this pack now.</summary>
    public bool OfferOn(AskPackOffer pack, DateTime now) =>
        OfferUntil is { } until && now < until && !string.IsNullOrEmpty(pack.OfferPriceId) && pack.OfferCents > 0;
}

public class AskPackOffer
{
    public int Credits { get; set; }
    public string PriceId { get; set; } = "";
    public long RegularCents { get; set; }
    public string OfferPriceId { get; set; } = "";
    public long OfferCents { get; set; }
}

/// <summary>
/// Pro for 12 months, one payment, no automatic renewal (the owner, 12 Dec 2026: €89, the "Thesis" offer, in place of
/// the yearly subscription), and its first-year promotion (€49 to the first buyers of a promotion window an admin sets).
/// Both are one-time Stripe prices set on the server: <c>Stripe__ProPass__PriceId</c> and
/// <c>Stripe__ProPass__PromotionPriceId</c>. Two currencies, the same numbers (the owner, 13 Dec 2026): buyers in the
/// United States pay $89 and $49, everyone else €89 and €49. Each price is in euros with a USD option
/// (<c>currency_options</c>), and the server picks the currency for each Checkout (<see cref="ProPassCurrency"/>). Without the first the pass isn't on sale; without the second no promotion
/// shows, whatever the windows say. The cents are what the app shows, and must match the Stripe prices.
/// </summary>
public class ProPassOptions
{
    public string PriceId { get; set; } = "";
    public long RegularCents { get; set; } = 8900;
    public string PromotionPriceId { get; set; } = "";
    public long PromotionCents { get; set; } = 4900;
    /// <summary>The prices' base currency, as Stripe writes it: the app's prices are in euros (18 Nov 2026).</summary>
    public string Currency { get; set; } = "eur";
    /// <summary>The same prices' USD option, in cents (13 Dec 2026): $89 and $49.</summary>
    public long RegularCentsUsd { get; set; } = 8900;
    public long PromotionCentsUsd { get; set; } = 4900;

    /// <summary>The price of an offer in a currency the passes are sold in; null for any other currency.</summary>
    public long? CentsFor(string? currency, bool promotion) => currency?.ToLowerInvariant() switch
    {
        "usd" => promotion ? PromotionCentsUsd : RegularCentsUsd,
        var c when c == Currency.ToLowerInvariant() => promotion ? PromotionCents : RegularCents,
        _ => null,
    };
    public int Months { get; set; } = 12;
    /// <summary>
    /// Where a paid pass returns the buyer: the page that waits for the plan to change (the subscription's own). Set on
    /// a server as <c>Stripe__ProPass__SuccessUrl</c>.
    /// </summary>
    public string SuccessUrl { get; set; } = "https://editor.liliaeditor.com/billing/success";
    public string CancelUrl { get; set; } = "https://editor.liliaeditor.com/billing/cancel";

    public bool OnSale(StripeOptions stripe) => stripe.IsConfigured && !string.IsNullOrWhiteSpace(PriceId);
    public bool PromotionOnSale(StripeOptions stripe) => OnSale(stripe) && !string.IsNullOrWhiteSpace(PromotionPriceId) && PromotionCents > 0;
}

/// <summary>
/// Which currency a buyer of the 12-month pass pays in (the owner, 13 Dec 2026: US buyers in dollars, everyone else in
/// euros, the same numbers). The server decides, from the request: Cloudflare's <c>CF-IPCountry</c> header when present
/// (production's traffic comes through Cloudflare), else the first language of <c>Accept-Language</c> naming the
/// United States (<c>en-US</c>, <c>es-US</c>). The same rule prices the page and opens the Checkout, so the buyer pays
/// what the page showed.
/// </summary>
public static class ProPassCurrency
{
    public const string Usd = "usd";

    public static string For(Microsoft.AspNetCore.Http.HttpRequest request, ProPassOptions options)
    {
        var country = request.Headers["CF-IPCountry"].ToString().Trim();
        if (country.Length == 2 && country != "XX" && country != "T1")
            return string.Equals(country, "US", StringComparison.OrdinalIgnoreCase) ? Usd : options.Currency.ToLowerInvariant();
        var first = request.Headers.AcceptLanguage.ToString().Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault()?.Split(';')[0].Trim();
        return first is not null && first.EndsWith("-US", StringComparison.OrdinalIgnoreCase) ? Usd : options.Currency.ToLowerInvariant();
    }
}
