using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Filters;
using Lilia.Api.Tests.Integration.Infrastructure;

namespace Lilia.Api.Tests.Shared;

/// <summary>
/// The import upload's size cap (4 Dec 2026): the tester's 18.6 MB EPUB (Tenniel's Alice) and a 20 MiB padded one got
/// HTTP 400 "One or more validation errors occurred." (ASP.NET's model-binding text, nothing readable on the import page),
/// from a 15 MB <c>[RequestSizeLimit]</c>. Now one cap, <c>Imports:MaxUploadMegabytes</c> (50 MB): under it the file is read;
/// over it a 413 with <c>code: "UPLOAD_TOO_LARGE"</c> and a sentence giving the size and the limit.
/// </summary>
public class ImportUploadLimitTests : IntegrationTestBase
{
    private const string UserId = "test_user_upload_limit";
    private const int MB = 1024 * 1024;
    private readonly HttpClient _client;

    public ImportUploadLimitTests(TestDatabaseFixture fixture) : base(fixture)
    {
        _client = CreateClientAs(UserId);
    }

    private static MultipartFormDataContent Form(int bytes, string fileName)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(new byte[bytes]);
        file.Headers.ContentType = MediaTypeHeaderValue.Parse("application/octet-stream");
        form.Add(file, "file", fileName);
        return form;
    }

    [Theory]
    [InlineData("/api/lilia/imports/epub", "big.epub")]
    [InlineData("/api/lilia/epub/import", "big.epub")]
    public async Task A_20_MiB_file_is_read_not_refused_for_its_size(string route, string name)
    {
        await SeedUserAsync(UserId);
        var res = await _client.PostAsync(route, Form(20 * MB, name));
        var body = await res.Content.ReadAsStringAsync();
        // It isn't a real book or source, so it may be refused for that, but never for its size, and never with ASP.NET's
        // bare validation text.
        res.StatusCode.Should().NotBe(HttpStatusCode.RequestEntityTooLarge, body);
        body.Should().NotContain("One or more validation errors occurred");
    }

    [Theory]
    [InlineData("/api/lilia/imports/epub", "huge.epub")]
    [InlineData("/api/lilia/imports/latex", "huge.zip")]
    [InlineData("/api/lilia/epub/import", "huge.epub")]
    public async Task A_file_over_the_cap_is_a_413_that_says_its_size_and_the_limit(string route, string name)
    {
        await SeedUserAsync(UserId);
        var res = await _client.PostAsync(route, Form(51 * MB + MB / 2, name));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, body);
        using var json = JsonDocument.Parse(body);
        json.RootElement.GetProperty("code").GetString().Should().Be("UPLOAD_TOO_LARGE");
        json.RootElement.GetProperty("message").GetString().Should().Be("This file is 51.5 MB; Lilia imports files up to 50 MB.");
        json.RootElement.GetProperty("limitBytes").GetInt64().Should().Be(50L * MB);
    }

    [Fact]
    public async Task A_base64_import_over_the_cap_is_a_413_too()
    {
        await SeedUserAsync(UserId);
        var res = await _client.PostAsJsonAsync("/api/lilia/jobs/import", new
        {
            content = Convert.ToBase64String(new byte[52 * MB]),
            format = "DOCX",
            filename = "huge.docx",
            skipReview = true,
        });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge, body);
        body.Should().Contain("UPLOAD_TOO_LARGE").And.Contain("Lilia imports files up to 50 MB");
    }

    [Theory]
    [InlineData(19_503_513L, "This file is 18.6 MB; Lilia imports files up to 50 MB.")]
    [InlineData(null, "This file is over 50 MB; Lilia imports files up to 50 MB.")]
    public void The_message_gives_the_size_and_the_limit(long? size, string expected) =>
        ImportUploadLimitAttribute.Message(size, 50L * MB).Should().Be(expected);

    [Fact]
    public void The_body_limit_leaves_room_for_the_form_and_for_base64()
    {
        ImportUploadLimitAttribute.BodyLimit(50L * MB, base64Json: false).Should().Be(51L * MB);
        ImportUploadLimitAttribute.BodyLimit(30L * MB, base64Json: true).Should().Be(41L * MB);
    }
}
