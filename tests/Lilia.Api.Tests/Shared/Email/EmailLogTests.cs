using System.Net;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Services.Email;
using Lilia.Core.Entities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Shared.Email;

/// <summary>
/// The email log (3 Dec 2026, the owner: "saving emails sent in db might help trace better"): the gateway hands one record
/// per email to the log after the provider answered (sent, failed, sent through a fallback), recording can never make a
/// send fail or change its result, and nothing secret is recorded: no body, link, token, two-step code or document title.
/// </summary>
public class EmailLogTests
{
    private sealed class FakeProvider(string name, bool fails = false, string? id = null) : IEmailProvider
    {
        public int Calls;
        public string Name => name;
        public bool IsConfigured => true;
        public Task SendAsync(OutgoingEmail email, CancellationToken ct = default) => SendForIdAsync(email, ct);
        public Task<string?> SendForIdAsync(OutgoingEmail email, CancellationToken ct = default)
        {
            Calls++;
            if (fails) throw new InvalidOperationException($"{name} is down (see https://status.example/x?token=abcdefghijklmnopqrstuvwxyz)");
            return Task.FromResult(id);
        }
    }

    private sealed class Recorder : IEmailLog
    {
        public List<EmailLogEntry> Rows { get; } = [];
        public void Record(EmailLogEntry entry) => Rows.Add(entry);
    }

    private sealed class Throwing : IEmailLog
    {
        public int Calls;
        public void Record(EmailLogEntry entry)
        {
            Calls++;
            throw new InvalidOperationException("the log is broken");
        }
    }

    private static EmailGateway Gateway(EmailSettings s, IEmailLog log, params IEmailProvider[] providers) =>
        new(providers, s, NullLogger<EmailGateway>.Instance, log);

    private static OutgoingEmail Mail(EmailKind kind = EmailKind.Account) =>
        new("Ada@Lilia.test", "Hello", "<p>secret body</p>", "secret body", "owner@lilia.test", kind, TemplateKey: "welcome");

    [Fact]
    public async Task A_sent_email_is_one_row_with_the_provider_its_id_and_no_body()
    {
        var log = new Recorder();
        var g = Gateway(new EmailSettings { AccountRoute = "resend,smtp" }, log, new FakeProvider("resend", id: "re-msg-1"), new FakeProvider("smtp"));

        (await g.SendAsync(Mail())).Should().Be("resend");

        var row = log.Rows.Should().ContainSingle().Subject;
        row.Should().BeEquivalentTo(new
        {
            ToAddress = "Ada@Lilia.test", Kind = "account", TemplateKey = "welcome", Subject = "Hello", Provider = "resend",
            ProviderMessageId = "re-msg-1", Status = "sent", Error = (string?)null, ReplyTo = "owner@lilia.test",
            TriggeredBy = "system", Route = "resend,smtp", Attempts = 1, FallbackUsed = false,
        });
        row.DurationMs.Should().NotBeNull();
        row.CreatedAt.Kind.Should().Be(DateTimeKind.Utc);
        string.Join("|", typeof(EmailLogEntry).GetProperties().Select(p => p.GetValue(row)?.ToString())).Should().NotContain("secret body");
    }

    [Fact]
    public async Task A_fallback_is_one_row_naming_the_provider_that_sent_it_and_why_the_first_failed()
    {
        var log = new Recorder();
        var g = Gateway(new EmailSettings { AccountRoute = "resend,smtp" }, log, new FakeProvider("resend", fails: true), new FakeProvider("smtp"));

        (await g.SendAsync(Mail())).Should().Be("smtp");

        var row = log.Rows.Should().ContainSingle().Subject;
        row.Provider.Should().Be("smtp");
        row.Status.Should().Be("sent");
        row.FallbackUsed.Should().BeTrue();
        row.Attempts.Should().Be(2);
        row.Error.Should().StartWith("resend: resend is down").And.Contain("[link]").And.NotContain("token").And.NotContain("abcdefghij");
    }

    [Fact]
    public async Task A_failed_email_is_a_failed_row_and_the_caller_still_hears_about_it()
    {
        var log = new Recorder();
        var g = Gateway(new EmailSettings { NotificationRoute = "resend,smtp,unknown" }, log,
            new FakeProvider("resend", fails: true), new FakeProvider("smtp", fails: true));

        var act = () => g.SendAsync(Mail(EmailKind.Notification));
        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("resend,smtp,unknown");

        var row = log.Rows.Should().ContainSingle().Subject;
        row.Status.Should().Be("failed");
        row.Kind.Should().Be("notification");
        row.Provider.Should().Be("smtp", "the last provider tried");
        row.FallbackUsed.Should().BeFalse();
        row.Error.Should().Contain("resend: resend is down").And.Contain("smtp: smtp is down").And.Contain("unknown: unknown provider");
    }

    [Fact]
    public async Task With_no_provider_to_try_the_row_says_none()
    {
        var log = new Recorder();
        var g = Gateway(new EmailSettings { AccountRoute = "resend" }, log);
        await ((Func<Task>)(() => g.SendAsync(Mail()))).Should().ThrowAsync<InvalidOperationException>();
        log.Rows.Should().ContainSingle().Which.Should().BeEquivalentTo(new { Provider = "none", Status = "failed", Attempts = 0 });
    }

