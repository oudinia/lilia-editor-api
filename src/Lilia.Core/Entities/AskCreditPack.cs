namespace Lilia.Core.Entities;

/// <summary>
/// A pack of Ask Lilia credits bought once (the owner, 28 Nov 2026: 250 or 600 credits, used after the month's
/// allowance, valid 12 months). One row per paid Stripe Checkout session; <see cref="Used"/> grows as answers draw
/// on it, the pack that expires first being used first. What is left is <c>Credits - Used</c> until
/// <see cref="ExpiresAt"/>.
/// </summary>
public class AskCreditPack
{
    public const string Small = "small";
    public const string Large = "large";

    public Guid Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    /// <summary>small or large.</summary>
    public string Pack { get; set; } = Small;
    public int Credits { get; set; }
    public int Used { get; set; }
    /// <summary>The Checkout session that paid for it: a session credits once.</summary>
    public string StripeSessionId { get; set; } = string.Empty;
    /// <summary>
    /// What was paid, in the currency's smallest unit (399 for €3.99), as the Checkout session says it. Null on the
    /// packs bought before it was kept (29 Nov 2026): Settings → Plan shows a dash for those.
    /// </summary>
    public long? AmountPaid { get; set; }
    /// <summary>The currency paid in, as Stripe writes it ("eur"); null with <see cref="AmountPaid"/>.</summary>
    public string? Currency { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ExpiresAt { get; set; }

    public virtual User? User { get; set; }
}
