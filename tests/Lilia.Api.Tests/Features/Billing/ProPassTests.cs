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
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Stripe;
using Stripe.Checkout;
using Xunit;

namespace Lilia.Api.Tests.Features.Billing;

/// <summary>
/// Pro for 12 months, one payment, no automatic renewal (the owner, 12 Dec 2026: €89, the "Thesis" offer), and its
/// first-year promotion (€49 to a window's first 100 buyers, 400 Ask Lilia credits a month instead of Pro's 500).
///
/// A paid Checkout grants Pro until 12 months on, once per session; bought again before the end, the months are added
/// to the end; past the end the account is on Free with its documents kept. The promotion shows only inside a window an
/// admin set, to an account that never held a pass, while a seat is left; seats are counted under a lock, so buyers at
/// the same moment never take more than the window holds. Stripe is answered by <see cref="FakeCheckout"/> and signed
/// webhook events; nothing reaches Stripe.
/// </summary>
public class ProPassTests : IntegrationTestBase, IDisposable
{
    private const string Secret = "whsec_test_pro_pass";
    private const int ProAllowance = 500;
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    private readonly FakeCheckout _checkout = new();
    private readonly FakeSubscriptions _subscriptions = new();
    public ProPassTests(TestDatabaseFixture fixture) : base(fixture) { }
    public void Dispose() { foreach (var f in _factories) f.Dispose(); }

    /// <summary>
    /// Stripe's Checkout, answered here: the options it was asked with, and a session id for each; and what Stripe says
    /// of a session later (open until a test says otherwise).
    /// </summary>
    private sealed class FakeCheckout : IStripeCheckout, IStripeSessionReader
    {
        public List<SessionCreateOptions> Asked { get; } = [];
        public Dictionary<string, Stripe.Checkout.Session> Sessions { get; } = [];
        public List<string> Expired { get; } = [];
        public Exception? Fails { get; set; }
        /// <summary>Stripe's latency on the next Checkout only: it waits until the test opens the gate.</summary>
        public TaskCompletionSource? Gate { get; set; }
        public async Task<Stripe.Checkout.Session> CreateAsync(SessionCreateOptions options, RequestOptions request, CancellationToken ct = default)
        {
            lock (Asked) Asked.Add(options);
            if (Fails is not null) throw Fails;
            var gate = Gate;
            Gate = null;
            if (gate is not null) await gate.Task.WaitAsync(TimeSpan.FromSeconds(30), ct);
            var id = "cs_test_" + Guid.NewGuid().ToString("N");
            var session = new Stripe.Checkout.Session { Id = id, Url = "https://checkout.stripe.test/" + id, Status = "open", Mode = "payment" };
            lock (Sessions) Sessions[id] = session;
            return session;
        }
        public Task ExpireAsync(string sessionId, RequestOptions request, CancellationToken ct = default)
        {
            lock (Sessions)
            {
                Expired.Add(sessionId);
                if (Sessions.TryGetValue(sessionId, out var s)) s.Status = "expired";
            }
            return Task.CompletedTask;
        }
        public Task<Stripe.Checkout.Session> GetAsync(string sessionId, CancellationToken ct = default)
        {
            lock (Sessions)
                return Sessions.TryGetValue(sessionId, out var s)
                    ? Task.FromResult(s)
                    : throw new StripeException(HttpStatusCode.NotFound, new StripeError { Code = "resource_missing" }, "No such checkout.session");
        }
    }

    /// <summary>Stripe's subscriptions, answered here: the ones cancelled.</summary>
    private sealed class FakeSubscriptions : IStripeSubscriptions
    {
        public List<string> Cancelled { get; } = [];
        public Task CancelAsync(string subscriptionId, RequestOptions request, CancellationToken ct = default)
        {
            lock (Cancelled) Cancelled.Add(subscriptionId);
            return Task.CompletedTask;
        }
    }

    /// <summary>One host per setting, kept for the class: each host is a whole API (CI's memory, 13 Dec 2026).</summary>
    private readonly Dictionary<(bool, bool), WebApplicationFactory<Program>> _hosts = [];

