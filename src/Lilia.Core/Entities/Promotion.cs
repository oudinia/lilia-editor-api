namespace Lilia.Core.Entities;

/// <summary>
/// A promotion window for the 12-month Pro pass (the owner, 12 Dec 2026): from <see cref="StartsAt"/> to
/// <see cref="EndsAt"/> the pass costs the promotion price (€49, set with its Stripe price on the server) to the first
/// <see cref="Seats"/> buyers, whose first year has <see cref="AiCreditsPerMonth"/> Ask Lilia credits a month instead
/// of Pro's. Set by an admin in the admin console, never by a deploy; there is no window by default (the owner: the
/// promotion starts once the accessibility work is live). His windows: Christmas–New Year, April–May, September,
/// Black Friday.
/// </summary>
public class Promotion
{
    public Guid Id { get; set; }
    /// <summary>The window's name, for the admin and the logs (e.g. "Christmas 2026").</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>The first moment of the window (UTC).</summary>
    public DateTime StartsAt { get; set; }
    /// <summary>The moment the window closes (UTC, exclusive).</summary>
    public DateTime EndsAt { get; set; }
    /// <summary>How many passes sell at the promotion price in this window (100).</summary>
    public int Seats { get; set; } = 100;
    /// <summary>The promotion year's Ask Lilia credits a month (400; Pro has 500).</summary>
    public int AiCreditsPerMonth { get; set; } = 400;
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