    [Fact]
    public async Task A_broken_log_never_fails_a_send_nor_changes_a_failure()
    {
        var log = new Throwing();
        var resend = new FakeProvider("resend", id: "x");
        var ok = Gateway(new EmailSettings { AccountRoute = "resend" }, log, resend);
        (await ok.SendAsync(Mail())).Should().Be("resend");
        resend.Calls.Should().Be(1, "sent once, not retried because the record failed");

        var failing = Gateway(new EmailSettings { AccountRoute = "resend" }, log, new FakeProvider("resend", fails: true));
        var act = () => failing.SendAsync(Mail());
        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().StartWith("Email not sent", "the send's own error, not the log's");
        log.Calls.Should().Be(2);
    }

    [Fact]
    public void A_full_queue_drops_the_record_without_waiting()
    {
        var queue = new EmailLogQueue(NullLogger<EmailLogQueue>.Instance);
        for (var i = 0; i < EmailLogQueue.Capacity; i++) queue.Record(new EmailLogEntry { ToAddress = "a@b.c" });
        var started = DateTime.UtcNow;
        queue.Record(new EmailLogEntry { ToAddress = "a@b.c" });
        (DateTime.UtcNow - started).Should().BeLessThan(TimeSpan.FromSeconds(1));
        queue.Dropped.Should().Be(1);
    }

    // ── Never a link, a token, a code or a title ────────────────────────────────────────────────────────────────

    private static (EmailService Service, Recorder Log) Service()
    {
        var log = new Recorder();
        var settings = new EmailSettings { AccountRoute = "resend", NotificationRoute = "resend" };
        return (new EmailService(settings, NullLogger<EmailService>.Instance, Gateway(settings, log, new FakeProvider("resend"))), log);
    }

    private static string Everything(EmailLogEntry row) =>
        string.Join("|", typeof(EmailLogEntry).GetProperties().Select(p => p.GetValue(row)?.ToString()));

    [Fact]
    public async Task A_password_reset_is_recorded_without_its_link_or_token()
    {
        var (service, log) = Service();
        const string token = "DOXsC9VOhqGnUW3hW8eX1Klm-resetToken_abc";
        await service.SendStytchPasswordResetAsync("ada@lilia.test", $"https://editor.liliaeditor.com/auth/callback?stytch_token_type=magic_links&token={token}&intent=password_reset", "en");
        await service.SendStytchMagicLinkLoginAsync("ada@lilia.test", $"https://editor.liliaeditor.com/auth/callback?token={token}", "fr");
        await service.SendStytchVerificationAsync("ada@lilia.test", $"https://editor.liliaeditor.com/auth/callback?token={token}&intent=verify", "es");

        log.Rows.Select(r => r.TemplateKey).Should().Equal("reset", "signin", "verify");
        log.Rows[0].Subject.Should().Be("Reset your Lilia password");
        foreach (var row in log.Rows)
            Everything(row).Should().NotContain(token).And.NotContain("token=").And.NotContain("http").And.NotContain("callback");
    }

    [Fact]
    public async Task A_two_step_code_and_a_document_title_never_reach_the_log()
    {
        var (service, log) = Service();
        await service.SendTwoStepCodeAsync("ada@lilia.test", "482913", "en");
        await service.SendDocumentSharedAsync("ben@lilia.test", new EmailActor("Nadia Benali", "nadia@lilia.test"), "My secret thesis", "editor",
            "https://editor.liliaeditor.com/d/1", "en");
        await service.SendAskCreditsReceiptAsync("ada@lilia.test", "en", 250, 399, "eur", 250, DateTime.UtcNow.AddYears(1));

        log.Rows[0].Subject.Should().Be("Your Lilia sign-in code: [code]");
        log.Rows[1].Subject.Should().Be("Nadia Benali shared “[doc_title]” with you");
        log.Rows[1].Kind.Should().Be("notification");
        log.Rows[2].Subject.Should().Be("Your Ask Lilia credits: 250 added");
        string.Join("||", log.Rows.Select(Everything)).Should().NotContain("482913").And.NotContain("secret thesis").And.NotContain("/d/1");
    }

    [Fact]
    public async Task A_free_text_subject_is_cleaned_of_links_tokens_and_codes()
    {
        var (service, log) = Service();
        await service.SendAccountEmailAsync("ada@lilia.test", "Your code 123456 — https://x.example/a?t=abc re_AbCdEfGhIjKlMnOpQrStUv", "<p>x</p>");
        log.Rows.Should().ContainSingle().Which.Subject.Should().Be("Your code [number] — [link] [hidden]");
    }

    [Theory]
    [InlineData("Bearer abc.def.ghi failed", "[hidden] failed")]
    [InlineData("Resend refused the email: 422 {\"message\":\"Invalid `to` field\"}", "Resend refused the email: 422 {\"message\":\"Invalid `to` field\"}")]
    [InlineData("see www.example.com/x", "see [link]")]
    public void Errors_are_cleaned_too(string raw, string stored) => EmailLogSafety.Error(raw).Should().Be(stored);

    [Fact]
    public void A_long_error_is_cut()
    {
        EmailLogSafety.Error(new string('a', 10) + " " + string.Join(" ", Enumerable.Repeat("word", 200)))!.Length.Should().Be(EmailLogSafety.ErrorMax);
    }

    // ── Resend's id ─────────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("{\"id\":\"49a3999c-0ce1-4ea6-ab68-afcd6dc2e794\"}", "49a3999c-0ce1-4ea6-ab68-afcd6dc2e794")]
    [InlineData("{}", null)]
    [InlineData("not json", null)]
    [InlineData("[1]", null)]
    public async Task Resend_s_id_is_read_from_its_answer_and_anything_else_is_no_id(string body, string? id)
    {
        using var res = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) };
        (await ResendEmailProvider.MessageIdAsync(res, default)).Should().Be(id);
    }
}
