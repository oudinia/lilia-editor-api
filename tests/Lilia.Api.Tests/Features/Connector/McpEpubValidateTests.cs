using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Api.Features.EpubValidate;
using Lilia.Api.Mcp;
using Lilia.Api.Tests.Features.EpubExport;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Lilia.Api.Tests.Features.Connector;

/// <summary>
/// validate_epub on the connector (12 Dec 2026, the EPUB validator, step 3): absent from the tool list and refused as an
/// unknown tool while <c>Features:EpubValidate</c> is off; on, a book the assistant sends is checked by the same
/// validator and the findings come back grouped by category in plain words, charged as a check (10 credits on Free);
/// a book under DRM is refused and costs nothing; a busy slot answers "busy" with retryAfterSeconds, uncharged.
/// The checkers are stand-in scripts writing EPUBCheck's and Ace's report shapes (as EpubValidateTests); each factory has
/// its own check slot, so nothing here waits on, or holds, the machine's.
/// </summary>
public class McpEpubValidateTests : IntegrationTestBase, IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"lilia-mcp-epub-{Guid.NewGuid():N}");
    private readonly List<WebApplicationFactory<Program>> _factories = [];

    public McpEpubValidateTests(TestDatabaseFixture fixture) : base(fixture) => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
        try { Directory.Delete(_dir, true); } catch { /* temp */ }
    }

    private const string FakeEpubCheck = """
        #!/bin/sh
        out=""; prev=""
        for a in "$@"; do [ "$prev" = "--json" ] && out="$a"; prev="$a"; done
        printf '%s' '{"checker":{"checkerVersion":"5.4.0-fake"},"messages":[{"ID":"RSC-005","severity":"ERROR","message":"Error while parsing file: element \"blink\" not allowed here","locations":[{"path":"EPUB/ch1.xhtml","line":7},{"path":"EPUB/ch1.xhtml","line":9}]},{"ID":"PKG-010","severity":"WARNING","message":"The file name \"EPUB/my file.xhtml\" contains spaces","locations":[{"path":"EPUB/my file.xhtml"}]},{"ID":"OPF-999","severity":"ERROR","message":"A message the plain texts do not cover","locations":[]}]}' > "$out"
        exit 1
        """;

    private const string FakeAce = """
        #!/bin/sh
        out=""; prev=""
        for a in "$@"; do [ "$prev" = "-o" ] && out="$a"; prev="$a"; done
        mkdir -p "$out"
        printf '%s' '{"earl:assertedBy":{"doap:release":{"doap:revision":"1.3.2-fake"}},"assertions":[{"earl:testSubject":{"url":"EPUB/ch1.xhtml"},"assertions":[{"earl:test":{"earl:impact":"serious","dct:title":"link-name"},"earl:result":{"earl:outcome":"fail","dct:description":"Links must have discernible text"}}]}]}' > "$out/report.json"
        """;

    private string Script(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllText(path, text.Replace("\r\n", "\n"));
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    private string TempRoot => Path.Combine(_dir, "temp");

    private WebApplicationFactory<Program> Factory(bool on, EpubCheckQueue? queue = null, int queueLength = 3)
    {
        queue ??= new EpubCheckQueue();
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Connector:MonthlyCredits", "true");
            b.UseSetting("Mcp:CallsPerMinute", "1000");
            b.UseSetting("Features:EpubValidate", on ? "true" : "false");
            b.UseSetting("EpubExport:JavaPath", Script("java", FakeEpubCheck));
            b.UseSetting("EpubExport:EpubCheckJar", Script("epubcheck.jar", "not a jar"));
            b.UseSetting("EpubExport:AcePath", Script("ace", FakeAce));
            // The stand-ins run uncapped (the cap is proved with the real checkers in EpubValidateRealToolTests).
            b.UseSetting("EpubExport:CheckCap", "none");
            b.UseSetting("EpubValidate:RequireMemoryCap", "false");
            b.UseSetting("EpubValidate:TempRoot", TempRoot);
            b.UseSetting("EpubValidate:QueueLength", queueLength.ToString());
            b.UseSetting("Connector:EpubValidateWaitSeconds", "0.5");
            b.ConfigureTestServices(s =>
            {
                foreach (var d in s.Where(d => d.ServiceType == typeof(EpubCheckRunner)).ToList()) s.Remove(d);
                s.AddSingleton(sp => new EpubCheckRunner(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<ILogger<EpubCheckRunner>>(), queue));
            });
        });
        _factories.Add(factory);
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

    private static string NewId(string what) => $"epubv_{what}_{Guid.NewGuid():N}"[..32];

    private static async Task<JsonElement> RpcAsync(HttpClient client, string method, object @params)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/mcp")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params }), Encoding.UTF8, "application/json"),
        };
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        var res = await client.SendAsync(req);
        res.EnsureSuccessStatusCode();
        var text = await res.Content.ReadAsStringAsync();
        var json = text.TrimStart().StartsWith('{') ? text : text.Split('\n').Last(l => l.StartsWith("data:"))["data:".Length..];
        return JsonDocument.Parse(json).RootElement.Clone();
    }

    private static async Task<(bool IsError, string Text)> CallRawAsync(HttpClient client, string tool, object args)
    {
        var result = (await RpcAsync(client, "tools/call", new { name = tool, arguments = args })).GetProperty("result");
        var isError = result.TryGetProperty("isError", out var e) && e.GetBoolean();
        return (isError, result.GetProperty("content")[0].GetProperty("text").GetString()!);
    }

    private static async Task<(bool IsError, JsonElement Json)> CallAsync(HttpClient client, string tool, object args)
    {
        var (isError, text) = await CallRawAsync(client, tool, args);
        return (isError, JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<List<string>> ToolNamesAsync(HttpClient client) =>
        (await RpcAsync(client, "tools/list", new { })).GetProperty("result").GetProperty("tools").EnumerateArray()
            .Select(t => t.GetProperty("name").GetString()!).ToList();

    private static async Task<decimal> CreditsLeftAsync(HttpClient client) =>
        (await CallAsync(client, "whoami", new { })).Json.GetProperty("credits").GetProperty("leftThisMonth").GetDecimal();

    private string BookBase64(Action<System.IO.Compression.ZipArchive>? more = null) =>
        Convert.ToBase64String(File.ReadAllBytes(EpubValidateFixtures.Epub3(Path.Combine(_dir, $"{Guid.NewGuid():N}.epub"), more: more)));

    private void NoUploadLeft()
    {
        var root = Path.Combine(TempRoot, "lilia-epub-validate");
        (Directory.Exists(root) ? Directory.EnumerateFileSystemEntries(root) : []).Should().BeEmpty("every book's folder is removed");
    }

    [Fact]
    public async Task Off_the_tool_is_not_listed_and_a_call_is_an_unknown_tool_that_costs_nothing()
    {
        var factory = Factory(on: false);
        var id = NewId("off");
        await SeedUserAsync(id);
        var client = As(factory, id);

        var names = await ToolNamesAsync(client);
        names.Should().NotContain(LiliaMcpEpubTools.ToolName);
        names.Should().HaveCount(36, "the published list is as before");

        var (isError, text) = await CallRawAsync(client, "validate_epub", new { filename = "book.epub", content = BookBase64() });
        isError.Should().BeTrue();
        text.Should().Contain("Unknown tool");
        (await CreditsLeftAsync(client)).Should().Be(100);
        (await CallAsync(client, "whoami", new { })).Json.GetProperty("credits").GetProperty("points").GetProperty("points")
            .TryGetProperty(ConnectorCredits.EpubValidateKey, out _).Should().BeFalse("its price isn't shown where the tool is off");
        NoUploadLeft();
    }

    [Fact]
    public async Task On_a_book_comes_back_grouped_by_category_in_plain_words_and_costs_a_check()
    {
        var factory = Factory(on: true);
        var id = NewId("on");
        await SeedUserAsync(id);
        var client = As(factory, id);

        var tool = (await RpcAsync(client, "tools/list", new { })).GetProperty("result").GetProperty("tools").EnumerateArray()
            .Single(t => t.GetProperty("name").GetString() == LiliaMcpEpubTools.ToolName);
        tool.GetProperty("annotations").GetProperty("readOnlyHint").GetBoolean().Should().BeTrue("it changes nothing of the author's");
        tool.GetProperty("inputSchema").GetProperty("required").EnumerateArray().Select(r => r.GetString()).Should().BeEquivalentTo("filename", "content");

        var (isError, reply) = await CallAsync(client, "validate_epub", new { filename = "my-novel.epub", content = "data:application/epub+zip;base64," + BookBase64() });

        isError.Should().BeFalse(reply.ToString());
        reply.GetProperty("file").GetString().Should().Be("my-novel.epub");
        reply.GetProperty("passed").GetBoolean().Should().BeFalse();
        reply.GetProperty("verdict").GetString().Should().StartWith("Stores would refuse this book as it is");
        reply.GetProperty("tools").GetProperty("epubcheck").GetString().Should().Be("EPUBCheck 5.4.0-fake");
        var summary = reply.GetProperty("summary");
        (summary.GetProperty("blocksStores").GetInt32(), summary.GetProperty("warning").GetInt32(), summary.GetProperty("accessibility").GetInt32())
            .Should().Be((3, 1, 1));

        var groups = reply.GetProperty("groups").EnumerateArray().ToList();
        groups.Select(g => g.GetProperty("category").GetString()).Should().Equal("blocks-stores", "warning", "accessibility");
        groups.Select(g => g.GetProperty("count").GetInt32()).Should().Equal(3, 1, 1);

        var rsc = groups[0].GetProperty("issues").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "RSC-005");
        rsc.GetProperty("title").GetString().Should().Be("The markup breaks EPUB's rules");
        rsc.GetProperty("meaning").GetString().Should().NotBeNullOrWhiteSpace();
        rsc.GetProperty("fix").GetString().Should().NotBeNullOrWhiteSpace();
        rsc.GetProperty("count").GetInt32().Should().Be(2);
        rsc.GetProperty("places").EnumerateArray().Select(p => p.GetString()).Should().Equal("EPUB/ch1.xhtml, line 7", "EPUB/ch1.xhtml, line 9");
        rsc.GetProperty("blocking").GetBoolean().Should().BeTrue();

        var unknown = groups[0].GetProperty("issues").EnumerateArray().Single(i => i.GetProperty("id").GetString() == "OPF-999");
        unknown.GetProperty("title").GetString().Should().Be("A message the plain texts do not cover", "an unknown id keeps EPUBCheck's own text");
        unknown.GetProperty("checkerMessage").GetString().Should().Be("A message the plain texts do not cover");

        groups[1].GetProperty("issues")[0].GetProperty("title").GetString().Should().Be("A file name contains spaces");
        groups[2].GetProperty("issues")[0].GetProperty("title").GetString().Should().Be("A link has no text");

        (await CreditsLeftAsync(client)).Should().Be(90, "a plan that doesn't price epub.validate pays its check price (10 credits on Free)");
        (await CallAsync(client, "whoami", new { })).Json.GetProperty("credits").GetProperty("points").GetProperty("points")
            .GetProperty(ConnectorCredits.EpubValidateKey).GetDecimal().Should().Be(10);
        NoUploadLeft();
    }

    [Fact]
    public async Task A_book_under_DRM_is_refused_and_costs_nothing()
    {
        var factory = Factory(on: true);
        var id = NewId("drm");
        await SeedUserAsync(id);
        var client = As(factory, id);

        var (isError, reply) = await CallAsync(client, "validate_epub", new
        {
            filename = "locked.epub",
            content = BookBase64(z => EpubValidateFixtures.Add(z, "META-INF/license.lcpl", "{}")),
        });

        isError.Should().BeTrue();
        reply.GetProperty("code").GetString().Should().Be("epub_drm");
        reply.GetProperty("category").GetString().Should().Be("drm");
        reply.GetProperty("error").GetString().Should().NotBeNullOrWhiteSpace();
        reply.TryGetProperty("groups", out _).Should().BeFalse();
        (await CreditsLeftAsync(client)).Should().Be(100);
        NoUploadLeft();
    }

    [Fact]
    public async Task Not_base64_or_not_an_epub_is_refused_and_costs_nothing()
    {
        var factory = Factory(on: true);
        var id = NewId("bad");
        await SeedUserAsync(id);
        var client = As(factory, id);

        var (badError, bad) = await CallAsync(client, "validate_epub", new { filename = "book.epub", content = "not base64 at all!" });
        badError.Should().BeTrue();
        bad.GetProperty("error").GetString().Should().Contain("base64");

        var (zipError, zip) = await CallAsync(client, "validate_epub", new { filename = "book.epub", content = Convert.ToBase64String(Encoding.UTF8.GetBytes("plain text, not a zip")) });
        zipError.Should().BeTrue();
        zip.GetProperty("category").GetString().Should().Be("invalid");
        (await CreditsLeftAsync(client)).Should().Be(100);
        NoUploadLeft();
    }

    [Fact]
    public async Task A_busy_slot_answers_busy_with_retry_seconds_uncharged()
    {
        var queue = new EpubCheckQueue();
        using var held = await queue.EnterAsync(0, TimeSpan.FromSeconds(1), CancellationToken.None);
        var factory = Factory(on: true, queue, queueLength: 0);
        var id = NewId("busy");
        await SeedUserAsync(id);
        var client = As(factory, id);

        var (isError, reply) = await CallAsync(client, "validate_epub", new { filename = "book.epub", content = BookBase64() });

        isError.Should().BeFalse("busy is not an error: the assistant calls again");
        reply.GetProperty("status").GetString().Should().Be("busy");
        reply.GetProperty("retryAfterSeconds").GetInt32().Should().BeInRange(5, 600);
        reply.GetProperty("message").GetString().Should().Contain("Call validate_epub again").And.Contain("Nothing was charged");
        reply.TryGetProperty("usage", out _).Should().BeFalse("an uncharged call has no cost line");
        (await CreditsLeftAsync(client)).Should().Be(100);
        NoUploadLeft();

        // With a line allowed, a call that doesn't get the slot within its wait answers busy too.
        var waiting = Factory(on: true, queue, queueLength: 3);
        var (waitError, waited) = await CallAsync(As(waiting, id), "validate_epub", new { filename = "book.epub", content = BookBase64() });
        waitError.Should().BeFalse();
        waited.GetProperty("status").GetString().Should().Be("busy");
        (await CreditsLeftAsync(client)).Should().Be(100);
    }

    [Fact]
    public void The_EPUB_check_is_priced_as_the_plans_check_unless_the_plan_prices_it()
    {
        var free = ConnectorCredits.For("free", JsonDocument.Parse("{}").RootElement);
        free[ConnectorCredits.EpubValidateKey].Should().Be(free["check"]).And.Be(40, "10 credits, in quarter credits");
        ConnectorCredits.Before(free, "validate_epub", null).Should().Be((ConnectorCredits.EpubValidateKey, 40));
        var cheaper = ConnectorCredits.For("pro", JsonDocument.Parse("""{"creditPoints":{"check":5}}""").RootElement);
        cheaper[ConnectorCredits.EpubValidateKey].Should().Be(20, "unset, it follows the plan's check (5 credits)");
        var own = ConnectorCredits.For("pro", JsonDocument.Parse("""{"creditPoints":{"check":5,"epub.validate":2.5}}""").RootElement);
        own[ConnectorCredits.EpubValidateKey].Should().Be(10, "a plan that prices it is read");
        ConnectorCredits.Actions.Should().ContainKey(ConnectorCredits.EpubValidateKey);
    }
}