    private WebApplicationFactory<Program> Factory(bool promotionPrice = true, bool configured = true)
    {
        if (_hosts.TryGetValue((promotionPrice, configured), out var known)) return known;
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<IStripeCheckout>();
                s.AddSingleton<IStripeCheckout>(_checkout);
                s.RemoveAll<IStripeSessionReader>();
                s.AddSingleton<IStripeSessionReader>(_checkout);
                s.RemoveAll<IStripeSubscriptions>();
                s.AddSingleton<IStripeSubscriptions>(_subscriptions);
            });
            b.UseSetting("Stripe:SecretKey", configured ? "sk_test_not_a_key" : "");
            b.UseSetting("Stripe:WebhookSecret", Secret);
            b.UseSetting("Stripe:ProPass:PriceId", "price_pass_89");
            b.UseSetting("Stripe:ProPass:PromotionPriceId", promotionPrice ? "price_pass_49" : "");
            b.UseSetting("AI:ComingSoon", "false");
            b.UseSetting("AI:EnforceCredits", "true");
            b.UseSetting("AI:MonthlyBudgetUsd", "0");
            b.UseSetting("AI:FreeMonthlyBudgetUsd", "0");
            b.UseSetting("Entitlements:Enforce", "true");
        });
        _factories.Add(factory);
        _hosts[(promotionPrice, configured)] = factory;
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

    private static string NewId(string what) => $"pass_{what}_{Guid.NewGuid():N}"[..36];

    private static string Event(string sessionId, string userId, Guid? passId = null, string type = "checkout.session.completed",
        string paymentStatus = "paid", long amountTotal = 8900, string currency = "eur") =>
        JsonSerializer.Serialize(new
        {
            id = "evt_" + Guid.NewGuid().ToString("N"),
            @object = "event",
            api_version = StripeConfiguration.ApiVersion,
            created = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            type,
            data = new
            {
                @object = new
                {
                    id = sessionId,
                    @object = "checkout.session",
                    mode = "payment",
                    payment_status = paymentStatus,
                    amount_subtotal = amountTotal,
                    amount_total = amountTotal,
                    currency,
                    customer = "cus_test_pass",
                    client_reference_id = userId,
                    metadata = new Dictionary<string, string>
                    {
                        ["user_id"] = userId, ["kind"] = Lilia.Api.Services.BillingService.ProPassKind,
                        ["pass_id"] = (passId ?? Guid.Empty).ToString(),
                        ["offer"] = amountTotal == 4900 ? ProPass.PromotionOffer : ProPass.Regular,
                    },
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

    private async Task<Promotion> WindowAsync(DateTime starts, DateTime ends, int seats = 100, int credits = 400)
    {
        await using var db = CreateDbContext();
        // One window at a time in these tests: the class's database is its own, the windows are not per user.
        db.Promotions.RemoveRange(await db.Promotions.Where(p => !db.ProPasses.Any(x => x.PromotionId == p.Id)).ToListAsync());
        await db.Promotions.Where(p => p.EndsAt > DateTime.UtcNow).ExecuteUpdateAsync(s => s.SetProperty(p => p.EndsAt, DateTime.UtcNow.AddSeconds(-1))
            .SetProperty(p => p.StartsAt, DateTime.UtcNow.AddDays(-30)));
        var w = new Promotion { Id = Guid.NewGuid(), Name = "Test window", StartsAt = starts, EndsAt = ends, Seats = seats, AiCreditsPerMonth = credits };
        db.Promotions.Add(w);
        await db.SaveChangesAsync();
        return w;
    }

    private async Task NoWindowAsync()
    {
        await using var db = CreateDbContext();
        await db.Promotions.Where(p => p.EndsAt > DateTime.UtcNow).ExecuteUpdateAsync(s => s.SetProperty(p => p.EndsAt, DateTime.UtcNow.AddSeconds(-1))
            .SetProperty(p => p.StartsAt, DateTime.UtcNow.AddDays(-30)));
    }

    private async Task SpendAsync(string userId, int credits)
    {
        await using var db = CreateDbContext();
        db.AiCreditLedger.Add(new AiCreditLedger { Id = Guid.NewGuid(), UserId = userId, Delta = -credits, Reason = "spend", Note = "seeded", CreatedAt = DateTime.UtcNow });
        await db.SaveChangesAsync();
    }

    private static async Task<bool> MayAsk(IEntitlementService plans, string userId, int credits = 1)
    {
        try { await plans.EnsureQuotaAsync(userId, QuotaResource.AiCredits, credits); return true; }
        catch (QuotaExceededException) { return false; }
    }

    private async Task<UserPlan> ActiveRowAsync(string userId)
    {
        await using var db = CreateDbContext();
        return await db.UserPlans.AsNoTracking().Include(p => p.Plan).SingleAsync(p => p.UserId == userId && p.Status == "active");
    }

    // ── The grant and its end ─────────────────────────────────────────

    [Fact]
    public async Task A_paid_pass_gives_Pro_for_twelve_months_once_per_session()
    {
        var user = NewId("paid");
        await SeedUserAsync(user);
        var factory = Factory();
        var stripe = factory.CreateClient();
        var session = "cs_test_" + Guid.NewGuid().ToString("N");

        (await SendAsync(stripe, Event(session, user))).StatusCode.Should().Be(HttpStatusCode.OK);
        // Stripe sends a second event for the same payment (a delayed method settling): it grants nothing more.
        (await SendAsync(stripe, Event(session, user, type: "checkout.session.async_payment_succeeded"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var row = await ActiveRowAsync(user);
        row.Plan!.Slug.Should().Be("pro");
        row.EndsAt.Should().BeCloseTo(DateTime.UtcNow.AddMonths(12), TimeSpan.FromMinutes(5));
        row.ExternalRef.Should().Be(session);
        row.AiCreditsPerMonth.Should().BeNull("the regular pass is Pro's allowance");
        await using (var db = CreateDbContext())
        {
            var pass = await db.ProPasses.AsNoTracking().SingleAsync(p => p.UserId == user);
            (pass.Status, pass.Offer, pass.AmountPaid, pass.Currency).Should().Be((ProPass.Paid, ProPass.Regular, 8900L, "eur"));
            (await db.Users.AsNoTracking().SingleAsync(u => u.Id == user)).PaymentsCustomerId.Should().Be("cus_test_pass",
                "the customer the Checkout made is kept for the portal");
        }

        var plan = await As(factory, user).GetFromJsonAsync<JsonElement>("/api/plan");
        plan.GetProperty("plan").GetProperty("slug").GetString().Should().Be("pro");
        plan.GetProperty("pass").GetProperty("endsAt").GetDateTime().Should().BeCloseTo(DateTime.UtcNow.AddMonths(12), TimeSpan.FromMinutes(5));
        plan.GetProperty("documents").GetProperty("limit").GetInt32().Should().Be(-1);
    }

    [Fact]
    public async Task Bought_again_before_the_end_the_twelve_months_are_added_to_the_end()
    {
        var user = NewId("again");
        await SeedUserAsync(user);
        var stripe = Factory().CreateClient();
        await SendAsync(stripe, Event("cs_test_" + Guid.NewGuid().ToString("N"), user));
        var firstEnd = (await ActiveRowAsync(user)).EndsAt!.Value;

        await SendAsync(stripe, Event("cs_test_" + Guid.NewGuid().ToString("N"), user));

        var row = await ActiveRowAsync(user);
        row.EndsAt.Should().BeCloseTo(firstEnd.AddMonths(12), TimeSpan.FromSeconds(1));
        await using var db = CreateDbContext();
        (await db.ProPasses.CountAsync(p => p.UserId == user && p.Status == ProPass.Paid)).Should().Be(2);
        (await db.UserPlans.CountAsync(p => p.UserId == user)).Should().Be(1, "the same plan row runs on");
    }

    [Fact]
    public async Task Past_its_end_the_account_is_on_Free_with_its_documents_kept()
    {
        var user = NewId("ended");
        await SeedUserAsync(user);
        var factory = Factory();
        await SendAsync(factory.CreateClient(), Event("cs_test_" + Guid.NewGuid().ToString("N"), user));
        for (var i = 0; i < 5; i++) await SeedDocumentAsync(user, $"Chapter {i + 1}");
        await using (var db = CreateDbContext())
            await db.UserPlans.Where(p => p.UserId == user).ExecuteUpdateAsync(s => s.SetProperty(p => p.EndsAt, DateTime.UtcNow.AddMinutes(-1)));

        using var scope = factory.Services.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IEntitlementService>();
        (await plans.GetActivePlanAsync(user))!.Slug.Should().Be("free", "the pass ended a minute ago, before the hourly sweep");
        var refused = async () => await plans.EnsureCanCreateDocumentAsync(user);
        await refused.Should().ThrowAsync<QuotaExceededException>("Free's document limit applies again");
        (await plans.PlanLockedDocumentsAsync(user)).Should().NotBeEmpty("over Free's limit, the extra documents are read-only, not deleted");

        var usage = await As(factory, user).GetFromJsonAsync<JsonElement>("/api/plan");
        usage.GetProperty("plan").GetProperty("slug").GetString().Should().Be("free");
        usage.GetProperty("documents").GetProperty("used").GetInt32().Should().Be(5);
        usage.TryGetProperty("pass", out _).Should().BeFalse();

        // The sweep marks it ended for every other reader (the admin console's counts).
        (await scope.ServiceProvider.GetRequiredService<ProPasses>().EndExpiredAsync(DateTime.UtcNow)).Should().BeGreaterThan(0);
        await using var after = CreateDbContext();
        (await after.UserPlans.AsNoTracking().SingleAsync(p => p.UserId == user)).Status.Should().Be("cancelled");
        (await after.Documents.CountAsync(d => d.OwnerId == user)).Should().Be(5);
    }

    [Fact]
    public async Task An_unpaid_session_grants_nothing_and_an_expired_one_gives_its_seat_back()
    {
        var user = NewId("unpaid");
        await SeedUserAsync(user);
        await WindowAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(5));
        var factory = Factory();
        using var scope = factory.Services.CreateScope();
        var pass = await scope.ServiceProvider.GetRequiredService<ProPasses>().ReserveAsync(user, DateTime.UtcNow);
        var session = "cs_test_" + Guid.NewGuid().ToString("N");
        await scope.ServiceProvider.GetRequiredService<ProPasses>().AttachSessionAsync(pass.Id, session);
        var stripe = factory.CreateClient();

        await SendAsync(stripe, Event(session, user, pass.Id, paymentStatus: "unpaid"));
        await using (var db = CreateDbContext())
        {
            (await db.UserPlans.AnyAsync(p => p.UserId == user && p.Status == "active")).Should().BeFalse();
            (await db.ProPasses.AsNoTracking().SingleAsync(p => p.Id == pass.Id)).ReservedUntil.Should().BeAfter(DateTime.UtcNow.AddDays(10),
                "a bank debit settling later keeps its seat");
        }

        await SendAsync(stripe, Event(session, user, pass.Id, type: "checkout.session.async_payment_failed", paymentStatus: "unpaid"));
        await using var after = CreateDbContext();
        (await after.ProPasses.AsNoTracking().SingleAsync(p => p.Id == pass.Id)).Status.Should().Be(ProPass.Released);
    }

    // ── The promotion ─────────────────────────────────────────────────

    [Fact]
    public async Task Without_a_window_the_pass_is_at_its_regular_price()
    {
        await NoWindowAsync();
        var user = NewId("nowindow");
        await SeedUserAsync(user);
        var factory = Factory();

        var anon = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/billing/pass");
        anon.GetProperty("onSale").GetBoolean().Should().BeTrue();
        (anon.GetProperty("priceCents").GetInt64(), anon.GetProperty("regularCents").GetInt64(), anon.GetProperty("months").GetInt32())
            .Should().Be((8900, 8900, 12));
        anon.GetProperty("currency").GetString().Should().Be("eur");
        anon.TryGetProperty("promotion", out _).Should().BeFalse("no window is set by default");

        var url = await (await As(factory, user).PostAsync("/api/billing/pass/checkout", null)).Content.ReadFromJsonAsync<JsonElement>();
        url.GetProperty("url").GetString().Should().StartWith("https://checkout.stripe.test/");
        var asked = _checkout.Asked.Last(o => o.ClientReferenceId == user);
        asked.Mode.Should().Be("payment");
        asked.LineItems.Single().Price.Should().Be("price_pass_89");
        asked.Metadata["offer"].Should().Be(ProPass.Regular);
        asked.ExpiresAt.Should().BeCloseTo(DateTime.UtcNow.AddMinutes(31), TimeSpan.FromMinutes(2));
    }

    [Fact]
    public async Task Inside_a_window_the_first_year_costs_the_promotion_price_and_has_400_credits_a_month()
    {
        var window = await WindowAsync(DateTime.UtcNow.AddDays(-1), new DateTime(2099, 1, 7, 0, 0, 0, DateTimeKind.Utc));
        var user = NewId("promo");
        await SeedUserAsync(user);
        var factory = Factory();

        var quote = await As(factory, user).GetFromJsonAsync<JsonElement>("/api/billing/pass");
        quote.GetProperty("priceCents").GetInt64().Should().Be(4900);
        quote.GetProperty("regularCents").GetInt64().Should().Be(8900);
        quote.GetProperty("promotion").GetProperty("lastDay").GetString().Should().Be("2099-01-06", "the window's last day, as the app shows it");

        (await As(factory, user).PostAsync("/api/billing/pass/checkout", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var asked = _checkout.Asked.Last(o => o.ClientReferenceId == user);
        asked.LineItems.Single().Price.Should().Be("price_pass_49");
        asked.Metadata["offer"].Should().Be(ProPass.PromotionOffer);
        var passId = Guid.Parse(asked.Metadata["pass_id"]);
        string session;
        await using (var db = CreateDbContext())
        {
            var held = await db.ProPasses.AsNoTracking().SingleAsync(p => p.Id == passId);
            (held.Status, held.PromotionId).Should().Be((ProPass.Reserved, window.Id));
            session = held.StripeSessionId!;
        }

        await SendAsync(factory.CreateClient(), Event(session, user, passId, amountTotal: 4900));

        var row = await ActiveRowAsync(user);
        row.Plan!.Slug.Should().Be("pro", "everything else is Pro");
        (row.AiCreditsPerMonth, row.AiCreditsUntil).Should().Be((400, row.EndsAt));
        using var scope = factory.Services.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IEntitlementService>();
        var active = await plans.GetActivePlanAsync(user);
        active!.Caps.GetProperty("aiCreditsPerMonth").GetInt32().Should().Be(400);
        active.Caps.GetProperty("maxDocs").GetInt32().Should().Be(-1);
        await SpendAsync(user, 400);
        (await MayAsk(plans, user)).Should().BeFalse("the promotion's 400 credits are used");

        // Bought again at the regular price: the promotion year keeps its 400, the next year has Pro's.
        (await As(factory, user).GetFromJsonAsync<JsonElement>("/api/billing/pass")).GetProperty("priceCents").GetInt64()
            .Should().Be(8900, "the promotion is the first year's: an account that held a pass pays the regular price");
    }

    [Fact]
    public async Task A_regular_Pro_pass_has_Pros_500_credits()
    {
        await NoWindowAsync();
        var user = NewId("pro500");
        await SeedUserAsync(user);
        var factory = Factory();
        await SendAsync(factory.CreateClient(), Event("cs_test_" + Guid.NewGuid().ToString("N"), user));
        using var scope = factory.Services.CreateScope();
        var plans = scope.ServiceProvider.GetRequiredService<IEntitlementService>();
        await SpendAsync(user, 400);
        (await MayAsk(plans, user)).Should().BeTrue();
        await SpendAsync(user, ProAllowance - 400);
        (await MayAsk(plans, user)).Should().BeFalse();
    }

    [Fact]
    public async Task A_window_never_sells_more_seats_than_it_holds_even_at_the_same_moment()
    {
        var window = await WindowAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(5), seats: 3);
        var users = Enumerable.Range(0, 12).Select(i => NewId($"race{i}")).ToList();
        foreach (var u in users) await SeedUserAsync(u);
        var factory = Factory();
        var now = DateTime.UtcNow;

        var passes = await Task.WhenAll(users.Select(async u =>
        {
            using var scope = factory.Services.CreateScope();
            return await scope.ServiceProvider.GetRequiredService<ProPasses>().ReserveAsync(u, now);
        }));

        passes.Count(p => p.Offer == ProPass.PromotionOffer).Should().Be(3);
        passes.Count(p => p.Offer == ProPass.Regular).Should().Be(9);
        await using var db = CreateDbContext();
        (await db.ProPasses.CountAsync(p => p.PromotionId == window.Id)).Should().Be(3);

        // Full: the price shown is the regular one.
        var latecomer = NewId("late");
        await SeedUserAsync(latecomer);
        (await As(factory, latecomer).GetFromJsonAsync<JsonElement>("/api/billing/pass")).GetProperty("priceCents").GetInt64().Should().Be(8900);
    }

    [Fact]
    public async Task A_seat_held_by_a_Checkout_that_expired_is_free_again_and_clicking_twice_holds_one()
    {
        var window = await WindowAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(5), seats: 1);
        var (first, second) = (NewId("first"), NewId("second"));
        await SeedUserAsync(first);
        await SeedUserAsync(second);
        using var scope = Factory().Services.CreateScope();
        var passes = scope.ServiceProvider.GetRequiredService<ProPasses>();
        var now = DateTime.UtcNow;

        (await passes.ReserveAsync(first, now)).Offer.Should().Be(ProPass.PromotionOffer);
        // Clicking again while that Checkout is being opened is refused (the page asks again), so one seat is held.
        var again = async () => await passes.ReserveAsync(first, now);
        (await again.Should().ThrowAsync<BillingConflictException>()).Which.Code.Should().Be("PASS_CHECKOUT_PENDING");
        (await passes.ReserveAsync(second, now)).Offer.Should().Be(ProPass.Regular, "the one seat is held");
        (await passes.ReserveAsync(second, now + ProPasses.SeatHold + TimeSpan.FromMinutes(1))).Offer
            .Should().Be(ProPass.PromotionOffer, "the first buyer's Checkout expired unpaid");
        (await passes.SeatsTakenAsync(window.Id, now + ProPasses.SeatHold + TimeSpan.FromMinutes(1))).Should().Be(1);
    }

    [Fact]
    public async Task Outside_its_days_or_without_its_Stripe_price_the_window_shows_nothing()
    {
        await WindowAsync(DateTime.UtcNow.AddDays(3), DateTime.UtcNow.AddDays(10));
        var user = NewId("later");
        await SeedUserAsync(user);
        (await As(Factory(), user).GetFromJsonAsync<JsonElement>("/api/billing/pass")).TryGetProperty("promotion", out _)
            .Should().BeFalse("the window hasn't started");

        await WindowAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(3));
        (await As(Factory(promotionPrice: false), user).GetFromJsonAsync<JsonElement>("/api/billing/pass")).GetProperty("priceCents")
            .GetInt64().Should().Be(8900, "no promotion price is configured on this server");
    }

    [Fact]
    public async Task A_cancelled_monthly_subscriptions_late_events_never_overwrite_a_running_pass()
    {
        var user = NewId("latesub");
        await SeedUserAsync(user);
        await using (var db = CreateDbContext())
            await db.Plans.Where(p => p.Slug == "pro").ExecuteUpdateAsync(s => s.SetProperty(p => p.StripeMonthlyPriceId, "price_pro_monthly_test"));
        var stripe = Factory().CreateClient();
        var session = "cs_test_" + Guid.NewGuid().ToString("N");
        await SendAsync(stripe, Event(session, user));
        var before = await ActiveRowAsync(user);

        // The monthly Pro this account cancelled before buying the pass ends now: Stripe says so.
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var subscriptionEvent = JsonSerializer.Serialize(new
        {
            id = "evt_" + Guid.NewGuid().ToString("N"), @object = "event", api_version = StripeConfiguration.ApiVersion, created = now,
            type = "customer.subscription.updated",
            data = new
            {
                @object = new
                {
                    id = "sub_test_" + Guid.NewGuid().ToString("N"), @object = "subscription", status = "canceled", cancel_at_period_end = false,
                    customer = "cus_test_pass", metadata = new Dictionary<string, string> { ["user_id"] = user },
                    items = new
                    {
                        @object = "list",
                        data = new[] { new { id = "si_test", @object = "subscription_item", current_period_start = now - 86400, current_period_end = now,
                            price = new { id = "price_pro_monthly_test", @object = "price" } } },
                    },
                },
            },
        });
        (await SendAsync(stripe, subscriptionEvent)).StatusCode.Should().Be(HttpStatusCode.OK);

        var after = await ActiveRowAsync(user);
        (after.Id, after.ExternalRef, after.EndsAt).Should().Be((before.Id, session, before.EndsAt));
    }

    // ── Review of #822 (13 Dec 2026) ──────────────────────────────────

    /// <summary>Stripe's word on a subscription: a signed event of this type for this account.</summary>
    private static string SubscriptionEvent(string subId, string userId, string status, bool cancelAtPeriodEnd = false, string type = "customer.subscription.updated")
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return JsonSerializer.Serialize(new
        {
            id = "evt_" + Guid.NewGuid().ToString("N"), @object = "event", api_version = StripeConfiguration.ApiVersion, created = now, type,
            data = new
            {
                @object = new
                {
                    id = subId, @object = "subscription", status, cancel_at_period_end = cancelAtPeriodEnd,
                    customer = "cus_test_pass", metadata = new Dictionary<string, string> { ["user_id"] = userId },
                    items = new
                    {
                        @object = "list",
                        data = new[] { new { id = "si_test", @object = "subscription_item", current_period_start = now - 86400, current_period_end = now + 86400 * 29,
                            price = new { id = "price_pro_monthly_test", @object = "price" } } },
                    },
                },
            },
        });
    }

    private async Task GivePlanAsync(string userId, string slug, string externalRef, bool cancelAtPeriodEnd = false, DateTime? endsAt = null)
    {
        await using var db = CreateDbContext();
        var plan = await db.Plans.SingleAsync(p => p.Slug == slug);
        db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = userId, PlanId = plan.Id, Status = "active", ExternalRef = externalRef,
            CancelAtPeriodEnd = cancelAtPeriodEnd, EndsAt = endsAt, StartedAt = DateTime.UtcNow.AddDays(-3) });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Clicking_twice_goes_back_to_the_open_Checkout_and_one_account_never_gets_two_promotions()
    {
        // The reviewer's case: two open Checkouts of one account, both paid at €49, sold a one-seat window twice.
        var window = await WindowAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(5), seats: 1);
        var user = NewId("twotabs");
        await SeedUserAsync(user);
        var factory = Factory();
        var c = As(factory, user);

        var first = (await (await c.PostAsync("/api/billing/pass/checkout", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();
        var second = (await (await c.PostAsync("/api/billing/pass/checkout", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();
        second.Should().Be(first, "the open Checkout is reused");
        _checkout.Asked.Count(o => o.ClientReferenceId == user).Should().Be(1, "Stripe was asked for one Checkout only");

        // Its Checkout expired at Stripe: the next click opens a new one, and the old one can no longer be paid.
        var a = _checkout.Asked.Last(o => o.ClientReferenceId == user);
        var aId = Guid.Parse(a.Metadata["pass_id"]);
        string aSession;
        await using (var db = CreateDbContext()) aSession = (await db.ProPasses.AsNoTracking().SingleAsync(p => p.Id == aId)).StripeSessionId!;
        lock (_checkout.Sessions) _checkout.Sessions[aSession].Status = "expired";
        (await c.PostAsync("/api/billing/pass/checkout", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var b = _checkout.Asked.Last(o => o.ClientReferenceId == user);
        b.LineItems.Single().Price.Should().Be("price_pass_49");
        var bId = Guid.Parse(b.Metadata["pass_id"]);
        string bSession;
        await using (var db = CreateDbContext()) bSession = (await db.ProPasses.AsNoTracking().SingleAsync(p => p.Id == bId)).StripeSessionId!;

        // Even if both were paid (Stripe would refuse the expired one), the account gets one promotion at most and the
        // window sells no more than its seat: the released Checkout and any second pass get the regular terms.
        (await SendAsync(factory.CreateClient(), Event(aSession, user, aId, amountTotal: 4900))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(factory.CreateClient(), Event(bSession, user, bId, amountTotal: 4900))).StatusCode.Should().Be(HttpStatusCode.OK);

        await using var after = CreateDbContext();
        var paid = await after.ProPasses.AsNoTracking().Where(p => p.UserId == user && p.Status == ProPass.Paid).ToListAsync();
        paid.Should().HaveCount(2, "both payments were taken, so both give 12 months");
        paid.Count(p => p.Offer == ProPass.PromotionOffer).Should().BeLessThanOrEqualTo(1);
        (await after.ProPasses.CountAsync(p => p.PromotionId == window.Id && p.Status == ProPass.Paid)).Should().BeLessThanOrEqualTo(1);
        (await ActiveRowAsync(user)).EndsAt.Should().BeCloseTo(DateTime.UtcNow.AddMonths(24), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task A_payment_being_confirmed_is_not_opened_again()
    {
        await NoWindowAsync();
        var user = NewId("pending");
        await SeedUserAsync(user);
        var c = As(Factory(), user);
        (await c.PostAsync("/api/billing/pass/checkout", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var a = _checkout.Asked.Last(o => o.ClientReferenceId == user);
        await using (var db = CreateDbContext())
        {
            var session = (await db.ProPasses.AsNoTracking().SingleAsync(p => p.Id == Guid.Parse(a.Metadata["pass_id"]))).StripeSessionId!;
            lock (_checkout.Sessions) _checkout.Sessions[session].Status = "complete";
        }
        var r = await c.PostAsync("/api/billing/pass/checkout", null);
        r.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("PASS_PAYMENT_PENDING");
    }

    [Fact]
    public async Task A_pass_never_replaces_another_paid_plan()
    {
        var factory = Factory();
        foreach (var (slug, reference, cancelling) in new[] { ("pro", "sub_test_ending", true), ("pro", "admin", false), ("beta", "admin", false) })
        {
            var user = NewId("other" + slug);
            await SeedUserAsync(user);
            await GivePlanAsync(user, slug, reference, cancelling, cancelling ? DateTime.UtcNow.AddDays(20) : null);
            (await As(factory, user).GetFromJsonAsync<JsonElement>("/api/billing/pass")).GetProperty("blockedBy").GetString().Should().Be("plan");
            var r = await As(factory, user).PostAsync("/api/billing/pass/checkout", null);
            r.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{slug} by {reference} is still running");
            (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("PASS_HAS_PLAN");
        }
    }

    [Fact]
    public async Task A_pass_paid_while_a_subscription_renews_cancels_that_subscription_at_Stripe()
    {
        var user = NewId("racesub");
        await SeedUserAsync(user);
        await GivePlanAsync(user, "pro", "sub_test_renewing");
        await SendAsync(Factory().CreateClient(), Event("cs_test_" + Guid.NewGuid().ToString("N"), user));
        _subscriptions.Cancelled.Should().Contain("sub_test_renewing");
        (await ActiveRowAsync(user)).ExternalRef.Should().StartWith("cs_test_");
    }

    [Fact]
    public async Task A_subscription_started_while_a_pass_runs_is_cancelled_at_Stripe_and_one_already_ending_is_left()
    {
        var user = NewId("subafter");
        await SeedUserAsync(user);
        await using (var db = CreateDbContext())
            await db.Plans.Where(p => p.Slug == "pro").ExecuteUpdateAsync(s => s.SetProperty(p => p.StripeMonthlyPriceId, "price_pro_monthly_test"));
        var stripe = Factory().CreateClient();
        await SendAsync(stripe, Event("cs_test_" + Guid.NewGuid().ToString("N"), user));
        var before = await ActiveRowAsync(user);

        (await SendAsync(stripe, SubscriptionEvent("sub_test_new", user, "active", type: "customer.subscription.created"))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SendAsync(stripe, SubscriptionEvent("sub_test_ending", user, "active", cancelAtPeriodEnd: true))).StatusCode.Should().Be(HttpStatusCode.OK);

        _subscriptions.Cancelled.Should().Contain("sub_test_new").And.NotContain("sub_test_ending");
        (await ActiveRowAsync(user)).Id.Should().Be(before.Id, "the pass's row is untouched");
    }

    [Fact]
    public async Task Two_payments_at_the_same_moment_give_twenty_four_months()
    {
        await NoWindowAsync();
        var user = NewId("together");
        await SeedUserAsync(user);
        var factory = Factory();
        var now = DateTime.UtcNow;
        await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
        {
            using var scope = factory.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<ProPasses>().GrantAsync(user, "cs_test_" + Guid.NewGuid().ToString("N"), null, 8900, "eur", now);
        }));
        (await ActiveRowAsync(user)).EndsAt.Should().BeCloseTo(now.AddMonths(24), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Only_a_pass_ends_at_its_end_date_other_rows_are_left_as_they_were()
    {
        // A subscription set to cancel whose last Stripe event hasn't arrived: as before #822, the account keeps Pro.
        var user = NewId("oldsub");
        await SeedUserAsync(user);
        await GivePlanAsync(user, "pro", "sub_test_late", cancelAtPeriodEnd: true, endsAt: DateTime.UtcNow.AddDays(-1));
        using var scope = Factory().Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<IEntitlementService>().GetActivePlanAsync(user))!.Slug.Should().Be("pro");
    }

    [Fact]
    public async Task Pros_yearly_subscription_is_no_longer_sold()
    {
        var user = NewId("yearly");
        await SeedUserAsync(user);
        var factory = Factory();
        var plans = await factory.CreateClient().GetFromJsonAsync<JsonElement>("/api/billing/plans");
        var pro = plans.GetProperty("plans").EnumerateArray().Single(p => p.GetProperty("slug").GetString() == "pro");
        (pro.TryGetProperty("yearlyPrice", out var y) && y.ValueKind != JsonValueKind.Null).Should().BeFalse();
        var r = await As(factory, user).PostAsJsonAsync("/api/billing/checkout", new { planSlug = "pro", interval = "year" });
        r.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("PRO_YEARLY_REPLACED");
    }

    // ── Two currencies, the same numbers (the owner, 13 Dec 2026) ─────

    private static HttpClient From(HttpClient c, string? country = null, string? language = null)
    {
        if (country is not null) c.DefaultRequestHeaders.Add("CF-IPCountry", country);
        if (language is not null) c.DefaultRequestHeaders.Add("Accept-Language", language);
        return c;
    }

    [Fact]
    public async Task A_buyer_in_the_United_States_is_priced_in_dollars_and_everyone_else_in_euros()
    {
        await NoWindowAsync();
        var factory = Factory();
        async Task<(string, long)> Price(HttpClient c)
        {
            var q = await c.GetFromJsonAsync<JsonElement>("/api/billing/pass");
            return (q.GetProperty("currency").GetString()!, q.GetProperty("priceCents").GetInt64());
        }
        (await Price(From(factory.CreateClient(), country: "US"))).Should().Be(("usd", 8900L));
        (await Price(From(factory.CreateClient(), country: "FR"))).Should().Be(("eur", 8900L));
        (await Price(From(factory.CreateClient(), country: "GB", language: "en-US"))).Should().Be(("eur", 8900L), "the country decides, never the language");
        (await Price(From(factory.CreateClient(), language: "en-US,en;q=0.9"))).Should().Be(("eur", 8900L), "no country: euros, whatever the language");
        (await Price(From(factory.CreateClient(), country: "XX"))).Should().Be(("eur", 8900L), "an unknown country: euros");
        (await Price(From(factory.CreateClient(), country: "T1"))).Should().Be(("eur", 8900L), "Tor: euros");
        (await Price(factory.CreateClient())).Should().Be(("eur", 8900L), "no signal: euros");
    }

    [Fact]
    public async Task The_promotion_and_the_Checkout_are_in_the_buyers_currency_and_a_dollar_payment_is_granted()
    {
        await WindowAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(5));
        var user = NewId("usd");
        await SeedUserAsync(user);
        var factory = Factory();
        var c = From(As(factory, user), country: "US");

        var q = await c.GetFromJsonAsync<JsonElement>("/api/billing/pass");
        (q.GetProperty("currency").GetString(), q.GetProperty("priceCents").GetInt64(), q.GetProperty("regularCents").GetInt64())
            .Should().Be(("usd", 4900L, 8900L));
        q.GetProperty("promotion").GetProperty("priceCents").GetInt64().Should().Be(4900);

        (await c.PostAsync("/api/billing/pass/checkout", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var asked = _checkout.Asked.Last(o => o.ClientReferenceId == user);
        (asked.Currency, asked.LineItems.Single().Price).Should().Be(("usd", "price_pass_49"), "one price, its USD option chosen by the server");
        asked.Metadata["currency"].Should().Be("usd");

        var passId = Guid.Parse(asked.Metadata["pass_id"]);
        string session;
        await using (var db = CreateDbContext()) session = (await db.ProPasses.AsNoTracking().SingleAsync(p => p.Id == passId)).StripeSessionId!;
        (await SendAsync(factory.CreateClient(), Event(session, user, passId, amountTotal: 4900, currency: "usd"))).StatusCode.Should().Be(HttpStatusCode.OK);
        await using var after = CreateDbContext();
        var pass = await after.ProPasses.AsNoTracking().SingleAsync(p => p.Id == passId);
        (pass.Status, pass.Offer, pass.AmountPaid, pass.Currency).Should().Be((ProPass.Paid, ProPass.PromotionOffer, 4900L, "usd"));
        (await ActiveRowAsync(user)).AiCreditsPerMonth.Should().Be(400);
    }

    [Fact]
    public void Each_offer_has_its_price_in_euros_and_in_dollars_and_no_other_currency()
    {
        var o = new ProPassOptions();
        (o.CentsFor("eur", false), o.CentsFor("EUR", true), o.CentsFor("usd", false), o.CentsFor("usd", true))
            .Should().Be((8900L, 4900L, 8900L, 4900L));
        o.CentsFor("gbp", false).Should().BeNull();
        o.CentsFor(null, false).Should().BeNull();
    }

    // ── Review of #822, round 3: a second click while Stripe is still opening the first Checkout ──

    [Fact]
    public async Task A_second_click_while_Stripe_opens_the_first_Checkout_waits_for_it_and_never_opens_another()
    {
        // The reviewer's proof (two clicks about a second apart, Stripe slow): it opened two payable €49 Checkouts.
        var window = await WindowAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(5), seats: 1);
        var user = NewId("sametime");
        await SeedUserAsync(user);
        var factory = Factory();
        var gate = new TaskCompletionSource();
        _checkout.Gate = gate;

        var firstClick = As(factory, user).PostAsync("/api/billing/pass/checkout", null);
        await WaitUntilAsync(() => _checkout.Asked.Any(o => o.ClientReferenceId == user));
        var second = await As(factory, user).PostAsync("/api/billing/pass/checkout", null);
        second.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await second.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("PASS_CHECKOUT_PENDING");

        gate.SetResult();
        var first = await firstClick;
        var url = (await first.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();
        // The page asks again a moment later, and is sent to the Checkout now open.
        var retry = (await (await As(factory, user).PostAsync("/api/billing/pass/checkout", null)).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();
        retry.Should().Be(url);

        var asked = _checkout.Asked.Where(o => o.ClientReferenceId == user).ToList();
        asked.Should().HaveCount(1, "one Checkout for the account");
        var id = Guid.Parse(asked[0].Metadata["pass_id"]);
        string session;
        await using (var db = CreateDbContext()) session = (await db.ProPasses.AsNoTracking().SingleAsync(p => p.Id == id)).StripeSessionId!;
        await SendAsync(factory.CreateClient(), Event(session, user, id, amountTotal: 4900));
        await using var after = CreateDbContext();
        (await after.ProPasses.Where(p => p.UserId == user && p.Status == ProPass.Paid).SumAsync(p => p.AmountPaid ?? 0)).Should().Be(4900);
        (await after.ProPasses.CountAsync(p => p.PromotionId == window.Id && p.Status == ProPass.Paid)).Should().Be(1);
        (await ActiveRowAsync(user)).EndsAt.Should().BeCloseTo(DateTime.UtcNow.AddMonths(12), TimeSpan.FromMinutes(5));
    }

    [Fact]
    public async Task A_Checkout_whose_reservation_was_given_up_while_Stripe_opened_it_is_expired_and_the_buyer_sent_to_the_open_one()
    {
        await WindowAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(5), seats: 1);
        var user = NewId("late");
        await SeedUserAsync(user);
        var factory = Factory();
        var gate = new TaskCompletionSource();
        _checkout.Gate = gate;

        var firstClick = As(factory, user).PostAsync("/api/billing/pass/checkout", null);
        await WaitUntilAsync(() => _checkout.Asked.Any(o => o.ClientReferenceId == user));
        // Stripe is slower than the minute a reservation waits for its Checkout: the next click gives it up.
        await using (var db = CreateDbContext())
            await db.ProPasses.Where(p => p.UserId == user).ExecuteUpdateAsync(s => s.SetProperty(p => p.CreatedAt, DateTime.UtcNow.AddMinutes(-2)));
        var secondUrl = (await (await As(factory, user).PostAsync("/api/billing/pass/checkout", null)).Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("url").GetString();

        gate.SetResult();
        var firstUrl = (await (await firstClick).Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString();

        firstUrl.Should().Be(secondUrl, "the late Checkout is never given out: the buyer goes to the open one");
        _checkout.Expired.Should().ContainSingle("the late Checkout is expired at Stripe, so it can't be paid");
        _checkout.Sessions[_checkout.Expired[0]].Status.Should().Be("expired");
        await using var after = CreateDbContext();
        (await after.ProPasses.CountAsync(p => p.UserId == user && p.Status == ProPass.Reserved)).Should().Be(1);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(50);
        condition().Should().BeTrue("the condition was awaited for 10 s");
    }

    // ── Refusals ──────────────────────────────────────────────────────

    [Fact]
    public async Task A_renewing_subscription_is_cancelled_first_and_without_Stripe_nothing_opens()
    {
        var user = NewId("sub");
        await SeedUserAsync(user);
        await using (var db = CreateDbContext())
        {
            var pro = await db.Plans.SingleAsync(p => p.Slug == "pro");
            db.UserPlans.Add(new UserPlan { Id = Guid.NewGuid(), UserId = user, PlanId = pro.Id, Status = "active", ExternalRef = "sub_test_123", StartedAt = DateTime.UtcNow });
            await db.SaveChangesAsync();
        }
        var factory = Factory();
        (await As(factory, user).GetFromJsonAsync<JsonElement>("/api/billing/pass")).GetProperty("blockedBy").GetString().Should().Be("subscription");
        var refused = await As(factory, user).PostAsync("/api/billing/pass/checkout", null);
        refused.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString().Should().Be("PASS_HAS_SUBSCRIPTION");

        var other = NewId("nostripe");
        await SeedUserAsync(other);
        (await As(Factory(configured: false), other).PostAsync("/api/billing/pass/checkout", null)).StatusCode
            .Should().Be(HttpStatusCode.ServiceUnavailable);
        (await Factory(configured: false).CreateClient().GetFromJsonAsync<JsonElement>("/api/billing/pass")).GetProperty("onSale")
            .GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task When_Stripe_fails_to_open_the_Checkout_the_seat_is_given_back()
    {
        var window = await WindowAsync(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow.AddDays(5), seats: 1);
        var user = NewId("stripefail");
        await SeedUserAsync(user);
        _checkout.Fails = new StripeException("Stripe is down");
        try
        {
            var r = await As(Factory(), user).PostAsync("/api/billing/pass/checkout", null);
            r.IsSuccessStatusCode.Should().BeFalse();
        }
        finally { _checkout.Fails = null; }
        await using var db = CreateDbContext();
        (await db.ProPasses.AsNoTracking().SingleAsync(p => p.UserId == user)).Status.Should().Be(ProPass.Released);
        using var scope = Factory().Services.CreateScope();
        (await scope.ServiceProvider.GetRequiredService<ProPasses>().SeatsTakenAsync(window.Id, DateTime.UtcNow)).Should().Be(0);
    }
}
