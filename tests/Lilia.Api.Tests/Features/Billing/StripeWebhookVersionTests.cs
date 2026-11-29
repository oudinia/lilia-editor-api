using System.Security.Cryptography;
using System.Text;
using Stripe;

namespace Lilia.Api.Tests.Features.Billing;

/// <summary>
/// 29 Nov 2026: the first credit pack bought on production added nothing. Stripe sends events in the API version
/// fixed on the webhook endpoint (2025-04-30.basil); Stripe.net 51 refused any version but its own, so the webhook
/// answered 400. The event is now read whatever its version; a wrong signature is still refused.
/// </summary>
public class StripeWebhookVersionTests
{
    private const string Secret = "whsec_test_not_a_real_secret";
    private const string Payload = """
        {"id":"evt_1","object":"event","api_version":"2025-04-30.basil","type":"checkout.session.completed",
         "data":{"object":{"id":"cs_1","object":"checkout.session","mode":"payment","payment_status":"paid",
           "metadata":{"kind":"ask_pack","pack":"small","user_id":"u1"}}}}
        """;

    private static string Sign(string payload, string secret)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var mac = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{t}.{payload}"));
        return $"t={t},v1={Convert.ToHexString(mac).ToLowerInvariant()}";
    }

    [Fact]
    public void An_event_in_the_endpoints_older_api_version_is_read()
    {
        var e = Lilia.Api.Services.BillingService.ParseWebhookEvent(Payload, Sign(Payload, Secret), Secret);
        Assert.Equal("checkout.session.completed", e.Type);
        var session = Assert.IsType<Stripe.Checkout.Session>(e.Data.Object);
        Assert.Equal("ask_pack", session.Metadata["kind"]);
        Assert.Equal("paid", session.PaymentStatus);
    }

    [Fact]
    public void A_wrong_signature_is_still_refused() =>
        Assert.Throws<StripeException>(() =>
            Lilia.Api.Services.BillingService.ParseWebhookEvent(Payload, Sign(Payload, "whsec_other"), Secret));
}
