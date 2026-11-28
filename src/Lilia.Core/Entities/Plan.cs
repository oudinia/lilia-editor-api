using System.Text.Json;

namespace Lilia.Core.Entities;

/// <summary>
/// Subscription plan / tier definition. One row per SKU. Caps + Features
/// are jsonb for flexibility — the entitlement service reads them when
/// enforcing quotas, the frontend reads them for pricing tables.
///
/// Mutating a Plan row changes the offering for everyone on that plan —
/// typically done via seed data in a migration, not at runtime.
/// </summary>
public class Plan
{
    public Guid Id { get; set; }

    /// <summary>Stable identifier for code. CHECK-constrained in the DB.</summary>
    public string Slug { get; set; } = string.Empty;    // free | beta | student | pro | pro_plus | team | epub | compliance_pro | enterprise

    public string DisplayName { get; set; } = string.Empty;

    /// <summary>USD monthly price. Null = free or custom-quoted.</summary>
    public decimal? MonthlyPrice { get; set; }
    public decimal? YearlyPrice { get; set; }

    /// <summary>
    /// Stripe linkage — set once the plan's Product/Prices exist in
    /// Stripe. Null on free / not-yet-wired plans. The billing webhook
    /// maps an incoming Stripe price id back to a Plan via the two
    /// price-id columns.
    /// </summary>
    public string? StripeProductId { get; set; }
    public string? StripeMonthlyPriceId { get; set; }
    public string? StripeYearlyPriceId { get; set; }

    /// <summary>
    /// Resource caps. Shape:
    ///   { "maxDocs": 3, "maxImportsPerMonth": 1, "aiCreditsPerMonth": 0,
    ///     "maxTeamSeats": 0, "maxAssetsPerDoc": 20 }
    /// -1 in any slot means "unlimited".
    /// </summary>
    public JsonDocument Caps { get; set; } = JsonDocument.Parse("{}");

    /// <summary>
    /// Feature keys this plan grants. Used for nav-sidebar filtering and
    /// [RequireFeature] attribute checks.
    /// Example: ["editor","export_latex","export_pdf","ai","team","api_access"].
    /// </summary>
    public JsonDocument Features { get; set; } = JsonDocument.Parse("[]");

    public bool IsActive { get; set; } = true;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    public virtual ICollection<UserPlan> UserPlans { get; set; } = new List<UserPlan>();

    /// <summary>
    /// The AI model tier a plan unlocks (<c>ai_models.min_membership</c>): Pro Plus is Pro with a larger
    /// Ask Lilia allowance (4 Nov 2026); anything without a paid tier is free.
    /// </summary>
    public static string ModelTier(string? slug) => slug?.ToLowerInvariant() switch
    {
        "pro" => "pro",
        // Pro Plus unlocks the top rank (29 Nov 2026, the owner: Pro Plus answers on Opus 5.5, which Pro can't pick).
        "pro_plus" or "team" => "team",
        _ => "free",
    };
}
