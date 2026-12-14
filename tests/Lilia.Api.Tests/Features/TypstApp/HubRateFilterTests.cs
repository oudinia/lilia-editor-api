using System.Security.Claims;
using FluentAssertions;
using Lilia.Api.Features.TypstApp.Hubs;
using Lilia.Api.Hubs;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>
/// The hubs' per-person limits (13 Dec 2026, the Typst beta audit B4): Typst edits a second (a token bucket with a
/// burst), Typst joins a minute, counted per person across connections, refused with a clear hub error; other hub
/// methods (the LaTeX editor's JoinDocument among them) are not counted; <c>RateLimit:Enabled=false</c> and the test
/// host turn it off.
/// </summary>
public class HubRateFilterTests
{
    private sealed class Caller(string? userId) : HubCallerContext
    {
        public override string ConnectionId { get; } = Guid.NewGuid().ToString("N");
        public override string? UserIdentifier => userId;
        public override ClaimsPrincipal? User { get; } = userId is null
            ? new ClaimsPrincipal(new ClaimsIdentity())
            : new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", userId)], "Test"));
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() { }
    }

    private static readonly IServiceProvider NoServices = new ServiceCollection().BuildServiceProvider();

    private static HubRateFilter Filter(params (string Key, string Value)[] settings) =>
        new(new ConfigurationBuilder().AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))).Build(),
            NullLogger<HubRateFilter>.Instance);

    private sealed class Host(string name) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Lilia.Api";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = new Microsoft.Extensions.FileProviders.NullFileProvider();
    }

    private static HubInvocationContext Call(HubCallerContext caller, string method)
    {
        var info = typeof(TypstHub).GetMethod(method) ?? typeof(DocumentHub).GetMethod(method)
            ?? throw new ArgumentException($"no hub method {method}");
        return new HubInvocationContext(caller, NoServices, null!, info, []);
    }

    /// <summary>Calls <paramref name="method"/> <paramref name="times"/> times; how many went through, and the refusals' messages.</summary>
    private static async Task<(int Passed, List<string> Refused)> Run(HubRateFilter filter, HubCallerContext caller, string method, int times)
    {
        var passed = 0;
        var refused = new List<string>();
        for (var i = 0; i < times; i++)
        {
            try
            {
                await filter.InvokeMethodAsync(Call(caller, method), _ => ValueTask.FromResult<object?>(null));
                passed++;
            }
            catch (HubException ex)
            {
                refused.Add(ex.Message);
            }
        }
        return (passed, refused);
    }

    [Fact]
    public async Task Typst_edits_past_the_burst_are_refused_with_a_clear_message_and_other_people_are_not_affected()
    {
        // One token a second, so a refill during the loop adds at most one.
        using var filter = Filter(("RateLimit:TypstEditsPerSecond", "1"), ("RateLimit:TypstEditBurst", "5"));
        var (passed, refused) = await Run(filter, new Caller("rate_alice"), "EditTypstBlock", 8);
        passed.Should().BeInRange(5, 6);
        refused.Should().NotBeEmpty().And.OnlyContain(m => m == HubRateFilter.TooManyEdits);

        // Another tab of the same person shares the count; another person has their own.
        (await Run(filter, new Caller("rate_alice"), "EditTypstBlock", 1)).Refused.Should().NotBeEmpty();
        (await Run(filter, new Caller("rate_bob"), "EditTypstBlock", 5)).Passed.Should().Be(5);

        // Methods without a limit are not counted.
        (await Run(filter, new Caller("rate_alice"), "UpdateCursor", 50)).Passed.Should().Be(50);
        (await Run(filter, new Caller("rate_alice"), "JoinDocument", 50)).Passed.Should().Be(50, "the LaTeX editor's sync joins again on every reconnect");
        (await Run(filter, new Caller("rate_alice"), "LeaveTypstDocument", 50)).Passed.Should().Be(50);
    }

    [Fact]
    public async Task The_default_lets_a_held_key_s_auto_repeat_through()
    {
        // Auto-repeat is about 30 keys a second; the bucket holds 120 and refills 40 a second.
        using var filter = Filter();
        (await Run(filter, new Caller("rate_typist"), "EditTypstBlock", 120)).Passed.Should().Be(120);
        (await Run(filter, new Caller("rate_opener"), "JoinTypstDocument", 60)).Passed.Should().Be(60);
    }

    [Fact]
    public async Task Typst_joins_past_the_minute_s_limit_are_refused_and_latex_joins_never_are()
    {
        using var filter = Filter(("RateLimit:HubJoinsPerMinute", "4"));
        var caller = new Caller("rate_opener");
        (await Run(filter, caller, "JoinTypstDocument", 4)).Passed.Should().Be(4);
        var (passed, refused) = await Run(filter, caller, "JoinTypstDocument", 3);
        passed.Should().Be(0);
        refused.Should().HaveCount(3).And.OnlyContain(m => m == HubRateFilter.TooManyJoins);
        (await Run(filter, caller, "JoinDocument", 20)).Passed.Should().Be(20);
    }

    [Fact]
    public async Task Turned_off_nothing_is_counted()
    {
        using var filter = Filter(("RateLimit:Enabled", "false"), ("RateLimit:TypstEditsPerSecond", "1"), ("RateLimit:TypstEditBurst", "1"));
        (await Run(filter, new Caller("rate_off"), "EditTypstBlock", 30)).Passed.Should().Be(30);
    }

    [Fact]
    public async Task Under_the_test_host_nothing_is_counted()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection([new("RateLimit:TypstEditBurst", "1"), new("RateLimit:TypstEditsPerSecond", "1")]).Build();
        using var testing = new HubRateFilter(config, NullLogger<HubRateFilter>.Instance, new Host("Testing"));
        (await Run(testing, new Caller("rate_test"), "EditTypstBlock", 10)).Passed.Should().Be(10);
        using var production = new HubRateFilter(config, NullLogger<HubRateFilter>.Instance, new Host("Production"));
        (await Run(production, new Caller("rate_test"), "EditTypstBlock", 10)).Refused.Should().NotBeEmpty();
    }

    [Fact]
    public void The_person_is_the_token_s_subject_or_else_the_connection()
    {
        HubRateFilter.Who(new Caller("rate_sub")).Should().Be("rate_sub");
        var anonymous = new Caller(null);
        HubRateFilter.Who(anonymous).Should().Be($"connection:{anonymous.ConnectionId}");
    }
}
