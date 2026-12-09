using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Features.Sharing;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Stripe;
using Xunit;

namespace Lilia.Api.Tests.Features.Billing;

/// <summary>
/// Ask Lilia credit packs (the owner, 28 Nov 2026): 250 or 600 credits bought once, valid 12 months, used after the
/// month's allowance. A paid Checkout credits the pack once; with bought credits left Ask Lilia stays open past the
/// allowance; a spend is charged to the allowance first, then to the pack that expires first; expired credits count
/// for nothing. Sent as Stripe sends it: a signed event to the webhook. Nothing is sent to Stripe or to a model.
///
/// 29 Nov 2026 (the owner bought a pack and couldn't see his credits): the packs are listed one by one with what
/// was paid, on every plan; the page Stripe returns to asks whether a purchase is credited, the buyer only; and a
/// receipt is emailed once per pack. Stripe is answered by <see cref="FakeSessions"/>, emails kept by
/// <see cref="RecordingEmailService"/>.
/// </summary>
public class AskCreditPackTests : IntegrationTestBase, IDisposable
{
    private const string Secret = "whsec_test_ask_packs";
    /// <summary>Free's Ask Lilia credits a month: 100 since 9 Dec 2026 (75 before; migration CreditsTimesTen).</summary>
    private const int FreeAllowance = 100;
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    public AskCreditPackTests(TestDatabaseFixture fixture) : base(fixture) { }
    public void Dispose() { foreach (var f in _factories) f.Dispose(); }

    /// <summary>Stripe's answer to "what is this Checkout session": a session, or what it throws.</summary>
    private sealed class FakeSessions : IStripeSessionReader
    {
        public Dictionary<string, Stripe.Checkout.Session> Sessions { get; } = [];
        public Exception? Fails { get; set; }
        public int Asked { get; private set; }
        public Task<Stripe.Checkout.Session> GetAsync(string sessionId, CancellationToken ct = default)
        {
            Asked++;
            if (Fails is not null) throw Fails;
            return Sessions.TryGetValue(sessionId, out var s)
                ? Task.FromResult(s)
                : throw new StripeException(HttpStatusCode.NotFound, new StripeError { Code = "resource_missing" }, "No such checkout.session");
        }
    }

    /// <summary>An email service that can't send: the webhook must not care.</summary>
    private sealed class BrokenMail : IEmailService
    {
        private static Task Fail() => throw new InvalidOperationException("Email not sent: no provider accepted it.");
        public Task SendDocumentInviteAsync(string toEmail, EmailActor inviter, string documentTitle, string role, string documentUrl, string? locale) => Fail();
        public Task SendEmailAsync(string to, string subject, string htmlBody, string? textBody = null) => Fail();
        public Task SendWelcomeAsync(string toEmail, string? firstName, string? locale, bool fromConnector = false) => Fail();
        public Task SendGettingStartedAsync(string toEmail, string? firstName, string? locale, string tipsUrl) => Fail();
        public Task SendTeamWelcomeAsync(string toEmail, string teamName, string teamCodename, string teamUrl, string? locale) => Fail();
        public Task SendDocumentSharedAsync(string toEmail, EmailActor inviter, string documentTitle, string role, string documentUrl, string? locale) => Fail();
        public Task SendTeamInviteAsync(string toEmail, EmailActor inviter, string teamName, string role, string acceptUrl, string? locale) => Fail();
        public Task SendTeamMemberRemovedAsync(string toEmail, EmailActor removedBy, string teamName, string? locale) => Fail();
        public Task SendStytchVerificationAsync(string toEmail, string magicLinkUrl, string? locale) => Fail();
        public Task SendStytchPasswordResetAsync(string toEmail, string resetUrl, string? locale) => Fail();
        public Task SendStytchMagicLinkLoginAsync(string toEmail, string magicLinkUrl, string? locale) => Fail();
        public Task SendTwoStepCodeAsync(string toEmail, string code, string? locale) => Fail();
        public Task SendInviteAcceptedAsync(string toEmail, EmailActor joined, string documentTitle, string? role, string sharingUrl, string? locale) => Fail();
        public Task SendAccessChangedAsync(string toEmail, EmailActor changedBy, string documentTitle, string oldRole, string newRole, string documentUrl, string? locale) => Fail();
        public Task SendAccessRemovedAsync(string toEmail, EmailActor removedBy, string documentTitle, bool allowReply, string? locale) => Fail();
        public Task SendExportReadyAsync(string toEmail, string? locale, DateTime requestedAt, DateTime expiresAt, string fileName, int documents, long bytes) => Fail();
        public Task SendAskCreditsReceiptAsync(string toEmail, string? locale, int credits, long? amountPaidCents, string? currency, int balance, DateTime useBy) => Fail();
        public Task SendAccountClosedAsync(string toEmail, string? locale, DateTime closedAt, DateTime eraseOn) => Fail();
        public Task SendAccountErasedAsync(string toEmail, string? locale, DateTime erasedAt) => Fail();
    }

