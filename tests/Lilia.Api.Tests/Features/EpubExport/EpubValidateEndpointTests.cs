using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace Lilia.Api.Tests.Features.EpubExport;

/// <summary>
/// <c>POST /api/epub/validate</c> (12 Dec 2026, the EPUB validator, step 1): absent while <c>Features:EpubValidate</c> is
/// off, signed-in only when on, and its refusals (not an EPUB, too big, DRM, busy) before any checker runs.
/// </summary>
public class EpubValidateEndpointTests : IntegrationTestBase, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"lilia-epub-validate-endpoint-{Guid.NewGuid():N}");

    public EpubValidateEndpointTests(TestDatabaseFixture fixture) : base(fixture) => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private WebApplicationFactory<Program> On(params (string Key, string Value)[] settings) => Fixture.Factory.WithWebHostBuilder(b =>
    {
        b.UseSetting("Features:EpubValidate", "true");
        b.UseSetting("EpubValidate:TempRoot", _dir);
        // No checker runs in these tests: a refusal comes first, or the checkers are missing.
        b.UseSetting("EpubExport:JavaPath", "/nonexistent/java");
        b.UseSetting("EpubExport:AcePath", "/nonexistent/ace");
        foreach (var (k, v) in settings) b.UseSetting(k, v);
    });

    private static MultipartFormDataContent Form(byte[] bytes, string name = "book.epub")
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/epub+zip");
        form.Add(file, "file", name);
        return form;
    }

    private byte[] Book(Action<System.IO.Compression.ZipArchive>? more = null) =>
        File.ReadAllBytes(EpubValidateFixtures.Epub3(Path.Combine(_dir, $"{Guid.NewGuid():N}.epub"), more: more));

    private async Task<HttpClient> Signed(WebApplicationFactory<Program> factory)
    {
        var user = $"epub-validate-{Guid.NewGuid():N}";
        await SeedUserAsync(user);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", user);
        return client;
    }

    private static async Task<JsonElement> Json(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;

    private void NoUploadLeft() =>
        (Directory.Exists(Path.Combine(_dir, "lilia-epub-validate")) ? Directory.EnumerateFileSystemEntries(Path.Combine(_dir, "lilia-epub-validate")) : [])
            .Should().BeEmpty("every upload's folder is removed");

    [Fact]
    public async Task Off_by_default_the_route_does_not_exist()
    {
        var user = $"epub-validate-off-{Guid.NewGuid():N}";
        await SeedUserAsync(user);
        using var client = Fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-UserId", user);
        (await client.PostAsync("/api/epub/validate", Form(Book()))).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task On_it_needs_a_sign_in()
    {
        await using var on = On();
        using var client = on.CreateClient();
        client.DefaultRequestHeaders.Add("X-Test-Anonymous", "1");
        (await client.PostAsync("/api/epub/validate", Form(Book()))).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task A_file_that_is_not_an_epub_is_refused()
    {
        await using var on = On();
        using var client = await Signed(on);
        var response = await client.PostAsync("/api/epub/validate", Form("hello, not a zip"u8.ToArray(), "book.epub"));
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Json(response)).GetProperty("error").GetString().Should().Be("epub_not_zip");
        NoUploadLeft();
    }

    [Fact]
    public async Task A_book_under_DRM_is_refused_with_its_message()
    {
        await using var on = On();
        using var client = await Signed(on);
        var response = await client.PostAsync("/api/epub/validate", Form(Book(z => EpubValidateFixtures.Add(z, "META-INF/encryption.xml",
            EpubValidateFixtures.Encryption("http://www.w3.org/2001/04/xmlenc#aes128-cbc")))));
        response.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        var body = await Json(response);
        body.GetProperty("error").GetString().Should().Be("epub_drm");
        body.GetProperty("message").GetString().Should().Contain("DRM");
        NoUploadLeft();
    }

    [Fact]
    public async Task A_book_over_the_size_cap_is_refused()
    {
        await using var on = On(("EpubValidate:MaxUploadMegabytes", "1"));
        using var client = await Signed(on);
        var big = Book(z =>
        {
            // 2 MB that doesn't compress.
            var e = z.CreateEntry("EPUB/noise.bin", System.IO.Compression.CompressionLevel.NoCompression);
            using var s = e.Open();
            var bytes = new byte[2 * 1024 * 1024];
            Random.Shared.NextBytes(bytes);
            s.Write(bytes);
        });
        var response = await client.PostAsync("/api/epub/validate", Form(big));
        response.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        var body = await Json(response);
        body.GetProperty("error").GetString().Should().Be("epub_too_large");
        body.GetProperty("message").GetString().Should().Contain("up to 1 MB");
        NoUploadLeft();
    }

    [Fact]
    public async Task A_good_book_without_the_checkers_says_not_checked()
    {
        await using var on = On(("EpubValidate:RequireMemoryCap", "false"));
        using var client = await Signed(on);
        var response = await client.PostAsync("/api/epub/validate", Form(Book()));
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await Json(response);
        body.GetProperty("passed").GetBoolean().Should().BeFalse("never passed when it wasn't checked");
        body.GetProperty("unavailable").GetString().Should().Contain("not found");
        body.GetProperty("epubVersion").GetString().Should().Be("3.0");
        NoUploadLeft();
    }

    [Fact]
    public async Task A_busy_server_answers_503_with_when_to_try_again()
    {
        await using var on = On(("EpubValidate:QueueLength", "0"));
        using var client = await Signed(on);
        using (await EpubCheckQueue.Machine.EnterAsync(int.MaxValue, TimeSpan.FromMinutes(2), CancellationToken.None))
        {
            var response = await client.PostAsync("/api/epub/validate", Form(Book()));
            response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
            response.Headers.RetryAfter!.Delta!.Value.TotalSeconds.Should().BeInRange(5, 600);
            var body = await Json(response);
            body.GetProperty("error").GetString().Should().Be("epub_check_busy");
            body.GetProperty("message").GetString().Should().StartWith("Another book is being checked. Try again in");
        }
        NoUploadLeft();
    }
}
