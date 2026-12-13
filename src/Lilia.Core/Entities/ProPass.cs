namespace Lilia.Core.Entities;

/// <summary>
/// Pro for 12 months, paid once, no automatic renewal (the owner, 12 Dec 2026: €89, the "Thesis" offer; it replaces
/// the yearly subscription). One row per Checkout: written <see cref="Reserved"/> when the Checkout opens (for the
/// promotion, that row holds one of its seats until <see cref="ReservedUntil"/>), <see cref="Paid"/> when the webhook
/// grants the 12 months, <see cref="Released"/> when the Checkout expired unpaid. The months themselves live on the
/// account's <see cref="UserPlan"/> (its <c>EndsAt</c>); this row is the record of what was bought and paid.
/// </summary>
public class ProPass
{
    public const string Reserved = "reserved";
    public const string Paid = "paid";
    public const string Released = "released";

    public const string Regular = "regular";
    public const string PromotionOffer = "promotion";

    public Guid Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    /// <summary>regular (€89) or promotion (€49, first year, a promotion window's seat).</summary>
    public string Offer { get; set; } = Regular;
    /// <summary>The promotion window whose seat this is; null for the regular price.</summary>
    public Guid? PromotionId { get; set; }
    /// <summary>reserved | paid | released.</summary>
    public string Status { get; set; } = Reserved;
    /// <summary>The Checkout session; null for the moment between the seat's reservation and Stripe's answer.</summary>
    public string? StripeSessionId { get; set; }
    /// <summary>A reserved seat counts until then (the Checkout's own expiry, plus a margin).</summary>
    public DateTime? ReservedUntil { get; set; }
    /// <summary>What was paid, in the currency's smallest unit (8900 for €89), as Stripe says it.</summary>
    public long? AmountPaid { get; set; }
    public string? Currency { get; set; }
    /// <summary>The 12 months this payment gave: from the day paid, or from the end of the months already held.</summary>
    public DateTime? StartsAt { get; set; }
    public DateTime? EndsAt { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime? PaidAt { get; set; }

    public virtual User? User { get; set; }
    public virtual Promotion? Promotion { get; set; }
}
