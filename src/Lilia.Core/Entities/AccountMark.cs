namespace Lilia.Core.Entities;

/// <summary>
/// The operator's own word on an account, over the admin console's rule (account_marks, 29 Nov 2026): "real" or
/// "test". The rule guesses from the email address (Lilia's own domains, the launch bot's mailbox, the owner's
/// names) and from the staff list; a mark wins over it, so the owner's own account can count as real and a tester
/// on a personal address as test. One row per account at most; no row = the rule decides. Only the admin console
/// reads it: the API's behaviour doesn't depend on it.
/// </summary>
public class AccountMark
{
    public const string Real = "real";
    public const string Test = "test";

    public string UserId { get; set; } = string.Empty;

    /// <summary>real | test.</summary>
    public string Kind { get; set; } = Test;

    /// <summary>The operator who set it (the action and its reason are in admin_actions).</summary>
    public string AdminEmail { get; set; } = string.Empty;

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}
