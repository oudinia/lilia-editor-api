using System.Text.RegularExpressions;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>One email in a list: when, to whom (masked), what, through which provider, and whether it went through.</summary>
public sealed record EmailRow(
    long Id, DateTime At, string To, string? UserId, string Kind, string? TemplateKey, string Subject, string Provider,
    string Status, string? Error, bool Fallback, string TriggeredBy, string? MessageId);

/// <summary>The Emails page's line above the table: the last 30 days, sent and failed.</summary>
public sealed record EmailCounts(int Sent30d, int Failed30d);

/// <summary>
/// The emails Lilia sent (3 Dec 2026, the owner: "saving emails sent in db might help trace better"), read-only from
/// <c>email_log</c>, which the API's email gateway writes after each provider's answer (and
/// <c>lilia-docs/ops/email-log-record.py</c> for emails sent by hand). The rows hold no body, link, token, code or
/// document title; the lists mask addresses as the import reviews do (<c>man…@uni.example</c>).
/// </summary>
public sealed partial class AdminEmails(IDbContextFactory<LiliaDbContext> factory)
{
    public const string Sent = "sent";
    public const string Failed = "failed";

    /// <summary>The newest first, optionally of one kind (<c>account</c>, <c>notification</c>) or status (<c>sent</c>, <c>failed</c>).</summary>
    public async Task<IReadOnlyList<EmailRow>> ListAsync(string? kind = null, string? status = null, int take = 200, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.EmailLog.AsNoTracking();
        if (!string.IsNullOrEmpty(kind)) q = q.Where(e => e.Kind == kind);
        if (!string.IsNullOrEmpty(status)) q = q.Where(e => e.Status == status);
        var rows = await q.OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Take(take).ToListAsync(ct);
        return rows.Select(Row).ToList();
    }

    /// <summary>
    /// One account's emails, newest first: the rows matched to it, and rows to its current address that no account was
    /// matched to (an invitation sent before it signed up).
    /// </summary>
    public async Task<IReadOnlyList<EmailRow>> ForUserAsync(string userId, int take = 50, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var email = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync(ct);
        var address = email?.ToLower();
        var rows = await db.EmailLog.AsNoTracking()
            .Where(e => e.UserId == userId || (address != null && e.UserId == null && e.ToAddress.ToLower() == address))
            .OrderByDescending(e => e.CreatedAt).ThenByDescending(e => e.Id).Take(take).ToListAsync(ct);
        return rows.Select(Row).ToList();
    }

    public async Task<EmailCounts> CountsAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = nowUtc.AddDays(-30);
        var recent = db.EmailLog.AsNoTracking().Where(e => e.CreatedAt >= since);
        return new EmailCounts(await recent.CountAsync(e => e.Status == Sent, ct), await recent.CountAsync(e => e.Status == Failed, ct));
    }

    private static EmailRow Row(EmailLogEntry e) => new(
        e.Id, e.CreatedAt, Mask(e.ToAddress), e.UserId, e.Kind, e.TemplateKey, e.Subject, e.Provider, e.Status, MaskAll(e.Error),
        e.FallbackUsed, e.TriggeredBy, e.ProviderMessageId);

    /// <summary>
    /// An address as the console lists it (the import reviews' rule, ops/import-review.py): the first three characters of
    /// the local part, then <c>…@</c> and the domain. <c>manoj.k@srmap.edu.in</c> → <c>man…@srmap.edu.in</c>.
    /// </summary>
    public static string Mask(string? email)
    {
        if (string.IsNullOrWhiteSpace(email) || !email.Contains('@')) return "…";
        var at = email.LastIndexOf('@');
        var local = email[..at];
        return $"{(local.Length > 3 ? local[..3] : local)}…@{email[(at + 1)..]}";
    }

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}")]
    private static partial Regex Address();

    /// <summary>Every address in a text masked (a provider's error can quote the recipient).</summary>
    public static string? MaskAll(string? text) => text is null ? null : Address().Replace(text, m => Mask(m.Value));

    /// <summary>A status as a chip's words and class.</summary>
    public static (string Text, string Css) StatusChip(string status, bool fallback) => status switch
    {
        Sent when fallback => ("Sent (fallback)", "warn"),
        Sent => ("Sent", "ok"),
        _ => ("Failed", "bad"),
    };

    /// <summary>The kind in plain words, and the template when there is one: <c>Account · reset</c>.</summary>
    public static string KindName(string kind, string? template) =>
        (kind == "notification" ? "Notification" : kind == "account" ? "Account" : kind) + (template is { Length: > 0 } t ? $" · {t}" : "");
}
