using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.Platform;
using Lilia.Api.Services;
using Lilia.Api.Services.Email;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.Platform;

/// <summary>
/// The support form (launch-bot #308, 4 Dec 2026): <c>POST /api/feedback</c> keeps saving the admin Feedback row and
/// now also emails support@liliaeditor.com through the email gateway (so it lands in email_log), Reply-To the person.
/// Signed out, a reply email is required; 5 messages in 10 minutes per account or address, then a readable 429; a bot
/// filling the hidden field gets a thank-you and nothing else; no IP address on the row.
/// </summary>
public class SupportFormTests : IntegrationTestBase, IDisposable
{
    private sealed class Outbox : IEmailProvider
    {
        public List<OutgoingEmail> Sent { get; } = [];
        public string Name => "smtp";
        public bool IsConfigured => true;
        public Task SendAsync(OutgoingEmail email, CancellationToken ct = default)
        {
            lock (Sent) Sent.Add(email);
            return Task.CompletedTask;
        }
        public List<OutgoingEmail> Support() { lock (Sent) return Sent.Where(e => e.TemplateKey == "support").ToList(); }
    }

    private readonly Outbox _outbox = new();
    private readonly WebApplicationFactory<Program> _factory;

    public SupportFormTests(TestDatabaseFixture fixture) : base(fixture)
    {
        _factory = fixture.Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.RemoveAll<EmailGateway>();
            s.AddSingleton(sp => new EmailGateway([_outbox], new EmailSettings { Transport = "smtp" },
                NullLogger<EmailGateway>.Instance, sp.GetService<IEmailLog>()));
        }));
    }

    public void Dispose() => _factory.Dispose();

    private HttpClient As(string userId, string? ip = null)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        if (ip is not null) c.DefaultRequestHeaders.Add("CF-Connecting-IP", ip);
        return c;
    }

    private HttpClient Anonymous(string ip)
    {
        var c = _factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", ip);
        return c;
    }

    private static string Png()
    {
        byte[] png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D, 0x49, 0x48, 0x44, 0x52];
        return "data:image/png;base64," + Convert.ToBase64String(png);
    }

    [Fact]
    public async Task Signed_in_saves_the_row_and_emails_support_with_reply_to_the_account()
    {
        await SeedUserAsync("sup_ana", "ana@lab.test");
        var doc = await SeedDocumentAsync("sup_ana", "Field notes");
        var r = await As("sup_ana", "203.0.113.7").PostAsJsonAsync("/api/feedback", new
        {
            type = "billing",
            message = "I was charged twice for the Pro plan this month, please check",
            page = $"/d/{doc.Id}",
            documentId = doc.Id.ToString(),
            replyEmail = "someone-else@evil.test",
            screenshot = Png(),
            metadata = new { userAgent = "Firefox 140", viewport = "1280x800", appVersion = "web-abc123", ip = "203.0.113.7", error = new { id = "err-42", message = "Couldn't compile" } },
        });
        r.StatusCode.Should().Be(HttpStatusCode.Created, await r.Content.ReadAsStringAsync());
        var id = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        await using var db = CreateDbContext();
        var row = await db.Feedback.AsNoTracking().SingleAsync(f => f.Id == id);
        row.Type.Should().Be("billing");
        row.UserId.Should().Be("sup_ana");
        var meta = row.Metadata!.RootElement;
        meta.GetProperty("replyEmail").GetString().Should().Be("ana@lab.test", "signed in, the account's address, not the one typed");
        meta.GetProperty("screenshot").GetString().Should().Contain($"support/{id:N}/");
        meta.TryGetProperty("ip", out _).Should().BeFalse("no IP address is stored");
        row.Metadata.RootElement.GetRawText().Should().NotContain("203.0.113.7");

        var mail = _outbox.Support().Should().ContainSingle().Subject;
        mail.To.Should().Be("support@liliaeditor.com");
        mail.ReplyTo.Should().Be("ana@lab.test");
        mail.Kind.Should().Be(EmailKind.Account);
        mail.Subject.Should().Be("[Lilia support] Billing: I was charged twice for the Pro plan…");
        mail.Text.Should().Contain("I was charged twice for the Pro plan this month, please check")
            .And.Contain($"Document id: {doc.Id}").And.Contain("Document title: Field notes")
            .And.Contain("App version: web-abc123").And.Contain("Error id: err-42").And.Contain("Error: Couldn't compile")
            .And.Contain($"admin.liliaeditor.com/feedback#{id}").And.Contain("Screenshot: ")
            .And.NotContain("base64");
        mail.Html.Should().NotContain("data:image");

        // Through the gateway, so it's in email_log too: the topic as the subject, never the person's words.
        var logged = await PollAsync(async () =>
        {
            await using var d = CreateDbContext();
            return await d.EmailLog.AsNoTracking().FirstOrDefaultAsync(e => e.TemplateKey == "support" && e.ReplyTo == "ana@lab.test");
        });
        logged.Should().NotBeNull();
        logged!.ToAddress.Should().Be("support@liliaeditor.com");
        logged.Subject.Should().Be("[Lilia support] Billing");
        logged.Status.Should().Be("sent");
    }

    [Fact]
    public async Task Signed_out_needs_a_reply_email_and_then_uses_it()
    {
        var anon = Anonymous("198.51.100.1");
        var missing = await anon.PostAsJsonAsync("/api/feedback", new { type = "account", message = "I can't sign in." });
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await missing.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("reply-email-required");

        var bad = await anon.PostAsJsonAsync("/api/feedback", new { type = "account", message = "I can't sign in.", replyEmail = "not-an-email" });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await bad.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("reply-email-invalid");

        var ok = await anon.PostAsJsonAsync("/api/feedback", new { type = "account", message = "I can't sign in.", replyEmail = "visitor@mail.test", page = "/help/contact" });
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
        var id = (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        await using var db = CreateDbContext();
        var row = await db.Feedback.AsNoTracking().SingleAsync(f => f.Id == id);
        row.UserId.Should().BeNull();
        row.Metadata!.RootElement.GetRawText().Should().NotContain("198.51.100.1");
        var mail = _outbox.Support().Single(e => e.ReplyTo == "visitor@mail.test");
        mail.To.Should().Be("support@liliaeditor.com");
        mail.Subject.Should().Be("[Lilia support] Account: I can't sign in.");
        mail.Text.Should().Contain("Plan: signed out").And.Contain("Signed in: no");
    }

    [Fact]
    public async Task The_hidden_field_answers_like_a_send_and_keeps_and_sends_nothing()
    {
        var r = await Anonymous("198.51.100.2").PostAsJsonAsync("/api/feedback",
            new { type = "bug", message = "Buy cheap watches", replyEmail = "bot@spam.test", website = "https://spam.test" });
        r.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        await using var db = CreateDbContext();
        (await db.Feedback.AnyAsync(f => f.Id == id || f.Message == "Buy cheap watches")).Should().BeFalse();
        _outbox.Support().Should().NotContain(e => e.ReplyTo == "bot@spam.test");
    }

    [Fact]
    public async Task Five_in_ten_minutes_then_a_readable_429_per_address_and_per_account()
    {
        var anon = Anonymous("198.51.100.3");
        for (var i = 0; i < SupportLimit.PerTenMinutes; i++)
            (await anon.PostAsJsonAsync("/api/feedback", new { type = "question", message = $"Question {i}", replyEmail = "busy@mail.test" }))
                .StatusCode.Should().Be(HttpStatusCode.Created);
        var sixth = await anon.PostAsJsonAsync("/api/feedback", new { type = "question", message = "Question 6", replyEmail = "busy@mail.test" });
        sixth.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        var body = await sixth.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("code").GetString().Should().Be("support-rate-limited");
        body.GetProperty("message").GetString().Should().Contain("Wait a few minutes").And.Contain("support@liliaeditor.com");
        sixth.Headers.RetryAfter.Should().NotBeNull();

        // Another address is not held back by this one.
        (await Anonymous("198.51.100.4").PostAsJsonAsync("/api/feedback", new { type = "question", message = "Mine", replyEmail = "other@mail.test" }))
            .StatusCode.Should().Be(HttpStatusCode.Created);

        // Signed in, the account is counted, whichever address it comes from.
        await SeedUserAsync("sup_busy");
        for (var i = 0; i < SupportLimit.PerTenMinutes; i++)
            (await As("sup_busy", $"192.0.2.{i}").PostAsJsonAsync("/api/feedback", new { type = "bug", message = $"Bug {i}" }))
                .StatusCode.Should().Be(HttpStatusCode.Created);
        (await As("sup_busy", "192.0.2.99").PostAsJsonAsync("/api/feedback", new { type = "bug", message = "Bug 6" }))
            .StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task A_screenshot_that_is_not_an_image_is_refused()
    {
        await SeedUserAsync("sup_shot");
        var r = await As("sup_shot").PostAsJsonAsync("/api/feedback", new
        {
            type = "bug", message = "See attached",
            screenshot = "data:image/png;base64," + Convert.ToBase64String("<html>hi</html>"u8.ToArray()),
        });
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString().Should().Be("screenshot-invalid");
    }

    [Theory]
    [InlineData("idea", "feature")]
    [InlineData("privacy", "privacy")]
    [InlineData("security", "security")]
    [InlineData("ux", "ux")]
    [InlineData("whatever", "general")]
    public void Topics_map_to_feedback_types(string sent, string stored) =>
        SupportTopics.Normalize(sent).Should().Be(stored);

    [Fact]
    public void The_mail_encodes_what_the_person_typed()
    {
        var c = new SupportMailContent("bug", "<script>alert(1)</script> it broke", "a@b.test", "Free", "/d/1", null, null,
            null, null, null, null, null, "https://admin.liliaeditor.com/feedback#x", null, true);
        c.Html.Should().NotContain("<script>").And.Contain("&lt;script&gt;");
        c.Subject.Should().StartWith("[Lilia support] Bug: ");
    }

    private static async Task<T?> PollAsync<T>(Func<Task<T?>> read) where T : class
    {
        for (var i = 0; i < 50; i++)
        {
            if (await read() is { } v) return v;
            await Task.Delay(200);
        }
        return null;
    }
}
