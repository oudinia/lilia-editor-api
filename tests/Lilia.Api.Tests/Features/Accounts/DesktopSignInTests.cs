using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.Desktop;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lilia.Api.Tests.Features.Accounts;

/// <summary>
/// Signing in to the desktop app (Dec 2026): the website asks for a one-time code after a recent check, the app
/// exchanges it with its PKCE verifier, renews its tokens, and is kept off the account's own routes.
/// </summary>
public class DesktopSignInTests : IntegrationTestBase
{
    public DesktopSignInTests(TestDatabaseFixture fixture) : base(fixture) { }

    private const int Port = 49152;

    private static string Session(params (string Type, DateTime At)[] factors) => JsonSerializer.Serialize(new
    {
        id = "session-desktop-1",
        authentication_factors = factors.Select(f => new { type = f.Type, last_authenticated_at = f.At.ToString("O") }),
    });

    /// <summary>The website, signed in with a Stytch session that has these factors.</summary>
    private HttpClient Browser(string id, string? session)
    {
        var c = CreateClientAs(id);
        if (session is not null) c.DefaultRequestHeaders.Add("X-Test-StytchSession", session);
        return c;
    }

    /// <summary>The app: no sign-in of the test kind, only its own token when it has one.</summary>
    private HttpClient App(string? accessToken = null)
    {
        var c = CreateAnonymousClient();
        if (accessToken is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return c;
    }

    private static (string Verifier, string Challenge) Pkce()
    {
        var verifier = Convert.ToBase64String(RandomNumberGenerator.GetBytes(48)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return (verifier, DesktopSignInService.ChallengeOf(verifier));
    }

    private async Task<string> Author(bool twoStep = false)
    {
        var id = $"desk-{Guid.NewGuid():N}"[..20];
        await SeedUserAsync(id);
        if (twoStep)
        {
            await using var db = CreateDbContext();
            (await db.Users.FirstAsync(u => u.Id == id)).TwoStepEnabled = true;
            await db.SaveChangesAsync();
        }
        return id;
    }

    private static Task<HttpResponseMessage> AskForCode(HttpClient browser, string challenge, int port = Port) =>
        browser.PostAsJsonAsync("/api/desktop/codes", new { codeChallenge = challenge, redirectPort = port });

    private static async Task<string> CodeFrom(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString()!;
    }

    private Task<HttpResponseMessage> Exchange(string code, string verifier, int port = Port, string version = "1.0.0") =>
        App().PostAsJsonAsync("/api/desktop/token", new
        {
            grantType = "authorization_code", code, codeVerifier = verifier, redirectPort = port,
            deviceName = "Test PC", platform = "windows", appVersion = version,
        });

    private Task<HttpResponseMessage> Renew(string refreshToken, string version = "1.0.0") =>
        App().PostAsJsonAsync("/api/desktop/token", new { grantType = "refresh_token", refreshToken, appVersion = version });

    private static async Task<(string Access, string Refresh)> Tokens(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        return (json.GetProperty("accessToken").GetString()!, json.GetProperty("refreshToken").GetString()!);
    }

    /// <summary>A signed-in app for a new author (a password sign-in a minute ago).</summary>
    private async Task<(string UserId, string Access, string Refresh)> SignedInApp(bool twoStep = false)
    {
        var id = await Author(twoStep);
        var now = DateTime.UtcNow;
        var session = twoStep ? Session(("password", now.AddMinutes(-1)), ("totp", now.AddMinutes(-1))) : Session(("password", now.AddMinutes(-1)));
        var (verifier, challenge) = Pkce();
        var code = await CodeFrom(await AskForCode(Browser(id, session), challenge));
        var (access, refresh) = await Tokens(await Exchange(code, verifier));
        return (id, access, refresh);
    }

    private static async Task<string?> ErrorOf(HttpResponseMessage res)
    {
        var json = await res.Content.ReadFromJsonAsync<JsonElement>();
        return json.TryGetProperty("error", out var e) ? e.GetString() : json.TryGetProperty("code", out var c) ? c.GetString() : null;
    }

    // ── The whole flow ──────────────────────────────────────────────────────

    [Fact]
    public async Task The_app_signs_in_reaches_documents_and_renews()
    {
        var (id, access, refresh) = await SignedInApp();
        access.Should().StartWith("lda_");
        refresh.Should().StartWith("ldr_");

        (await App(access).GetAsync("/api/me/profile")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await App(access).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.OK);

        var (access2, refresh2) = await Tokens(await Renew(refresh));
        access2.Should().NotBe(access);
        refresh2.Should().NotBe(refresh);
        (await App(access2).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await App(access).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a renewal replaces the access token");

        await using var db = CreateDbContext();
        var row = await db.DesktopSessions.SingleAsync(s => s.UserId == id);
        row.AccessHash.Should().NotContain(access2).And.HaveLength(64, "only hashes are stored");
        row.DeviceName.Should().Be("Test PC");
    }

    [Fact]
    public async Task An_unknown_token_is_refused_and_not_remembered()
    {
        var token = "lda_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var res = await App(token).GetAsync("/api/documents");
        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ErrorOf(res)).Should().Be("DESKTOP_TOKEN_INVALID");

        var cache = Fixture.Factory.Services.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
        cache.TryGetValue(DesktopSignInService.CacheKey(DesktopSignInService.Hash(token)), out _)
            .Should().BeFalse("made-up tokens arrive before the rate limiter, so a miss is not cached");

        var (_, access, _) = await SignedInApp();
        (await App(access).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.OK);
        cache.TryGetValue(DesktopSignInService.CacheKey(DesktopSignInService.Hash(access)), out _).Should().BeTrue("a hit is");
    }

    [Fact]
    public async Task Old_codes_go_whoever_they_were_for()
    {
        var gone = await Author();
        var hash = DesktopSignInService.Hash("old-code-" + Guid.NewGuid());
        await using (var db = CreateDbContext())
        {
            db.DesktopCodes.Add(new Lilia.Core.Entities.DesktopCode
            {
                CodeHash = hash, UserId = gone, CodeChallenge = Pkce().Challenge, RedirectPort = Port,
                CreatedAt = DateTime.UtcNow.AddHours(-3), ExpiresAt = DateTime.UtcNow.AddHours(-2),
            });
            await db.SaveChangesAsync();
        }
        var someoneElse = await Author();
        await CodeFrom(await AskForCode(Browser(someoneElse, Session(("password", DateTime.UtcNow))), Pkce().Challenge));

        await using (var db = CreateDbContext())
            (await db.DesktopCodes.AnyAsync(c => c.CodeHash == hash)).Should().BeFalse();
    }

    // ── The code ────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_code_works_once()
    {
        var id = await Author();
        var (verifier, challenge) = Pkce();
        var code = await CodeFrom(await AskForCode(Browser(id, Session(("password", DateTime.UtcNow))), challenge));

        (await Exchange(code, verifier)).StatusCode.Should().Be(HttpStatusCode.OK);
        var again = await Exchange(code, verifier);
        again.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await ErrorOf(again)).Should().Be("invalid_grant");
    }

    [Fact]
    public async Task A_code_needs_its_verifier_and_its_port_and_a_failed_try_spends_it()
    {
        var id = await Author();
        var browser = Browser(id, Session(("password", DateTime.UtcNow)));

        var (verifier, challenge) = Pkce();
        var code = await CodeFrom(await AskForCode(browser, challenge));
        (await ErrorOf(await Exchange(code, Pkce().Verifier))).Should().Be("invalid_grant", "another verifier");
        (await ErrorOf(await Exchange(code, verifier))).Should().Be("invalid_grant", "the failed try spent the code");

        (verifier, challenge) = Pkce();
        code = await CodeFrom(await AskForCode(browser, challenge));
        (await ErrorOf(await Exchange(code, verifier, Port + 1))).Should().Be("invalid_grant", "another port");
    }

    [Fact]
    public async Task A_code_lasts_a_minute()
    {
        var id = await Author();
        var (verifier, challenge) = Pkce();
        var code = await CodeFrom(await AskForCode(Browser(id, Session(("password", DateTime.UtcNow))), challenge));
        await using (var db = CreateDbContext())
        {
            var row = await db.DesktopCodes.SingleAsync(c => c.CodeHash == DesktopSignInService.Hash(code));
            row.ExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        (await ErrorOf(await Exchange(code, verifier))).Should().Be("invalid_grant");
    }

    [Theory]
    [InlineData("short", Port)]
    [InlineData(null, Port)]
    [InlineData("valid", 80)]
    public async Task A_code_needs_a_challenge_and_a_high_port(string? challenge, int port)
    {
        var id = await Author();
        var c = challenge == "valid" ? Pkce().Challenge : challenge;
        (await AskForCode(Browser(id, Session(("password", DateTime.UtcNow))), c!, port)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ── The 10-minute rule ──────────────────────────────────────────────────

    [Fact]
    public async Task Without_two_step_a_code_needs_a_sign_in_in_the_last_10_minutes()
    {
        var id = await Author();
        var now = DateTime.UtcNow;
        var stale = await AskForCode(Browser(id, Session(("password", now.AddMinutes(-11)))), Pkce().Challenge);
        stale.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorOf(stale)).Should().Be("REAUTH_REQUIRED");

        (await AskForCode(Browser(id, Session(("oauth", now.AddMinutes(-9)))), Pkce().Challenge)).StatusCode.Should().Be(HttpStatusCode.OK, "a Google sign-in counts");
    }

    [Fact]
    public async Task With_two_step_a_code_needs_a_second_step_in_the_last_10_minutes()
    {
        var id = await Author(twoStep: true);
        var now = DateTime.UtcNow;
        var passwordOnly = await AskForCode(Browser(id, Session(("password", now))), Pkce().Challenge);
        passwordOnly.StatusCode.Should().Be(HttpStatusCode.Forbidden, "the two-step check refuses a session without the second step");

        var staleCode = await AskForCode(Browser(id, Session(("password", now), ("totp", now.AddMinutes(-11)))), Pkce().Challenge);
        staleCode.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorOf(staleCode)).Should().Be("REAUTH_REQUIRED");

        (await AskForCode(Browser(id, Session(("password", now.AddHours(-3)), ("totp", now.AddMinutes(-2)))), Pkce().Challenge))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Only_a_browser_session_gets_a_code()
    {
        var id = await Author();
        var noSession = await AskForCode(Browser(id, null), Pkce().Challenge);
        noSession.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorOf(noSession)).Should().Be("BROWSER_SESSION_REQUIRED");

        var app = Browser(id, Session(("password", DateTime.UtcNow)));
        app.DefaultRequestHeaders.Add("X-Test-ClientId", "connected-app-1");
        (await AskForCode(app, Pkce().Challenge)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a connected app's token");

        var (_, access, _) = await SignedInApp();
        (await AskForCode(App(access), Pkce().Challenge)).StatusCode.Should().Be(HttpStatusCode.Forbidden, "a desktop session never mints another");
    }

    // ── Renewal ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_replaced_renewal_token_that_comes_back_ends_the_session()
    {
        var (_, _, first) = await SignedInApp();
        var (access2, second) = await Tokens(await Renew(first));

        (await ErrorOf(await Renew(first))).Should().Be("invalid_grant");
        (await App(access2).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the session ended");
        (await ErrorOf(await Renew(second))).Should().Be("invalid_grant", "the current renewal token ended with it");
    }

    [Fact]
    public async Task Renewal_stops_30_days_after_the_last_one_and_90_days_after_sign_in()
    {
        var (id, _, refresh) = await SignedInApp();
        await using (var db = CreateDbContext())
        {
            var s = await db.DesktopSessions.SingleAsync(x => x.UserId == id);
            (s.ExpiresAt - s.CreatedAt).Should().Be(TimeSpan.FromDays(90));
            (s.IdleExpiresAt - s.LastUsedAt).Should().Be(TimeSpan.FromDays(30));
            s.IdleExpiresAt = DateTime.UtcNow.AddSeconds(-1);
            await db.SaveChangesAsync();
        }
        (await ErrorOf(await Renew(refresh))).Should().Be("invalid_grant");
    }

    [Fact]
    public async Task A_two_step_account_s_session_lasts_30_days()
    {
        var (id, _, _) = await SignedInApp(twoStep: true);
        await using var db = CreateDbContext();
        var s = await db.DesktopSessions.SingleAsync(x => x.UserId == id);
        s.TwoStepPassed.Should().BeTrue();
        (s.ExpiresAt - s.CreatedAt).Should().Be(TimeSpan.FromDays(30));
    }

    [Fact]
    public async Task Turning_two_step_on_later_asks_the_app_to_sign_in_again()
    {
        var (id, access, refresh) = await SignedInApp();
        await using (var db = CreateDbContext())
        {
            (await db.Users.FirstAsync(u => u.Id == id)).TwoStepEnabled = true;
            await db.SaveChangesAsync();
        }
        // Whether two-step is on is cached for 30 s: forget it, as 30 s would.
        using var scope = Fixture.Factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>()
            .Remove(Lilia.Api.Services.AccountSecurityService.CacheKey(id));

        var res = await App(access).GetAsync("/api/documents");
        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ErrorOf(res)).Should().Be("DESKTOP_NEEDS_SIGN_IN");
        (await ErrorOf(await Renew(refresh))).Should().Be("invalid_grant");
    }

    // ── Ending sessions: the sid check ──────────────────────────────────────

    [Fact]
    public async Task Ending_a_session_in_Settings_stops_its_token_at_once()
    {
        var (id, access, refresh) = await SignedInApp();
        var browser = Browser(id, Session(("password", DateTime.UtcNow)));

        var list = await browser.GetFromJsonAsync<JsonElement>("/api/me/sessions");
        var desktop = list.EnumerateArray().Single(s => s.GetProperty("kind").GetString() == "desktop");
        desktop.GetProperty("device").GetString().Should().Contain("Lilia for Windows 1.0.0").And.Contain("Test PC");

        (await browser.PostAsync($"/api/me/sessions/revoke?id={desktop.GetProperty("id").GetString()}", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await App(access).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        (await ErrorOf(await Renew(refresh))).Should().Be("invalid_grant");
    }

    [Fact]
    public async Task Sign_out_everywhere_a_password_change_and_the_app_s_sign_out_end_sessions()
    {
        var (id, a1, _) = await SignedInApp();
        var browser = Browser(id, Session(("password", DateTime.UtcNow)));
        (await browser.PostAsync("/api/me/sessions/revoke", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await App(a1).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "sign out everywhere");

        var (id2, a2, _) = await SignedInApp();
        (await Browser(id2, Session(("password", DateTime.UtcNow))).PostAsync("/api/me/password-changed", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await App(a2).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "a password change");

        var (_, a3, r3) = await SignedInApp();
        (await App(a3).PostAsync("/api/desktop/sign-out", null)).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await App(a3).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized, "the app's own sign-out");
        (await ErrorOf(await Renew(r3))).Should().Be("invalid_grant");
    }

    [Fact]
    public async Task Deleting_the_account_ends_its_sessions()
    {
        var (id, access, _) = await SignedInApp();
        var email = $"{id}@lilia.test";
        var browser = CreateClientAs(id, email);
        browser.DefaultRequestHeaders.Add("X-Test-StytchSession", Session(("password", DateTime.UtcNow)));
        (await browser.PostAsJsonAsync("/api/me/delete", new { confirmEmail = email })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await App(access).GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    // ── Versions ────────────────────────────────────────────────────────────

    [Fact]
    public void Versions_below_the_minimum_are_refused()
    {
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Desktop:MinimumVersion"] = "1.2.0" }).Build();
        var service = new DesktopSignInService(null!, null!, null!, config, null!);
        service.VersionAllowed("1.2.0").Should().BeTrue();
        service.VersionAllowed("1.10.1-beta.2").Should().BeTrue();
        service.VersionAllowed("1.1.9").Should().BeFalse();
        service.VersionAllowed("garbage").Should().BeFalse();
        new DesktopSignInService(null!, null!, null!, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), null!)
            .VersionAllowed("0.0.1").Should().BeTrue("no minimum set");
    }

    // ── The boundary ────────────────────────────────────────────────────────

    [Theory]
    [InlineData("POST", "/api/me/delete")]
    [InlineData("POST", "/api/me/restore")]
    [InlineData("PUT", "/api/me/two-step")]
    [InlineData("POST", "/api/me/two-step/email/send")]
    [InlineData("GET", "/api/me/trusted-devices")]
    [InlineData("POST", "/api/me/sessions/revoke")]
    [InlineData("POST", "/api/me/connected-apps/approve")]
    [InlineData("POST", "/api/me/password-changed")]
    [InlineData("POST", "/api/billing/checkout")]
    [InlineData("POST", "/api/billing/portal")]
    [InlineData("POST", "/api/billing/ask-packs/checkout")]
    [InlineData("POST", "/api/auth/send-password-reset")]
    [InlineData("POST", "/api/auth/sign-out")]
    [InlineData("GET", "/api/admin/storage-usage")]
    public async Task A_desktop_token_can_t_reach_the_account_s_own_routes(string method, string path)
    {
        var (_, access, _) = await SignedInApp();
        var res = await App(access).SendAsync(new HttpRequestMessage(new HttpMethod(method), path) { Content = JsonContent.Create(new { }) });
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ErrorOf(res)).Should().Be("desktop_token");
    }

    [Fact]
    public void The_app_is_never_an_admin_even_for_an_admin()
    {
        System.Security.Claims.ClaimsPrincipal As(bool desktop)
        {
            var claims = new List<System.Security.Claims.Claim> { new("sub", "owner-1"), new("email", "owner@lilia.test") };
            if (desktop) claims.Add(new(Lilia.Api.Features.Desktop.Contracts.DesktopClaims.ClientClaim, Lilia.Api.Features.Desktop.Contracts.DesktopClaims.ClientValue));
            return new(new System.Security.Claims.ClaimsIdentity(claims, "test"));
        }
        Lilia.Api.Security.AdminPolicy.IsAdmin(As(desktop: false), "owner-1").Should().BeTrue();
        Lilia.Api.Security.AdminPolicy.IsAdmin(As(desktop: true), "owner-1").Should().BeFalse();
        Lilia.Api.Security.AdminPolicy.IsAdmin(As(desktop: true), "owner@lilia.test").Should().BeFalse();
    }

    [Fact]
    public async Task A_desktop_token_can_list_sessions_and_export()
    {
        var (_, access, _) = await SignedInApp();
        var sessions = await App(access).GetFromJsonAsync<JsonElement>("/api/me/sessions");
        sessions.EnumerateArray().First().GetProperty("current").GetBoolean().Should().BeTrue("this app's own session comes first");
        (await App(access).GetAsync("/api/me/export")).StatusCode.Should().NotBe(HttpStatusCode.Forbidden);
    }

    /// <summary>
    /// Every route under the account's prefixes is either closed to the app or open on purpose; a new one fails
    /// here until it is put in one list or the other.
    /// </summary>
    private static readonly string[] OpenToTheApp =
    [
        "GET /api/me/plan",
        "GET /api/me/credits",
        // One wallet (15 Dec 2026): the monthly credits and export prices the export screens show.
        "GET /api/me/wallet",
        "GET /api/me/profile",
        "PUT /api/me/profile",
        "GET /api/me/legal",
        "POST /api/me/legal",
        "POST /api/me/export",
        "GET /api/me/export",
        "GET /api/me/export/{id:guid}/download",
        "GET /api/me/account",
        "GET /api/me/security",
        "GET /api/me/sessions",
        "POST /api/me/steps/entry",
        "GET /api/me/onboarding",
        "POST /api/me/onboarding/{step}",
        "GET /api/billing/plans",
        "GET /api/billing/packs",
        "GET /api/billing/ask-packs",
        "GET /api/billing/pass",
        "POST /api/desktop/token",
        "POST /api/desktop/sign-out",
        "GET /api/auth/me",
    ];

    [Fact]
    public void Every_account_route_is_closed_to_the_app_or_open_on_purpose()
    {
        var routes = new List<string>();
        foreach (var e in Fixture.Factory.Services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>())
        {
            if (e.Metadata.GetMetadata<ControllerActionDescriptor>() is null) continue;
            var path = "/" + e.RoutePattern.RawText!.TrimStart('/');
            if (!DesktopBoundary.Watched.Any(w => path.StartsWith(w + "/", StringComparison.OrdinalIgnoreCase) || path.Equals(w, StringComparison.OrdinalIgnoreCase))) continue;
            foreach (var verb in e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["*"])
                routes.Add($"{verb} {path}");
        }
        routes.Should().HaveCountGreaterThan(20, "the walk would pass vacuously if it found nothing");

        var undecided = routes.Where(r => !OpenToTheApp.Contains(r) && DesktopBoundary.Allowed(new Microsoft.AspNetCore.Http.PathString(r.Split(' ', 2)[1]))).ToList();
        undecided.Should().BeEmpty("each route under the account's prefixes is closed to the desktop app (DesktopBoundary.Closed) or open on purpose (OpenToTheApp)");
    }
}
