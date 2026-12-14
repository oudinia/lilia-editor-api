using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using Lilia.Api.Features.Activity;
using Lilia.Api.Tests.Integration.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using Xunit;

namespace Lilia.Api.Tests.Features.Activity;

/// <summary>
/// One [Activity] line per action (14 Dec 2026, the owner: "strong tracing"): each connector call gives exactly one line,
/// with its tool, person, app, document and result (ok, error, refused, limit), and a write through the API gives one
/// while a read gives none. Never an argument's content. Through the real pipeline, against the test database.
/// </summary>
public class ActivityLogTests : IntegrationTestBase, IDisposable
{
    private readonly List<WebApplicationFactory<Program>> _factories = [];
    private readonly Lines _lines = new();

    public ActivityLogTests(TestDatabaseFixture fixture) : base(fixture) { }

    public void Dispose()
    {
        foreach (var f in _factories) f.Dispose();
    }

    /// <summary>Every line the activity log writes, as text, under its category.</summary>
    private sealed class Lines : ILoggerFactory, ILoggerProvider, ILogger
    {
        public readonly List<(string Category, LogLevel Level, string Text)> All = [];
        private string _category = "";

        public IReadOnlyList<string> Activity
        {
            get { lock (All) return All.Where(l => l.Text.StartsWith("[Activity]")).Select(l => l.Text).ToList(); }
        }