    private readonly RecordingEmailService _mail = new();
    private readonly FakeSessions _sessions = new();

    private WebApplicationFactory<Program> Factory(DateTime? offerUntil = null, IEmailService? mail = null, string? staff = null)
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IEmailService>();
                s.AddSingleton(mail ?? _mail);
                s.RemoveAll<IStripeSessionReader>();
                s.AddSingleton<IStripeSessionReader>(_sessions);
                if (staff is not null) s.PostConfigure<EntitlementOptions>(o => o.StaffUserIds = [staff]);
            });

            b.UseSetting("Stripe:SecretKey", "sk_test_not_a_key");
            b.UseSetting("Stripe:WebhookSecret", Secret);
            b.UseSetting("Stripe:AskPacks:Small:PriceId", "price_small");
            b.UseSetting("Stripe:AskPacks:Small:OfferPriceId", "price_small_offer");
            b.UseSetting("Stripe:AskPacks:Small:OfferCents", "399");
            b.UseSetting("Stripe:AskPacks:Large:PriceId", "price_large");
            b.UseSetting("Stripe:AskPacks:Large:OfferPriceId", "price_large_offer");
            b.UseSetting("Stripe:AskPacks:Large:OfferCents", "800");
            b.UseSetting("Stripe:AskPacks:OfferName", "black_friday_2026");
            if (offerUntil is { } until) b.UseSetting("Stripe:AskPacks:OfferUntil", until.ToString("O"));
            b.UseSetting("AI:ComingSoon", "false");
            b.UseSetting("AI:EnforceCredits", "true");
            b.UseSetting("AI:MonthlyBudgetUsd", "0");
            b.UseSetting("AI:FreeMonthlyBudgetUsd", "0");
        });
        _factories.Add(factory);
        return factory;
    }

    private static HttpClient As(WebApplicationFactory<Program> factory, string userId)
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        return c;
    }

    private static string NewId(string what) => $"askpack_{what}_{Guid.NewGuid():N}"[..36];

    private static string Event(string sessionId, string userId, string pack, string paymentStatus = "paid", long? amountTotal = 399, string? currency = "eur") =>
        JsonSerializer.Serialize(new
        {
            id = "evt_" + Guid.NewGuid().ToString("N"),
            @object = "event",
            api_version = StripeConfiguration.ApiVersion,
            created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            type = "checkout.session.completed",
            data = new
            {
                @object = new
                {
                    id = sessionId,
                    @object = "checkout.session",
                    mode = "payment",
                    payment_status = paymentStatus,
                    amount_subtotal = 399,
                    amount_total = amountTotal,
                    currency,
                    client_reference_id = userId,
                    metadata = new Dictionary<string, string> { ["user_id"] = userId, ["kind"] = Lilia.Api.Services.BillingService.AskPackKind, ["pack"] = pack },
                },
            },
        });

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, string payload)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(Secret));
        var sig = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes($"{t}.{payload}"))).ToLowerInvariant();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/billing/webhook") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        req.Headers.Add("Stripe-Signature", $"t={t},v1={sig}");
        return await client.SendAsync(req);
    }

    private async Task<string> GiveAsync(string userId, int credits, DateTime expiresAt, int used = 0, long? amountPaid = null)
    {
        await using var db = CreateDbContext();
        var session = "cs_test_" + Guid.NewGuid().ToString("N");
        db.AskCreditPacks.Add(new AskCreditPack
        {
            Id = Guid.NewGuid(), UserId = userId, Pack = AskCreditPack.Small, Credits = credits, Used = used,
            StripeSessionId = session, CreatedAt = DateTime.UtcNow, ExpiresAt = expiresAt,
            AmountPaid = amountPaid, Currency = amountPaid is null ? null : "eur",
        });
        await db.SaveChangesAsync();
        return session;
    }

    /// <summary>A pack's Checkout session as Stripe would return it for <paramref name="userId"/>, paid or not.</summary>
    private static Stripe.Checkout.Session StripeSession(string id, string userId, string pack = "small", string kind = Lilia.Api.Services.BillingService.AskPackKind) => new()
    {
        Id = id, Mode = "payment", PaymentStatus = "paid", AmountTotal = 399, AmountSubtotal = 399, Currency = "eur", ClientReferenceId = userId,
        Metadata = new Dictionary<string, string> { ["user_id"] = userId, ["kind"] = kind, ["pack"] = pack },
    };

    private async Task SpendAsync(string userId, int credits)
    {
        await using var db = CreateDbContext();
        db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = userId, Delta = -credits, Reason = "spend", Note = "seeded", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private static async Task<bool> MayAsk(IEntitlementService plans, string userId)
    {
        try { await plans.EnsureQuotaAsync(userId, QuotaResource.AiCredits, 1); return true; }
        catch (QuotaExceededException) { return false; }
    }

    [Fact]
    public async Task A_paid_pack_is_credited_once_and_lasts_twelve_months()
    {
        var user = NewId("paid");
        await SeedUserAsync(user);
        var factory = Factory();
        var stripe = factory.CreateClient();
        var session = "cs_test_" + Guid.NewGuid().ToString("N");

        (await SendAsync(stripe, Event(session, user, "small"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(stripe, Event(session, user, "small"))).StatusCode.Should().Be(HttpStatusCode.OK, "the same session again credits nothing more");

        await using var db = CreateDbContext();
        var pack = await db.AskCreditPacks.SingleAsync(p => p.UserId == user);
        (pack.Credits, pack.Used, pack.Pack).Should().Be((250, 0, "small"));
        pack.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddMonths(12), TimeSpan.FromMinutes(5));

        var plan = await As(factory, user).GetFromJsonAsync<JsonElement>("/api/plan");
        plan.GetProperty("ask").GetProperty("bought").GetInt32().Should().Be(250);
    }

    [Fact]
    public async Task A_large_pack_gives_600_and_an_unpaid_session_gives_nothing()
    {
        var (paid, unpaid) = (NewId("large"), NewId("unpaid"));
        await SeedUserAsync(paid);
        await SeedUserAsync(unpaid);
        var stripe = Factory().CreateClient();

        await SendAsync(stripe, Event("cs_test_" + Guid.NewGuid().ToString("N"), paid, "large"));
        await SendAsync(stripe, Event("cs_test_" + Guid.NewGuid().ToString("N"), unpaid, "small", paymentStatus: "unpaid"));

        await using var db = CreateDbContext();
        (await db.AskCreditPacks.Where(p => p.UserId == paid).SumAsync(p => p.Credits)).Should().Be(600);
        (await db.AskCreditPacks.AnyAsync(p => p.UserId == unpaid)).Should().BeFalse();
    }

    [Fact]
    public async Task With_bought_credits_Ask_Lilia_stays_open_past_the_allowance_and_stops_when_they_are_used()
    {
        var (with, without, expired) = (NewId("with"), NewId("without"), NewId("expired"));
        foreach (var u in new[] { with, without, expired }) { await SeedUserAsync(u); await SpendAsync(u, FreeAllowance); }
        await GiveAsync(with, 250, DateTime.UtcNow.AddMonths(12));
        await GiveAsync(expired, 250, DateTime.UtcNow.AddDays(-1));
        using var scope = Factory().Services.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IEntitlementService>();

        (await MayAsk(plans, with)).Should().BeTrue("the allowance is used, the pack isn't");
        (await MayAsk(plans, without)).Should().BeFalse();
        (await MayAsk(plans, expired)).Should().BeFalse("expired credits count for nothing");
        (await plans.GetAskPackBalanceAsync(expired)).Should().Be(0);
    }

    [Fact]
    public async Task A_spend_takes_the_allowance_first_then_the_pack_that_expires_first()
    {
        var user = NewId("split");
        await SeedUserAsync(user);
        await SpendAsync(user, FreeAllowance - 5);                       // 5 of the month's allowance left
        await GiveAsync(user, 10, DateTime.UtcNow.AddMonths(1));          // expires first
        await GiveAsync(user, 250, DateTime.UtcNow.AddMonths(12));
        using var scope = Factory().Services.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IEntitlementService>();

        await plans.RecordAiSurchargeAsync(user, 20, "a 20-credit answer", await RequestAsync(user));

        await using var db = CreateDbContext();
        var rows = await db.AiCreditLedger.Where(l => l.UserId == user && l.Note == "a 20-credit answer").ToListAsync();
        rows.Single(r => r.Reason == "spend").Delta.Should().Be(-5, "what was left of the month's allowance");
        rows.Single(r => r.Reason == "pack").Delta.Should().Be(-15, "the rest, from bought credits");
        var packs = await db.AskCreditPacks.Where(p => p.UserId == user).OrderBy(p => p.ExpiresAt).ToListAsync();
        packs.Select(p => p.Used).Should().Equal([10, 5], "the pack that expires first is used up first");
        (await plans.GetAskPackBalanceAsync(user)).Should().Be(245);
    }

    private async Task<Guid> RequestAsync(string userId)
    {
        await using var db = CreateDbContext();
        var request = new AiRequest { Id = Guid.NewGuid(), UserId = userId, Purpose = "other", Model = "claude-haiku-5-5", Status = "success", CreatedAt = DateTime.UtcNow };
        db.AiRequests.Add(request);
        await db.SaveChangesAsync();
        return request.Id;
    }

    [Fact]
    public async Task The_packs_are_offered_at_the_offer_price_while_it_lasts_and_at_the_regular_price_after()
    {
        var user = NewId("offer");
        await SeedUserAsync(user);

        var during = await As(Factory(offerUntil: DateTime.UtcNow.AddDays(1)), user).GetFromJsonAsync<JsonElement>("/api/billing/ask-packs");
        during.GetProperty("onSale").GetBoolean().Should().BeTrue();
        var small = during.GetProperty("packs").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "small");
        (small.GetProperty("credits").GetInt32(), small.GetProperty("priceCents").GetInt64(), small.GetProperty("regularCents").GetInt64())
            .Should().Be((250, 399, 500));
        small.GetProperty("offer").GetString().Should().Be("black_friday_2026");

        var after = await As(Factory(offerUntil: DateTime.UtcNow.AddDays(-1)), user).GetFromJsonAsync<JsonElement>("/api/billing/ask-packs");
        var large = after.GetProperty("packs").EnumerateArray().Single(p => p.GetProperty("id").GetString() == "large");
        (large.GetProperty("credits").GetInt32(), large.GetProperty("priceCents").GetInt64(), large.GetProperty("regularCents").GetInt64())
            .Should().Be((600, 1000, 1000));
        // The API leaves null fields out of its JSON: no offer, no "offer".
        large.TryGetProperty("offer", out _).Should().BeFalse();
        after.GetProperty("balance").GetInt32().Should().Be(0);
    }

    [Fact]
    public async Task An_unknown_pack_is_refused_before_Stripe_is_asked()
    {
        var user = NewId("unknown");
        await SeedUserAsync(user);
        var response = await As(Factory(), user).PostAsJsonAsync("/api/billing/ask-packs/checkout", new { pack = "huge" });
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ── 29 Nov 2026: the credits are visible, the purchase is confirmed, a receipt is sent ──

    [Fact]
    public async Task The_bought_packs_are_listed_one_by_one_with_what_was_paid()
    {
        var user = NewId("owned");
        await SeedUserAsync(user);
        var factory = Factory();
        await SendAsync(factory.CreateClient(), Event("cs_test_" + Guid.NewGuid().ToString("N"), user, "small", amountTotal: 399));
        await GiveAsync(user, 600, DateTime.UtcNow.AddMonths(2), used: 100);            // bought before the amount was kept; expires first
        await GiveAsync(user, 250, DateTime.UtcNow.AddMonths(6), used: 250);            // used up: not listed
        await GiveAsync(user, 250, DateTime.UtcNow.AddDays(-1));                        // expired: not listed

        var body = await As(factory, user).GetFromJsonAsync<JsonElement>("/api/billing/ask-packs");

        body.GetProperty("balance").GetInt32().Should().Be(750);
        body.GetProperty("unlimited").GetBoolean().Should().BeFalse("Free has a monthly allowance");
        var owned = body.GetProperty("owned").EnumerateArray().ToList();
        owned.Should().HaveCount(2);
        // In the order they are used: the pack that expires first, first.
        (owned[0].GetProperty("credits").GetInt32(), owned[0].GetProperty("left").GetInt32()).Should().Be((600, 500));
        owned[0].TryGetProperty("amountCents", out _).Should().BeFalse("an older pack has no amount: the page shows a dash");
        (owned[1].GetProperty("pack").GetString(), owned[1].GetProperty("credits").GetInt32(), owned[1].GetProperty("left").GetInt32()).Should().Be(("small", 250, 250));
        (owned[1].GetProperty("amountCents").GetInt64(), owned[1].GetProperty("currency").GetString()).Should().Be((399, "eur"));
        owned[1].GetProperty("boughtAt").GetDateTime().Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(5));
        owned[1].GetProperty("expiresAt").GetDateTime().Should().BeCloseTo(DateTime.UtcNow.AddMonths(12), TimeSpan.FromMinutes(5));
        body.GetProperty("expiresAt").GetDateTime().Should().Be(owned[0].GetProperty("expiresAt").GetDateTime(), "the first use-by date");
    }

    [Fact]
    public async Task On_a_plan_without_a_monthly_limit_the_credits_still_show_and_the_answer_says_unlimited()
    {
        var staff = NewId("staff");
        await SeedUserAsync(staff);
        await GiveAsync(staff, 250, DateTime.UtcNow.AddMonths(12), amountPaid: 399);

        var body = await As(Factory(staff: staff), staff).GetFromJsonAsync<JsonElement>("/api/billing/ask-packs");

        body.GetProperty("unlimited").GetBoolean().Should().BeTrue();
        body.GetProperty("balance").GetInt32().Should().Be(250);
        body.GetProperty("owned").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task A_purchase_is_confirmed_once_its_pack_is_written_without_asking_Stripe()
    {
        var user = NewId("confirm");
        await SeedUserAsync(user);
        var factory = Factory();
        var session = "cs_test_" + Guid.NewGuid().ToString("N");
        await GiveAsync(user, 100, DateTime.UtcNow.AddMonths(3));
        await SendAsync(factory.CreateClient(), Event(session, user, "small", amountTotal: 399));

        var body = await As(factory, user).GetFromJsonAsync<JsonElement>($"/api/billing/ask-packs/purchase?session={session}");

        body.GetProperty("credited").GetBoolean().Should().BeTrue();
        (body.GetProperty("pack").GetString(), body.GetProperty("credits").GetInt32()).Should().Be(("small", 250));
        (body.GetProperty("amountCents").GetInt64(), body.GetProperty("currency").GetString()).Should().Be((399, "eur"));
        body.GetProperty("balance").GetInt32().Should().Be(350, "every bought credit the account has now");
        body.GetProperty("useBy").GetDateTime().Should().BeCloseTo(DateTime.UtcNow.AddMonths(12), TimeSpan.FromMinutes(5));
        _sessions.Asked.Should().Be(0);
    }

    [Fact]
    public async Task Before_the_webhook_a_purchase_is_waiting_with_its_pack_and_price_from_Stripe()
    {
        var user = NewId("waiting");
        await SeedUserAsync(user);
        var session = "cs_test_" + Guid.NewGuid().ToString("N");
        _sessions.Sessions[session] = StripeSession(session, user);
        var client = As(Factory(), user);

        var body = await client.GetFromJsonAsync<JsonElement>($"/api/billing/ask-packs/purchase?session={session}");
        await client.GetFromJsonAsync<JsonElement>($"/api/billing/ask-packs/purchase?session={session}");

        body.GetProperty("credited").GetBoolean().Should().BeFalse();
        (body.GetProperty("pack").GetString(), body.GetProperty("credits").GetInt32(), body.GetProperty("amountCents").GetInt64(), body.GetProperty("currency").GetString())
            .Should().Be(("small", 250, 399, "eur"));
        body.TryGetProperty("balance", out _).Should().BeFalse();
        _sessions.Asked.Should().Be(1, "the page asks every few seconds; Stripe is asked once");
    }

    [Fact]
    public async Task Only_the_buyer_sees_a_purchase()
    {
        var (buyer, other) = (NewId("buyer"), NewId("other"));
        await SeedUserAsync(buyer);
        await SeedUserAsync(other);
        var factory = Factory();
        var credited = await GiveAsync(buyer, 250, DateTime.UtcNow.AddMonths(12), amountPaid: 399);
        var waiting = "cs_test_" + Guid.NewGuid().ToString("N");
        _sessions.Sessions[waiting] = StripeSession(waiting, buyer);
        var notAPack = "cs_test_" + Guid.NewGuid().ToString("N");
        _sessions.Sessions[notAPack] = StripeSession(notAPack, other, kind: Lilia.Api.Services.BillingService.PackKind);

        foreach (var session in new[] { credited, waiting, notAPack, "cs_test_unknown" })
            (await As(factory, other).GetAsync($"/api/billing/ask-packs/purchase?session={session}")).StatusCode
                .Should().Be(HttpStatusCode.NotFound, session);
        (await As(factory, other).GetAsync("/api/billing/ask-packs/purchase?session=../../v1/customers")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(factory, other).GetAsync("/api/billing/ask-packs/purchase")).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await As(factory, buyer).GetAsync($"/api/billing/ask-packs/purchase?session={waiting}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task While_Stripe_cannot_be_asked_the_page_waits_instead_of_failing()
    {
        var user = NewId("down");
        await SeedUserAsync(user);
        _sessions.Fails = new HttpRequestException("Connection refused");

        var response = await As(Factory(), user).GetAsync("/api/billing/ask-packs/purchase?session=cs_test_" + Guid.NewGuid().ToString("N"));

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("credited").GetBoolean().Should().BeFalse();
        body.TryGetProperty("pack", out _).Should().BeFalse();
    }

    [Fact]
    public async Task A_receipt_is_sent_once_per_pack_with_the_amount_and_the_balance()
    {
        var user = NewId("receipt");
        await SeedUserAsync(user);
        await GiveAsync(user, 100, DateTime.UtcNow.AddMonths(3));
        var stripe = Factory().CreateClient();
        var session = "cs_test_" + Guid.NewGuid().ToString("N");

        (await SendAsync(stripe, Event(session, user, "small", amountTotal: 399))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(stripe, Event(session, user, "small", amountTotal: 399))).StatusCode.Should().Be(HttpStatusCode.OK);
        await SendAsync(stripe, Event("cs_test_" + Guid.NewGuid().ToString("N"), user, "small", paymentStatus: "unpaid"));

        var mail = _mail.To($"{user}@lilia.test");
        mail.Should().ContainSingle("the same session delivered again, and an unpaid one, send nothing")
            .Which.Should().Be(new RecordingEmailService.Sent("ask-credits", $"{user}@lilia.test", "250 399 eur 350"));
    }

    [Fact]
    public async Task An_email_that_cannot_be_sent_does_not_stop_the_credits()
    {
        var user = NewId("nomail");
        await SeedUserAsync(user);
        var stripe = Factory(mail: new BrokenMail()).CreateClient();

        (await SendAsync(stripe, Event("cs_test_" + Guid.NewGuid().ToString("N"), user, "large"))).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var db = CreateDbContext();
        (await db.AskCreditPacks.Where(p => p.UserId == user).SumAsync(p => p.Credits)).Should().Be(600);
    }
}
