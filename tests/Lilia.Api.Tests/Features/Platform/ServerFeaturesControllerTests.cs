using System.Net;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.Platform.Controllers;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;

namespace Lilia.Api.Tests.Features.Platform;

/// <summary>
/// <c>GET /api/features</c> (EPUB v2 export piece 6, 3 Dec 2026): the web shows the EPUB option only when this says
/// <c>epubExportV2: true</c>, which is the same setting the export's route is gated on. Off by default (production).
/// </summary>
public class ServerFeaturesControllerTests : IntegrationTestBase
{
    public ServerFeaturesControllerTests(TestDatabaseFixture fixture) : base(fixture) { }

    private static bool EpubOn(string json) => JsonDocument.Parse(json).RootElement.GetProperty("epubExportV2").GetBoolean();

    [Fact]
    public async Task Off_by_default_for_anyone_and_the_export_route_does_not_exist()
    {
        using var anonymous = CreateAnonymousClient();
        var response = await anonymous.GetAsync("/api/features");
        response.StatusCode.Should().Be(HttpStatusCode.OK, "anonymous: it says nothing about anyone");
        EpubOn(await response.Content.ReadAsStringAsync()).Should().BeFalse();
        (await anonymous.GetAsync($"/api/documents/{Guid.NewGuid()}/export/epub")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task On_when_the_setting_is_on()
    {
        await using var on = Fixture.Factory.WithWebHostBuilder(b => b.UseSetting("Features:EpubExportV2", "true"));
        using var client = on.CreateClient();
        var response = await client.GetAsync("/api/features");
        response.StatusCode.Should().Be(HttpStatusCode.OK);
        EpubOn(await response.Content.ReadAsStringAsync()).Should().BeTrue();
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("false", false)]
    [InlineData("true", true)]
    [InlineData("True", true)]
    public void Reads_the_gates_own_setting(string? value, bool expected)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(value is null ? [] : [new KeyValuePair<string, string?>("Features:EpubExportV2", value)])
            .Build();
        new ServerFeaturesController(config).Get().Value!.EpubExportV2.Should().Be(expected);
    }
}
