using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.Entities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Stripe;
using Xunit;

namespace Lilia.Api.Tests.Features.Billing;

/// <summary>
/// Ask Lilia credit packs (the owner, 28 Nov 2026): 250 or 600 credits bought once, valid 12 months, used after the
/// month's allowance. A paid Checkout credits the pack once; with bought credits left Ask Lilia stays open past the
/// allowance; a spend is charged to the allowance first, then to the pack that expires first; expired credits count
/// for nothing. Sent as Stripe sends it: a signed event to the webhook. Nothing is sent to Stripe or to a model.
/// </summary>
public class AskCreditPackTests : IntegrationTestBase, IDisposable
{
    private const string Secret = "whsec_test_ask_packs";
    private const int FreeAllowance = 75;
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    public AskCreditPackTests(TestDatabaseFixture fixture) : base(fixture) { }
    public void Dispose() { foreach (var f in _factories) f.Dispose(); }

    private WebApplicationFactory<Program> Factory(DateTime? offerUntil = null)
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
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

    private static string Event(string sessionId, string userId, string pack, string paymentStatus = "paid") =>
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

    private async Task GiveAsync(string userId, int credits, DateTime expiresAt, int used = 0)
    {
        await using var db = CreateDbContext();
        db.AskCreditPacks.Add(new AskCreditPack
        {
            Id = Guid.NewGuid(), UserId = userId, Pack = AskCreditPack.Small, Credits = credits, Used = used,
            StripeSessionId = "cs_test_" + Guid.NewGuid().ToString("N"), CreatedAt = DateTime.UtcNow, ExpiresAt = expiresAt,
        });
        await db.SaveChangesAsync();
    }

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
}
