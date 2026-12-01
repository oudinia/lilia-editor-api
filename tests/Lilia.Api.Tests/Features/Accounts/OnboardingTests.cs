using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Lilia.Api.Features.Onboarding;
using Lilia.Api.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Lilia.Core.DTOs;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;
using Lilia.Api.Tests.Features.Sharing;

namespace Lilia.Api.Tests.Features.Accounts;

/// <summary>
/// Welcome and onboarding (reports/2026-10-21-welcome-onboarding.md), build A: a new account gets a
/// quiet default team and one welcome email in its language, once its address is real; the web
/// records its first steps. Accounts are created through IUserService, as the sign-in sync does
/// (the sync middleware itself doesn't run under the test sign-in).
/// </summary>
public class OnboardingTests : IntegrationTestBase
{
    private readonly RecordingEmailService _mail = new();
    private readonly FakeStytch _stytch = new();
    private readonly WebApplicationFactory<Program> _factory;

    private readonly TestDatabaseFixture _fixture;

    public OnboardingTests(TestDatabaseFixture fixture) : base(fixture)
    {
        _fixture = fixture;
        _factory = Build(welcomeWaitMs: 0);
    }

    /// <summary>
    /// The app with the real user service, these fakes, and how long a new confirmed account's welcome waits for its
    /// entry page (<see cref="WelcomeOnSignUpHandler.WaitSetting"/>; 0 here unless a test is about that wait).
    /// </summary>
    private WebApplicationFactory<Program> Build(int welcomeWaitMs) =>
        _fixture.Factory.WithWebHostBuilder(b => b.UseSetting(WelcomeOnSignUpHandler.WaitSetting, welcomeWaitMs.ToString()).ConfigureTestServices(s =>
        {
            s.RemoveAll<IEmailService>();
            s.AddSingleton<IEmailService>(_mail);
            s.RemoveAll<IStytchUserLookup>();
            s.AddSingleton<IStytchUserLookup>(_stytch);
            // The shared factory stubs the user service; these tests need the real one, which
            // publishes UserCreatedEvent.
            s.RemoveAll<IUserService>();
            s.AddScoped<IUserService, UserService>();
        }));