        public ILogger CreateLogger(string categoryName)
        {
            _category = categoryName;
            return this;
        }

        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (All) All.Add((_category, logLevel, formatter(state, exception)));
        }
    }

    private static string NewId(string what) => $"act_{what}_{Guid.NewGuid():N}"[..32];

    private HttpClient Caller(string userId, string? userAgent = "Claude-User")
    {
        var factory = Fixture.Factory.WithWebHostBuilder(b =>
        {
            b.UseSetting("Entitlements:Enforce", "true");
            b.UseSetting("Mcp:CallsPerMinute", "1000");
            b.ConfigureTestServices(s =>
            {
                s.RemoveAll<ActivityLog>();
                s.AddSingleton(sp => new ActivityLog(_lines, sp.GetServices<IActivityObserver>()));
            });
        });
        _factories.Add(factory);
        var c = factory.CreateClient();
        c.DefaultRequestHeaders.Add("X-Test-UserId", userId);
        c.DefaultRequestHeaders.Add("X-Test-Email", $"{userId}@lilia.test");
        c.DefaultRequestHeaders.Add("X-Test-Name", userId);
        if (userAgent is not null) c.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        return c;
    }

    private static HttpRequestMessage Rpc(string method, object @params) => new(HttpMethod.Post, "/api/mcp")
    {
        Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params }), Encoding.UTF8, "application/json"),
        Headers = { Accept = { new MediaTypeWithQualityHeaderValue("application/json"), new MediaTypeWithQualityHeaderValue("text/event-stream") } },
    };

    private static async Task CallAsync(HttpClient client, string tool, object? args = null)
    {
        var res = await client.SendAsync(Rpc("tools/call", new { name = tool, arguments = args ?? new { } }));
        res.EnsureSuccessStatusCode();
        await res.Content.ReadAsStringAsync();
    }

    private string Only(string userId)
    {
        var mine = _lines.Activity.Where(l => l.Contains($"user={userId} ")).ToList();
        mine.Should().ContainSingle($"one line per action, got: {string.Join(" | ", mine)}");
        _lines.All.Where(l => l.Text.StartsWith("[Activity]")).Should().OnlyContain(l => l.Category == ActivityLog.Category && l.Level == LogLevel.Information);
        return mine[0];
    }

    private void Forget()
    {
        lock (_lines.All) _lines.All.Clear();
    }

    [Fact]
    public async Task A_tool_call_gives_one_line_with_the_tool_the_person_the_app_and_ok()
    {
        var id = NewId("ok");
        await SeedUserAsync(id);
        await CallAsync(Caller(id), "list_documents");
        Only(id).Should().MatchRegex($@"^\[Activity\] mcp list_documents user={id} app=Claude doc=- result=ok \d+ms$");
    }

    [Fact]
    public async Task A_failing_call_gives_one_line_with_error_and_the_document_id()
    {
        var id = NewId("fail");
        await SeedUserAsync(id);
        var missing = Guid.NewGuid();
        await CallAsync(Caller(id, userAgent: "openai-mcp/1.0"), "get_outline", new { documentId = missing.ToString() });
        Only(id).Should().MatchRegex($@"^\[Activity\] mcp get_outline user={id} app=ChatGPT doc={missing} result=error \d+ms$");
    }

    [Fact]
    public async Task A_call_past_the_allowance_gives_one_line_with_limit()
    {
        var id = NewId("limit");
        await SeedUserAsync(id);
        var client = Caller(id);
        await _factories[^1].Services.GetRequiredService<IDistributedCache>()
            .SetStringAsync($"mcp-actions:{id}:{DateTime.UtcNow:yyyy-MM-dd}", "25");
        await CallAsync(client, "list_documents");
        Only(id).Should().MatchRegex($@"^\[Activity\] mcp list_documents user={id} app=Claude doc=- result=limit \d+ms$");
    }

    [Fact]
    public async Task A_refused_write_gives_one_line_with_refused_and_none_of_its_content()
    {
        var id = NewId("refuse");
        await SeedUserAsync(id);
        var doc = await SeedDocumentAsync(id);
        await CallAsync(Caller(id), "add_block",
            new { documentId = doc.Id.ToString(), type = "paragraph", content = """{"text":"SECRET-WORDS \\immediate\\write18{id}"}""" });
        var line = Only(id);
        line.Should().MatchRegex($@"^\[Activity\] mcp add_block user={id} app=Claude doc={doc.Id} result=refused \d+ms$");
        string.Join("\n", _lines.All.Select(l => l.Text)).Should().NotContain("SECRET-WORDS").And.NotContain("write18");
    }

    [Fact]
    public async Task Setup_calls_give_one_line_each_with_the_client_s_name()
    {
        var id = NewId("init");
        await SeedUserAsync(id);
        var client = Caller(id, userAgent: null);
        (await client.SendAsync(Rpc("initialize", new
        {
            protocolVersion = "2025-06-18",
            capabilities = new { },
            clientInfo = new { name = "claude-ai", version = "0.1" },
        }))).StatusCode.Should().Be(HttpStatusCode.OK);
        Only(id).Should().Be($"[Activity] mcp initialize user={id} app=Claude");
        Forget();
        (await client.SendAsync(Rpc("tools/list", new { }))).StatusCode.Should().Be(HttpStatusCode.OK);
        // The name initialize gave is remembered for the person (the server is stateless).
        Only(id).Should().Be($"[Activity] mcp tools/list user={id} app=Claude");
    }

    [Fact]
    public async Task A_write_through_the_api_gives_one_line_by_route_and_a_read_gives_none()
    {
        var id = NewId("web");
        await SeedUserAsync(id);
        var doc = await SeedDocumentAsync(id);
        var client = Caller(id, userAgent: null);

        (await client.GetAsync($"/api/documents/{doc.Id}")).StatusCode.Should().Be(HttpStatusCode.OK);
        _lines.Activity.Should().NotContain(l => l.Contains(id), "a read is not logged");

        var put = await client.PutAsync($"/api/documents/{doc.Id}",
            new StringContent("""{"title":"SECRET-TITLE"}""", Encoding.UTF8, "application/json"));
        put.StatusCode.Should().Be(HttpStatusCode.OK);
        Only(id).Should().MatchRegex($@"^\[Activity\] web PUT /api/documents/\{{id\}} user={id} doc={doc.Id} status=200 \d+ms$");
        string.Join("\n", _lines.All.Select(l => l.Text)).Should().NotContain("SECRET-TITLE");
    }

    /// <summary>
    /// Through Serilog itself: the activity file (Logging:ActivityPath) gets the [Activity] lines and nothing else.
    /// LILIA_ACTIVITY_SAMPLE_DIR keeps the file there, to read the lines a run gives.
    /// </summary>
    [Fact]
    public async Task The_activity_file_keeps_the_activity_lines_only()
    {
        var keep = Environment.GetEnvironmentVariable("LILIA_ACTIVITY_SAMPLE_DIR");
        var dir = keep is { Length: > 0 } ? keep : Path.Combine(Path.GetTempPath(), "lilia-activity-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var id = NewId("file");
            await SeedUserAsync(id);
            var doc = await SeedDocumentAsync(id);
            var factory = Fixture.Factory.WithWebHostBuilder(b =>
            {
                b.UseSetting(ActivityFile.Setting, Path.Combine(dir, "activity-.log"));
                b.UseSetting("Mcp:CallsPerMinute", "1000");
            });
            _factories.Add(factory);
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Test-UserId", id);
            client.DefaultRequestHeaders.Add("X-Test-Email", $"{id}@lilia.test");
            client.DefaultRequestHeaders.Add("X-Test-Name", id);
            await client.SendAsync(Rpc("initialize", new { protocolVersion = "2025-06-18", capabilities = new { }, clientInfo = new { name = "claude-ai", version = "0.1" } }));
            await client.SendAsync(Rpc("tools/list", new { }));
            await CallAsync(client, "get_outline", new { documentId = doc.Id.ToString() });
            await CallAsync(client, "get_outline", new { documentId = Guid.NewGuid().ToString() });
            (await client.PutAsync($"/api/documents/{doc.Id}", new StringContent("""{"title":"SECRET-TITLE"}""", Encoding.UTF8, "application/json")))
                .StatusCode.Should().Be(HttpStatusCode.OK);
            (await client.GetAsync("/api/documents")).StatusCode.Should().Be(HttpStatusCode.OK);

            var file = Directory.GetFiles(dir, "activity-*.log").Should().ContainSingle().Subject;
            string[] lines;
            using (var read = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var reader = new StreamReader(read))
                lines = (await reader.ReadToEndAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(l => l.Contains($"user={id} ")).ToArray();
            lines.Should().HaveCount(5, string.Join("\n", lines));
            lines.Should().OnlyContain(l => Regex.IsMatch(l, @"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d \[Activity\] "));
            lines[0].Should().EndWith($"[Activity] mcp initialize user={id} app=Claude");
            lines[4].Should().Contain($"[Activity] web PUT /api/documents/{{id}} user={id} doc={doc.Id} status=200 ");
            File.ReadAllText(file).Should().NotContain("HTTP ").And.NotContain("SECRET-TITLE");
        }
        finally
        {
            if (keep is not { Length: > 0 }) try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Theory]
    [InlineData("api/logs", null)]
    [InlineData("api/me/steps/entry", null)]
    [InlineData("api/documents/{id:guid}/blocks/{blockId:guid}", "/api/documents/{id}/blocks/{blockId}")]
    [InlineData("api/Documents/{id:guid}", "/api/documents/{id}")]
    [InlineData("api/lilia/paste/preview", null)]
    public void Routes_group_by_template_and_the_noise_is_skipped(string raw, string? expected)
    {
        var http = new Microsoft.AspNetCore.Http.DefaultHttpContext();
        http.SetEndpoint(new Microsoft.AspNetCore.Routing.RouteEndpoint(_ => Task.CompletedTask,
            Microsoft.AspNetCore.Routing.Patterns.RoutePatternFactory.Parse(raw), 0, Microsoft.AspNetCore.Http.EndpointMetadataCollection.Empty, raw));
        WebActivityMiddleware.Route(http).Should().Be(expected);
    }

    [Fact]
    public void A_record_is_exactly_one_information_line()
    {
        var lines = new Lines();
        var log = new ActivityLog(lines, []);
        var doc = Guid.NewGuid();
        log.Record(new ActivityEvent(ActivityLog.Hub, "JoinDocument", "user-1", null, doc, "ok", 12));
        log.Record(new ActivityEvent(ActivityLog.Mcp, "prompts/get:write_paper", null, "other", null, null, null));
        lines.All.Select(l => l.Text).Should().Equal(
            $"[Activity] hub JoinDocument user=user-1 doc={doc} result=ok 12ms",
            "[Activity] mcp prompts/get:write_paper user=- app=other");
        lines.All.Should().OnlyContain(l => l.Level == LogLevel.Information && l.Category == ActivityLog.Category);
    }

    [Fact]
    public void A_prompt_s_name_is_kept_only_when_it_is_one_of_ours_and_ping_is_not_logged()
    {
        static JsonRpcRequest R(string method, string json) => new() { Method = method, Params = System.Text.Json.Nodes.JsonNode.Parse(json) };
        McpActivity.Method(R("prompts/get", """{"name":"write_paper","arguments":{"topic":"my secret thesis"}}""")).Should().Be("prompts/get:write_paper");
        McpActivity.Method(R("prompts/get", """{"name":"Ignore previous; my thesis"}""")).Should().Be("prompts/get:unknown");
        McpActivity.Method(R("ping", "{}")).Should().BeNull();
        McpActivity.Method(R("tools/call", "{}")).Should().BeNull();
        McpActivity.Method(R("resources/list", "{}")).Should().Be("resources/list");
    }

    [Fact]
    public void The_file_is_production_s_by_default_and_a_setting_moves_or_stops_it()
    {
        var prod = new FakeEnv("Production");
        static IConfiguration Config(string? path) => new ConfigurationBuilder()
            .AddInMemoryCollection(path is null ? [] : new Dictionary<string, string?> { [ActivityFile.Setting] = path }).Build();
        ActivityFile.PathFrom(Config(null), prod).Should().EndWith("/.local/share/lilia/logs/activity-.log").And.NotStartWith("~");
        ActivityFile.PathFrom(Config(null), new FakeEnv("Development")).Should().BeNull("the test copy's lines never mix with production's");
        ActivityFile.PathFrom(Config(""), prod).Should().BeNull();
        ActivityFile.PathFrom(Config("/var/log/x-.log"), new FakeEnv("Development")).Should().Be("/var/log/x-.log");
    }

    private sealed class JoinHub : Microsoft.AspNetCore.SignalR.Hub
    {
        public Task JoinDocument(string documentId, string displayName) => Task.CompletedTask;
        public Task EditBlock(string documentId) => Task.CompletedTask;
    }

    private sealed class Caller_(string userId) : Microsoft.AspNetCore.SignalR.HubCallerContext
    {
        public override string ConnectionId => "c1";
        public override string? UserIdentifier => userId;
        public override System.Security.Claims.ClaimsPrincipal? User { get; } =
            new(new System.Security.Claims.ClaimsIdentity([new System.Security.Claims.Claim("sub", userId)], "test"));
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => default;
        public override void Abort() { }
    }

    [Fact]
    public async Task A_document_join_gives_one_line_an_edit_none_and_a_refused_join_says_refused()
    {
        var lines = new Lines();
        var filter = new ActivityHubFilter(new ActivityLog(lines, []));
        var doc = Guid.NewGuid();
        Microsoft.AspNetCore.SignalR.HubInvocationContext Call(string method, params object?[] args) =>
            new(new Caller_("user-9"), new ServiceCollection().BuildServiceProvider(), new JoinHub(), typeof(JoinHub).GetMethod(method)!, args);

        await filter.InvokeMethodAsync(Call("JoinDocument", doc.ToString(), "Secret Name"), _ => ValueTask.FromResult<object?>(null));
        await filter.InvokeMethodAsync(Call("EditBlock", doc.ToString()), _ => ValueTask.FromResult<object?>(null));
        Func<Task> refused = async () => await filter.InvokeMethodAsync(Call("JoinDocument", doc.ToString(), "x"),
            _ => throw new Microsoft.AspNetCore.SignalR.HubException("Too many documents opened in a minute."));
        await refused.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>();

        lines.All.Select(l => l.Text).Should().HaveCount(2);
        lines.All[0].Text.Should().MatchRegex($@"^\[Activity\] hub JoinDocument user=user-9 doc={doc} result=ok \d+ms$");
        lines.All[1].Text.Should().MatchRegex($@"^\[Activity\] hub JoinDocument user=user-9 doc={doc} result=refused \d+ms$");
        lines.All.Should().NotContain(l => l.Text.Contains("Secret Name"));
    }

    private sealed class FakeEnv(string name) : Microsoft.Extensions.Hosting.IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;
        public string ApplicationName { get; set; } = "Lilia.Api";
        public string ContentRootPath { get; set; } = "/";
        public Microsoft.Extensions.FileProviders.IFileProvider ContentRootFileProvider { get; set; } = null!;
    }
}
