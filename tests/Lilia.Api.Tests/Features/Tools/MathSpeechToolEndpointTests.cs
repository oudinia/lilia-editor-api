using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Lilia.Api.Tests.Features.Tools;

/// <summary>
/// <c>POST /api/tools/math-speech</c>, the public "Hear your formula" tool (13 Dec 2026), over HTTP: no sign-in, the
/// words and MathML back, CORS for liliaeditor.com only, the limit per address (a minute and a day, Cloudflare's header
/// naming the visitor behind the tunnel), and 503 when <c>MathSpeech:Enabled</c> is false.
/// </summary>
public class MathSpeechToolEndpointTests : IntegrationTestBase
{
    private const string Route = "/api/tools/math-speech";

    public MathSpeechToolEndpointTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static HttpClient Anonymous(WebApplicationFactory<Program> factory, string ip)
    {
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-Anonymous", "true");
        c.DefaultRequestHeaders.Add("CF-Connecting-IP", ip);
        return c;
    }

    private WebApplicationFactory<Program> With(params (string Key, string Value)[] settings) =>
        Fixture.Factory.WithWebHostBuilder(b =>
        {
            foreach (var (k, v) in settings) b.UseSetting(k, v);
        });

    private static async Task<JsonElement> Json(HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    [Fact]
    public async Task Signed_out_a_formula_comes_back_in_words_and_MathML()
    {
        var r = await Anonymous(Fixture.Factory, "198.51.100.10").PostAsJsonAsync(Route, new { latex = @"\frac{a}{b}" });

        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        r.Headers.CacheControl?.NoStore.Should().BeTrue();
        var body = await Json(r);
        body.GetProperty("speech").GetString().Should().Be("a over b");
        body.GetProperty("mathml").GetString().Should().StartWith("<math").And.Contain("alttext=\"a over b\"");
    }

    [Fact]
    public async Task The_site_sends_the_json_as_text_plain_a_simple_request_with_no_preflight()
    {
        var client = Anonymous(Fixture.Factory, "198.51.100.13");
        var q = new HttpRequestMessage(HttpMethod.Post, Route)
        {
            Content = new StringContent("{\"latex\":\"x^2\"}", System.Text.Encoding.UTF8, "text/plain"),
        };
        q.Headers.Add("Origin", "https://liliaeditor.com");
        var r = await client.SendAsync(q);

        r.StatusCode.Should().Be(HttpStatusCode.OK, await r.Content.ReadAsStringAsync());
        r.Headers.GetValues("Access-Control-Allow-Origin").Should().Contain("https://liliaeditor.com");
        (await Json(r)).GetProperty("speech").GetString().Should().Be("x squared");

        var broken = await client.PostAsync(Route, new StringContent("not json", System.Text.Encoding.UTF8, "text/plain"));
        broken.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(broken)).GetProperty("code").GetString().Should().Be("bad-request");
    }

    [Fact]
    public async Task Too_long_and_invalid_formulas_get_a_readable_400()
    {
        var client = Anonymous(Fixture.Factory, "198.51.100.11");

        var tooLong = await client.PostAsJsonAsync(Route, new { latex = new string('x', 2001) });
        tooLong.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(tooLong)).GetProperty("code").GetString().Should().Be("too-long");

        var invalid = await client.PostAsJsonAsync(Route, new { latex = @"\frac{a}{" });
        invalid.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await Json(invalid);
        body.GetProperty("code").GetString().Should().Be("invalid-latex");
        body.GetProperty("message").GetString().Should().StartWith("This formula couldn't be read. A { has no matching }. Details: ");

        var input = await client.PostAsJsonAsync(Route, new { latex = @"\input{/etc/passwd}" });
        input.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(input)).GetProperty("code").GetString().Should().Be("not-allowed");
    }

    [Fact]
    public async Task The_site_may_call_it_from_the_browser_and_other_sites_may_not()
    {
        var client = Fixture.Factory.CreateClient();
        async Task<HttpResponseMessage> Preflight(string origin)
        {
            var q = new HttpRequestMessage(HttpMethod.Options, Route);
            q.Headers.Add("Origin", origin);
            q.Headers.Add("Access-Control-Request-Method", "POST");
            q.Headers.Add("Access-Control-Request-Headers", "content-type");
            return await client.SendAsync(q);
        }

        var site = await Preflight("https://liliaeditor.com");
        site.Headers.GetValues("Access-Control-Allow-Origin").Should().ContainSingle().Which.Should().Be("https://liliaeditor.com");
        site.Headers.GetValues("Access-Control-Allow-Methods").Single().Should().Contain("POST");

        var other = await Preflight("https://evil.example");
        other.Headers.Contains("Access-Control-Allow-Origin").Should().BeFalse();

        // The actual call carries the header too.
        var post = new HttpRequestMessage(HttpMethod.Post, Route) { Content = JsonContent.Create(new { latex = "" }) };
        post.Headers.Add("Origin", "https://liliaeditor.com");
        post.Headers.Add("X-Test-Anonymous", "true");
        post.Headers.Add("CF-Connecting-IP", "198.51.100.12");
        (await client.SendAsync(post)).Headers.GetValues("Access-Control-Allow-Origin").Should().Contain("https://liliaeditor.com");
    }

    [Fact]
    public async Task Past_the_minutes_limit_an_address_gets_429_and_another_address_does_not()
    {
        using var factory = With(("RateLimit:MathSpeechToolPerMinute", "3"));
        var client = Anonymous(factory, "203.0.113.20");
        for (var i = 0; i < 3; i++)
            (await client.PostAsJsonAsync(Route, new { latex = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest, $"call {i + 1} is within the limit");

        var over = await client.PostAsJsonAsync(Route, new { latex = "x" });
        over.StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
        (await Json(over)).GetProperty("code").GetString().Should().Be("rate-limited");
        over.Headers.RetryAfter.Should().NotBeNull();

        (await Anonymous(factory, "203.0.113.21").PostAsJsonAsync(Route, new { latex = "" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest, "each address has its own budget");
    }

    [Fact]
    public async Task Past_the_days_limit_an_address_gets_429()
    {
        using var factory = With(("RateLimit:MathSpeechToolPerMinute", "100"), ("RateLimit:MathSpeechToolPerDay", "2"));
        var client = Anonymous(factory, "203.0.113.30");
        (await client.PostAsJsonAsync(Route, new { latex = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Route, new { latex = "" })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await client.PostAsJsonAsync(Route, new { latex = "" })).StatusCode.Should().Be(HttpStatusCode.TooManyRequests);
    }

    [Fact]
    public async Task Switched_off_it_answers_503_with_a_clear_message()
    {
        using var factory = With(("MathSpeech:Enabled", "false"));
        var r = await Anonymous(factory, "203.0.113.40").PostAsJsonAsync(Route, new { latex = @"\frac{a}{b}" });

        r.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
        var body = await Json(r);
        body.GetProperty("code").GetString().Should().Be("disabled");
        body.GetProperty("message").GetString().Should().Contain("switched off");
    }
}
