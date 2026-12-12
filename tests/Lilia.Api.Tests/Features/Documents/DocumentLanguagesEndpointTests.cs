using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Tests.Integration.Infrastructure;
using Xunit;

namespace Lilia.Api.Tests.Features.Documents;

/// <summary>
/// GET /api/documents/languages (12 Dec 2026, Oussama: "the language is backend only"): the editor's language pickers read
/// the languages from the API's DocumentLanguage, so a language added there (Persian) shows without a web change.
/// </summary>
public class DocumentLanguagesEndpointTests : IntegrationTestBase
{
    private readonly string _userId = $"languages-{Guid.NewGuid():N}"[..28];

    public DocumentLanguagesEndpointTests(TestDatabaseFixture fixture) : base(fixture) { }

    public override async Task InitializeAsync() => await SeedUserAsync(_userId);

    [Fact]
    public async Task Lists_every_language_with_its_names_and_direction_Persian_included()
    {
        var res = await CreateClientAs(_userId).GetAsync("/api/documents/languages");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var body = await res.Content.ReadFromJsonAsync<JsonElement>();
        body.GetProperty("default").GetString().Should().Be("auto");
        var languages = body.GetProperty("languages").EnumerateArray().ToList();
        languages.Select(l => l.GetProperty("code").GetString()).Should().Equal(Lilia.Engines.DocumentLanguage.Specs.Keys);

        var fa = languages.Single(l => l.GetProperty("code").GetString() == "fa");
        fa.GetProperty("babel").GetString().Should().Be("persian");
        fa.GetProperty("rtl").GetBoolean().Should().BeTrue();
        fa.GetProperty("nativeName").GetString().Should().Be("فارسی");
        fa.GetProperty("englishName").GetString().Should().Be("Persian");
        languages.Single(l => l.GetProperty("code").GetString() == "fr").GetProperty("rtl").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Needs_a_signed_in_person_like_its_neighbours() =>
        (await CreateAnonymousClient().GetAsync("/api/documents/languages")).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
}
