using System.Net;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Admin.Data;
using Lilia.Core.Entities;
using Xunit;

namespace Lilia.Admin.Tests;

/// <summary>
/// Emails sent (3 Dec 2026, the owner: "saving emails sent in db might help trace better"): the account page's "Emails
/// sent" (its rows and those to its address before an account matched it; the empty state) and the Emails page (newest
/// first, masked addresses, failed only, by kind). Read-only, from email_log.
/// </summary>
[Collection("Admin")]
public sealed class AdminEmailsTests(AdminFixture fx)
{
    private HttpClient Client() => fx.Client(AdminFixture.Token(AdminFixture.AdminEmail));

    private async Task<(string Id, string Email)> SeedUserAsync(string local)
    {
        var id = $"user-live-em-{Guid.NewGuid():N}"[..30];
        var email = $"{local}.{Guid.NewGuid():N}"[..(local.Length + 9)] + "@uni.example";
        await using var db = fx.CreateDbContext();
        db.Users.Add(new User { Id = id, Email = email, Name = "Mail Test", CreatedAt = DateTime.UtcNow.AddDays(-3), UpdatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
        return (id, email);
    }

    private async Task SeedEmailsAsync(params EmailLogEntry[] rows)
    {
        await using var db = fx.CreateDbContext();
        db.EmailLog.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private static EmailLogEntry Mail(string to, string? userId, DateTime at, string template, string subject, string kind = "account",
        string status = "sent", string provider = "resend", bool fallback = false, string? error = null, string by = "system") => new()
    {
        CreatedAt = at, UserId = userId, ToAddress = to, Kind = kind, TemplateKey = template, Subject = subject, Provider = provider,
        Status = status, FallbackUsed = fallback, Error = error, TriggeredBy = by, Route = "resend,smtp", Attempts = fallback ? 2 : 1,
    };

    private static string Decoded(string html) => WebUtility.HtmlDecode(html);

    [Fact]
    public async Task The_account_page_lists_its_emails_newest_first_and_an_account_without_any_says_so()
    {
        var (id, email) = await SeedUserAsync("manoj");
        var now = DateTime.UtcNow;
        await SeedEmailsAsync(
            Mail(email, id, now.AddHours(-3), "verify", "Confirm your email for Lilia"),
            Mail(email.ToUpperInvariant(), null, now.AddDays(-2), "invitation", "Nadia invited you to “[doc_title]”", kind: "notification", provider: "smtp"),
            Mail(email, id, now.AddMinutes(-5), "reset", "Reset your Lilia password", status: "failed", provider: "smtp", error: "resend: 422; smtp: down"),
            Mail($"someone-else-{Guid.NewGuid():N}@example.org", null, now, "welcome", "Welcome to Lilia"));

        var page = Decoded(await Client().GetStringAsync($"/users/{id}"));
        page.Should().Contain("<h2>Emails sent</h2>").And.MatchRegex("data-testid=\"admin-user-emails\"");
        var rows = Regex.Matches(page, "<tr data-testid=\"admin-user-email-row\"[^>]*>.*?</tr>", RegexOptions.Singleline).Select(m => m.Value).ToList();
        rows.Should().HaveCount(3, "its two rows and the invitation to its address from before it had an account");
        rows[0].Should().Contain("Account · reset").And.Contain("Reset your Lilia password").And.Contain(">Failed<").And.Contain("smtp");
        rows[1].Should().Contain("Account · verify").And.Contain(">Sent<").And.Contain("resend");
        rows[2].Should().Contain("Notification · invitation").And.Contain("“[doc_title]”");
        page.Should().NotContain("Welcome to Lilia");

        var (empty, _) = await SeedUserAsync("quiet");
        var none = Decoded(await Client().GetStringAsync($"/users/{empty}"));
        none.Should().Contain("data-testid=\"admin-user-emails-empty\"").And.NotContain("data-testid=\"admin-user-emails\"");
    }

    [Fact]
    public async Task The_emails_page_masks_addresses_and_filters_failed_and_by_kind()
    {
        var (id, email) = await SeedUserAsync("hacene");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var now = DateTime.UtcNow.AddSeconds(30);   // newer than the other tests' rows, so on the first page
        await SeedEmailsAsync(
            Mail(email, id, now, "welcome", $"Welcome {tag}"),
            Mail(email, id, now.AddSeconds(-1), "shared", $"Shared {tag}", kind: "notification", provider: "smtp"),
            Mail(email, id, now.AddSeconds(-2), "export", $"Export {tag}", status: "failed", provider: "smtp", error: $"smtp: 550 <{email}> rejected"),
            Mail(email, id, now.AddSeconds(-3), "reset", $"Reset {tag}", provider: "smtp", fallback: true, error: "resend: timeout"),
            Mail(email, id, now.AddSeconds(-4), "", $"Manual {tag}", provider: "resend", by: "manual"));

        var all = Decoded(await Client().GetStringAsync("/emails"));
        all.Should().Contain("data-testid=\"admin-nav-emails\"").And.MatchRegex("data-testid=\"admin-nav-current\"[^>]*>Emails<");
        all.Should().Contain("Welcome " + tag).And.Contain("Shared " + tag).And.Contain("Export " + tag).And.Contain("Manual " + tag);
        all.Should().NotContain(email, "addresses are masked, in the To column and in errors");
        all.Should().Contain("hac…@uni.example").And.Contain("smtp: 550 <hac…@uni.example> rejected");
        all.Should().Contain(">Sent (fallback)<").And.Contain("resend · manual");
        var mine = Regex.Matches(all, "data-email-id=\"\\d+\"[^>]*>.*?</tr>", RegexOptions.Singleline).Select(m => m.Value).Where(r => r.Contains(tag)).ToList();
        mine.Select(r => Regex.Match(r, "(Welcome|Shared|Export|Reset|Manual) " + tag).Groups[1].Value).Should().Equal("Welcome", "Shared", "Export", "Reset", "Manual");
        mine[0].Should().Contain($"href=\"users/{id}\"");

        var failed = Decoded(await Client().GetStringAsync("/emails?show=failed"));
        failed.Should().Contain("Export " + tag).And.NotContain("Welcome " + tag).And.NotContain("Reset " + tag, "a fallback that sent it is not a failure");
        Regex.Matches(failed, "data-status=\"(\\w+)\"").Select(m => m.Groups[1].Value).Should().OnlyContain(s => s == "failed");

        var notifications = Decoded(await Client().GetStringAsync("/emails?kind=notification"));
        notifications.Should().Contain("Shared " + tag).And.NotContain("Welcome " + tag);
    }

    [Fact]
    public async Task With_no_email_matching_the_page_says_so()
    {
        // No test here records a failed notification: the filter matches nothing.
        var page = Decoded(await Client().GetStringAsync("/emails?show=failed&kind=notification"));
        page.Should().Contain("data-testid=\"admin-emails-empty\"").And.Contain("No email matches the filter.").And.NotContain("data-testid=\"admin-emails\"");
        page.Should().Contain("in the last 30 days");
    }

    [Theory]
    [InlineData("manoj.k@srmap.edu.in", "man…@srmap.edu.in")]
    [InlineData("al@x.org", "al…@x.org")]
    [InlineData("", "…")]
    [InlineData("not-an-address", "…")]
    public void Addresses_are_masked_like_the_import_reviews(string email, string masked) => AdminEmails.Mask(email).Should().Be(masked);
}