    // A factory per test (xUnit makes one instance per test) holds its own connection pool until it
    // is disposed; undisposed, they ran the test database out of clients (53300, 25 Oct).
    public override async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await base.DisposeAsync();
    }

    private sealed class FakeStytch : IStytchUserLookup
    {
        public bool Asked { get; set; }
        public Dictionary<string, StytchUserInfo> Users { get; } = new();
        public bool CanAsk { get; set; } = true;
        public Task<StytchUserInfo?> FindAsync(string userId, CancellationToken ct = default)
        {
            Asked = true;
            return Task.FromResult(Users.GetValueOrDefault(userId));
        }
        public List<string> Minted { get; } = new();
        public Task<string?> MintMagicLinkAsync(string userId, int validMinutes, CancellationToken ct = default)
        {
            Minted.Add(userId);
            return Task.FromResult<string?>($"tok-{userId}");
        }
    }

    private async Task SignUpAsync(string id, string email, string? name, string? locale, WebApplicationFactory<Program>? factory = null)
    {
        using var scope = (factory ?? _factory).Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IUserService>()
            .CreateOrUpdateUserAsync(new CreateOrUpdateUserDto(id, email, name, null, locale));
    }

    /// <summary>Signed in as <paramref name="id"/>, with the account's own address (the sign-in sync keeps the token's).</summary>
    private HttpClient As(string id, string? locale = null, string? name = null, string? email = null, WebApplicationFactory<Program>? factory = null)
    {
        var c = (factory ?? _factory).CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", id);
        c.DefaultRequestHeaders.Add("X-Test-Email", email ?? $"{id}@lilia.test");
        if (name is not null) c.DefaultRequestHeaders.Add("X-Test-Name", name);
        if (locale is not null) c.DefaultRequestHeaders.Add("X-Lilia-Locale", locale);
        return c;
    }

    private async Task<IReadOnlyList<RecordingEmailService.Sent>> MailTo(string email, int atLeast)
    {
        // The welcome goes out from a message handler, a moment after the account is created.
        for (var i = 0; i < 50 && _mail.To(email).Count < atLeast; i++) await Task.Delay(100);
        await Task.Delay(400); // and nothing more after it
        return _mail.To(email);
    }

    private async Task<Lilia.Core.Entities.User> UserAsync(string id)
    {
        await using var db = CreateDbContext();
        return await db.Users.AsNoTracking().FirstAsync(u => u.Id == id);
    }

    [Fact]
    public async Task A_new_Google_account_gets_one_welcome_in_its_language_and_a_quiet_team()
    {
        _stytch.Users["user-test-nadia"] = new StytchUserInfo("nadia@lilia.test", "Nadia Benali", EmailVerified: true);

        await SignUpAsync("user-test-nadia", "nadia@lilia.test", "Nadia Benali", "fr");

        var mail = await MailTo("nadia@lilia.test", 1);
        mail.Should().ContainSingle(m => m.Kind == "welcome").Which.Detail.Should().Be("fr");
        mail.Should().NotContain(m => m.Kind == "team-welcome", "the default team is quiet");
        for (var i = 0; i < 30 && (await UserAsync("user-test-nadia")).DefaultTeamId is null; i++) await Task.Delay(100);
        (await UserAsync("user-test-nadia")).DefaultTeamId.Should().NotBeNull();

        // Signing in again, or the web asking, never sends a second one.
        await SignUpAsync("user-test-nadia", "nadia@lilia.test", "Nadia Benali", "fr");
        var dto = await As("user-test-nadia", email: "nadia@lilia.test").GetFromJsonAsync<OnboardingDto>("/api/me/onboarding");
        dto!.WelcomeSent.Should().BeTrue();
        dto.Verified.Should().BeTrue();
        dto.Legacy.Should().BeFalse();
        (await MailTo("nadia@lilia.test", 2)).Count(m => m.Kind == "welcome").Should().Be(1);
    }

    [Fact]
    public async Task An_email_sign_up_gets_the_welcome_only_after_verifying()
    {
        _stytch.Users["user-test-omar"] = new StytchUserInfo("omar@lilia.test", "Omar", EmailVerified: false);
        await SignUpAsync("user-test-omar", "omar@lilia.test", "Omar", "es");
        // The server sends Lilia's confirmation itself (a returning browser may run an old copy of the page).
        var first = await MailTo("omar@lilia.test", 1);
        first.Should().ContainSingle(m => m.Kind == "verify");
        first.Should().NotContain(m => m.Kind == "welcome", "the address isn't verified yet");
        _stytch.Minted.Should().ContainSingle().Which.Should().Be("user-test-omar");
        _mail.Clear();

        _stytch.Users["user-test-omar"] = new StytchUserInfo("omar@lilia.test", "Omar", EmailVerified: true);
        var res = await As("user-test-omar", email: "omar@lilia.test").PostAsync("/api/me/onboarding/verified", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        (await res.Content.ReadFromJsonAsync<OnboardingDto>())!.WelcomeSent.Should().BeTrue();
        (await MailTo("omar@lilia.test", 1)).Should().ContainSingle(m => m.Kind == "welcome").Which.Detail.Should().Be("es");
    }

    /// <summary>
    /// PROD-27 (8 Nov 2026): Lilia's confirmation link is an embeddable magic link, and Stytch never marks
    /// an address verified when one is used. The welcome waited for Stytch, so it never came. The link's
    /// one-time code now proves the inbox.
    /// </summary>
    [Fact]
    public async Task The_confirmation_links_code_brings_the_welcome_though_Stytch_never_says_verified()
    {
        _stytch.Users["user-test-paz"] = new StytchUserInfo("paz@lilia.test", "Paz", EmailVerified: false);
        await SignUpAsync("user-test-paz", "paz@lilia.test", "Paz", "es");
        var link = (await MailTo("paz@lilia.test", 1)).Should().ContainSingle(m => m.Kind == "verify").Which.Detail;
        var proof = System.Web.HttpUtility.ParseQueryString(new Uri(link).Query)["proof"];
        proof.Should().NotBeNullOrEmpty("the link carries its one-time code");
        _mail.Clear();

        var client = As("user-test-paz", email: "paz@lilia.test");
        // Without the code, or with a made-up one, Stytch is asked as before, and says no.
        (await (await client.PostAsJsonAsync("/api/me/onboarding/verified", new { })).Content.ReadFromJsonAsync<OnboardingDto>())!
            .WelcomeSent.Should().BeFalse();
        (await (await client.PostAsJsonAsync("/api/me/onboarding/verified", new { proof = "made-up" })).Content.ReadFromJsonAsync<OnboardingDto>())!
            .Verified.Should().BeFalse();

        var dto = await (await client.PostAsJsonAsync("/api/me/onboarding/verified", new { proof })).Content.ReadFromJsonAsync<OnboardingDto>();
        dto!.Verified.Should().BeTrue();
        dto.WelcomeSent.Should().BeTrue();
        (await MailTo("paz@lilia.test", 1)).Should().ContainSingle(m => m.Kind == "welcome").Which.Detail.Should().Be("es");
    }

    // 1 Dec 2026 (the owner): 6 of 8 people who signed up through the connector connected Claude and never asked it
    // anything. An account that began on the consent page gets a welcome with three requests to try in the app.
    [Fact]
    public async Task A_Google_sign_up_from_an_apps_connect_page_gets_the_connector_welcome()
    {
        // The account is created by the browser's first signed-in request; the entry page arrives with it and is
        // written about 2 s later. The welcome waits for it (3 s here, 5 s in production).
        await using var waiting = Build(welcomeWaitMs: 3000);
        _stytch.Users["user-test-ines"] = new StytchUserInfo("ines@lilia.test", "Inès Haddad", EmailVerified: true);

        await SignUpAsync("user-test-ines", "ines@lilia.test", "Inès Haddad", "en", waiting);
        (await As("user-test-ines", email: "ines@lilia.test", factory: waiting)
                .PostAsJsonAsync("/api/me/steps/entry", new { path = "/oauth/authorize?client_id=https%3A%2F%2Fclaude.ai%2Foauth&state=x" }))
            .StatusCode.Should().Be(HttpStatusCode.NoContent);

        var mail = await MailTo("ines@lilia.test", 1);
        mail.Should().ContainSingle(m => m.Kind == "welcome-connector").Which.Detail.Should().Be("en");
        mail.Should().NotContain(m => m.Kind == "welcome");
    }

    [Fact]
    public async Task An_email_sign_up_whose_app_connected_before_confirming_gets_the_connector_welcome()
    {
        _stytch.Users["user-test-lena"] = new StytchUserInfo("lena@lilia.test", "Lena", EmailVerified: false);
        await SignUpAsync("user-test-lena", "lena@lilia.test", "Lena", "fr");
        (await MailTo("lena@lilia.test", 1)).Should().ContainSingle(m => m.Kind == "verify");
        _mail.Clear();
        await AddStepAsync("user-test-lena", Lilia.Api.Features.Steps.Contracts.StepKinds.ConnectorConnected, detail: "Claude (abc)");

        _stytch.Users["user-test-lena"] = new StytchUserInfo("lena@lilia.test", "Lena", EmailVerified: true);
        (await As("user-test-lena", email: "lena@lilia.test").PostAsync("/api/me/onboarding/verified", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await MailTo("lena@lilia.test", 1)).Should().ContainSingle(m => m.Kind == "welcome-connector").Which.Detail.Should().Be("fr");
    }

    [Fact]
    public async Task An_account_that_came_in_another_way_gets_the_usual_welcome()
    {
        _stytch.Users["user-test-yuki"] = new StytchUserInfo("yuki@lilia.test", "Yuki", EmailVerified: false);
        await SignUpAsync("user-test-yuki", "yuki@lilia.test", "Yuki", "en");
        (await MailTo("yuki@lilia.test", 1)).Should().ContainSingle(m => m.Kind == "verify");
        _mail.Clear();
        // The connect page itself is not the app's consent page, and a tool call is not a connection step.
        await AddStepAsync("user-test-yuki", Lilia.Api.Features.Steps.Contracts.StepKinds.Entry, route: "/connect");
        await AddStepAsync("user-test-yuki", Lilia.Api.Features.Steps.Contracts.StepKinds.ConnectorCall, route: "/api/mcp", detail: "whoami: ok");

        _stytch.Users["user-test-yuki"] = new StytchUserInfo("yuki@lilia.test", "Yuki", EmailVerified: true);
        await As("user-test-yuki", email: "yuki@lilia.test").PostAsync("/api/me/onboarding/verified", null);
        var mail = await MailTo("yuki@lilia.test", 1);
        mail.Should().ContainSingle(m => m.Kind == "welcome");
        mail.Should().NotContain(m => m.Kind == "welcome-connector");
    }

    private async Task AddStepAsync(string userId, string kind, string? route = null, string? detail = null)
    {
        await using var db = CreateDbContext();
        db.UserSteps.Add(new Lilia.Core.Entities.UserStep { UserId = userId, At = DateTime.UtcNow, Kind = kind, Source = "web", Route = route, Detail = detail });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task A_links_code_works_once_and_only_for_its_own_account()
    {
        using var scope = _factory.Services.CreateScope();
        var cache = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Caching.Distributed.IDistributedCache>();
        var code = await Lilia.Api.Services.Email.EmailProof.IssueAsync(cache, "user-test-a", 60);

        (await Lilia.Api.Services.Email.EmailProof.RedeemAsync(cache, "user-test-b", code)).Should().BeFalse("another account's code");
        (await Lilia.Api.Services.Email.EmailProof.RedeemAsync(cache, "user-test-a", code)).Should().BeTrue();
        (await Lilia.Api.Services.Email.EmailProof.RedeemAsync(cache, "user-test-a", code)).Should().BeFalse("a code works once");
        Lilia.Api.Services.Email.EmailProof.Query(code).Should().StartWith("&proof=");
        Lilia.Api.Services.Email.EmailProof.Query(null).Should().BeEmpty();
    }

    [Fact]
    public async Task A_stand_in_address_never_gets_a_welcome()
    {
        _stytch.CanAsk = false;
        await SignUpAsync("user-test-ghost", "user-test-ghost@auth.liliaeditor.com", null, null);
        (await MailTo("user-test-ghost@auth.liliaeditor.com", 1)).Should().BeEmpty();
        (await As("user-test-ghost", email: "user-test-ghost@auth.liliaeditor.com").GetFromJsonAsync<OnboardingDto>("/api/me/onboarding"))!.WelcomeSent.Should().BeFalse();
    }

    [Fact]
    public async Task An_account_from_before_onboarding_gets_no_welcome_and_no_forced_tour()
    {
        await SeedUserAsync("veteran", "veteran@lilia.test", "Vera");
        await using (var db = CreateDbContext())
            await db.Users.Where(u => u.Id == "veteran")
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.CreatedAt, new DateTime(2026, 9, 1, 0, 0, 0, DateTimeKind.Utc)));

        var dto = await As("veteran", email: "veteran@lilia.test").GetFromJsonAsync<OnboardingDto>("/api/me/onboarding");
        dto!.Legacy.Should().BeTrue();
        dto.TourSeen.Should().BeTrue();
        (await MailTo("veteran@lilia.test", 1)).Should().BeEmpty();
    }

    [Fact]
    public async Task Steps_are_recorded_once_and_say_when_they_are_new()
    {
        await SeedUserAsync("stepper", "stepper@lilia.test", "Sam");
        var c = As("stepper", "fr-FR", name: "Sam", email: "stepper@lilia.test");

        async Task<OnboardingDto> Post(string step, object? body = null)
        {
            var res = body is null ? await c.PostAsync($"/api/me/onboarding/{step}", null) : await c.PostAsJsonAsync($"/api/me/onboarding/{step}", body);
            res.StatusCode.Should().Be(HttpStatusCode.OK, step);
            return (await res.Content.ReadFromJsonAsync<OnboardingDto>())!;
        }

        (await Post("first-document", new { route = "template" })).Should().Match<OnboardingDto>(d => d.JustRecorded && d.FirstDocumentRoute == "template");
        (await Post("first-document", new { route = "blank" })).Should().Match<OnboardingDto>(d => !d.JustRecorded && d.FirstDocumentRoute == "template");
        (await Post("first-validate-pass")).JustRecorded.Should().BeTrue();
        (await Post("first-validate-pass")).JustRecorded.Should().BeFalse();
        (await Post("first-export")).JustRecorded.Should().BeTrue();
        await Post("tour-step", new { step = 3 });
        (await Post("tour-step", new { step = 2 })).TourStepReached.Should().Be(3, "the furthest step is kept");
        (await Post("tour-seen")).TourSeen.Should().BeTrue();
        (await Post("tour-restart")).TourSeen.Should().BeTrue("a restart from Help doesn't bring the tour back on its own");
        (await Post("tips-opt-out")).TipsOptOut.Should().BeTrue();
        await Post("start", new { name = "Ignored", timeZone = "Europe/Paris" });

        (await c.PostAsync("/api/me/onboarding/anything", null)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await using var db = CreateDbContext();
        var row = await db.UserOnboarding.AsNoTracking().FirstAsync(o => o.UserId == "stepper");
        row.TourRestarts.Should().Be(1);
        row.TimeZone.Should().Be("Europe/Paris");
        (await UserAsync("stepper")).Name.Should().Be("Sam", "a name the account already has is kept");
        (await UserAsync("stepper")).Locale.Should().Be("fr", "the interface language follows the web");
    }

    [Fact]
    public async Task Sign_in_emails_are_limited_per_address()
    {
        // No Stytch secret here: an allowed request goes as far as "service_unavailable"; one over
        // the limit stops before, with the same plausible answer and no email.
        var anon = CreateAnonymousClient();
        async Task<string> Ask(string email) =>
            await (await anon.PostAsJsonAsync("/api/auth/resend-verification", new { email, locale = "fr" })).Content.ReadAsStringAsync();

        (await Ask("flood@lilia.test")).Should().Contain("service_unavailable");
        (await Ask("FLOOD@lilia.test")).Should().Be("{\"sent\":true}", "a second one within the minute is held back");
        (await Ask("other@lilia.test")).Should().Contain("service_unavailable", "another address has its own limit");
    }

    [Fact]
    public async Task Onboarding_needs_a_signed_in_person()
    {
        var res = await CreateAnonymousClient().GetAsync("/api/me/onboarding");
        res.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }
}
