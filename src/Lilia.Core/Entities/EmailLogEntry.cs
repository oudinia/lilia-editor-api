namespace Lilia.Core.Entities;

/// <summary>
/// One email Lilia sent, or tried to send (3 Dec 2026, the owner: "saving emails sent in db might help trace better"):
/// to whom, when, what kind, which provider took it and whether it went through. Written by the API's email gateway
/// after the provider answered, through a bounded queue and a background writer, so recording never slows or fails an
/// email; emails sent by hand straight to Resend are added with <c>lilia-docs/ops/email-log-record.py</c>.
///
/// <para>One row per email: when the first provider of a route fails and the next one sends it, the row names the one
/// that sent it, <see cref="FallbackUsed"/> is true and <see cref="Error"/> keeps the first one's failure; when none
/// could, the row is <c>failed</c> with the last provider tried.</para>
///
/// <para>What a row never holds: the body, any link or token (sign-in, reset, confirmation, magic links), a two-step
/// code, a document's title. <see cref="Subject"/> is the template's subject with only harmless values filled in
/// (<c>[doc_title]</c> stays a placeholder, the code is never there), and any subject or error is cleaned of links
/// and token-like strings before it is stored. Kept 180 days by default (<c>EmailLog:RetentionDays</c>); erasing an
/// account deletes its rows.</para>
/// </summary>
public class EmailLogEntry
{
    public long Id { get; set; }

    /// <summary>When the provider answered (or the last one failed), UTC.</summary>
    public DateTime CreatedAt { get; set; }

    /// <summary>The account the address belongs to when the email was recorded; null for an address without one.</summary>
    public string? UserId { get; set; }

    public string ToAddress { get; set; } = string.Empty;

    /// <summary><c>account</c> | <c>notification</c>: the gateway's kind, which decides the route.</summary>
    public string Kind { get; set; } = "account";

    /// <summary>The template (<c>verify</c>, <c>reset</c>, <c>shared</c>…), when the email came from one.</summary>
    public string? TemplateKey { get; set; }

    /// <summary>A safe subject: see the class's remarks.</summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary><c>resend</c> | <c>smtp</c> | <c>noop</c> | <c>manual</c>, or <c>none</c> when no provider could be tried.</summary>
    public string Provider { get; set; } = string.Empty;

    /// <summary>Resend's id for the email, when it gave one (to look it up in Resend's dashboard).</summary>
    public string? ProviderMessageId { get; set; }

    /// <summary><c>sent</c> | <c>failed</c>.</summary>
    public string Status { get; set; } = "sent";

    /// <summary>Short, cleaned: why a provider failed (the earlier one's, when a fallback sent it).</summary>
    public string? Error { get; set; }

    public string? ReplyTo { get; set; }

    /// <summary><c>system</c> | <c>admin:&lt;email&gt;</c> | <c>script</c> | <c>manual</c>.</summary>
    public string TriggeredBy { get; set; } = "system";

    /// <summary>The route as configured for the kind, e.g. <c>resend,smtp</c>.</summary>
    public string? Route { get; set; }

    /// <summary>How many providers were actually tried (skipped, unconfigured ones are not counted).</summary>
    public int Attempts { get; set; }

    /// <summary>True when a provider other than the route's first sent it.</summary>
    public bool FallbackUsed { get; set; }

    /// <summary>From the first attempt to the provider's answer.</summary>
    public int? DurationMs { get; set; }
}
