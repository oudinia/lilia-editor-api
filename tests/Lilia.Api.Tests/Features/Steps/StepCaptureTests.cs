using System.Security.Claims;
using FluentAssertions;
using Lilia.Api.Features.Steps.Contracts;
using Lilia.Api.Features.Steps.Services;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Lilia.Api.Tests.Features.Steps;

/// <summary>
/// The request side of a person's journey (30 Nov 2026), without a database: which requests are steps, that a step
/// keeps the route template and never the path or its query, the error steps, the coalescing, the sessions, and that a
/// failing step never fails a request.
/// </summary>
public class StepCaptureTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 30, 18, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Recorder : IUserSteps
    {
        public List<StepEntry> Steps { get; } = [];
        public long Dropped => 0;
        public void Record(StepEntry entry) => Steps.Add(entry);
    }

    private sealed class Throwing : IUserSteps
    {
        public long Dropped => 0;
        public void Record(StepEntry entry) => throw new InvalidOperationException("the step writer is down");
    }

    private static DefaultHttpContext Request(string method, string path, string? template, string user = "user-a",
        string? session = "tab-session-0001", string? query = null, Dictionary<string, object?>? routeValues = null, string? clientId = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Method = method;
        http.Request.Path = path;
        if (query is not null) http.Request.QueryString = new QueryString(query);
        if (session is not null) http.Request.Headers[StepSession.WebHeader] = session;
        http.Request.Headers.UserAgent = "Mozilla/5.0 (Macintosh) AppleWebKit/537.36 Chrome/131.0 Safari/537.36";
        var claims = new List<Claim> { new("sub", user) };
        if (clientId is not null) claims.Add(new Claim("client_id", clientId));
        http.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
        if (template is not null)
            http.SetEndpoint(new RouteEndpoint(_ => Task.CompletedTask, RoutePatternFactory.Parse(template), 0, EndpointMetadataCollection.Empty, template));
        foreach (var (k, v) in routeValues ?? []) http.Request.RouteValues[k] = v;
        return http;
    }

    private static async Task<List<StepEntry>> Run(DefaultHttpContext http, int status, StepCoalescer? coalescer = null, Recorder? recorder = null)
    {
        recorder ??= new Recorder();
        coalescer ??= new StepCoalescer(new Clock());
        var middleware = new StepCaptureMiddleware(ctx => { ctx.Response.StatusCode = status; return Task.CompletedTask; },
            NullLogger<StepCaptureMiddleware>.Instance);
        await middleware.InvokeAsync(http, recorder, new StepSession(coalescer), coalescer);
        return recorder.Steps;
    }

    // ── Templates ──────────────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("api/Documents/{docId:guid}/Blocks/{id:guid}", "/api/documents/{id}/blocks/{id}")]
    [InlineData("/api/documents/{documentId:guid}/export/typst", "/api/documents/{id}/export/typst")]
    [InlineData("api/documents/shared/{*shareLink}", "/api/documents/shared/{*}")]
    [InlineData("api/upload/{**key}", "/api/upload/{*}")]
    public void A_template_s_parameters_become_ids_and_its_words_lowercase(string raw, string expected) =>
        StepRoutes.Normalize(raw).Should().Be(expected);

    [Theory]
    [InlineData("POST", "/api/documents", "document.create", null)]
    [InlineData("GET", "/api/documents/{id}", "document.open", null)]
    [InlineData("PUT", "/api/documents/{id}", "editor.edit", null)]
    [InlineData("PUT", "/api/documents/{id}/blocks/{id}", "editor.edit", null)]
    [InlineData("POST", "/api/documents/{id}/blocks/batch", "editor.edit", null)]
    [InlineData("GET", "/api/documents/{id}/export/pdf", "export", "pdf")]
    [InlineData("POST", "/api/latex/{id}/pdf", "compile", "pdf")]
    [InlineData("POST", "/api/lilia/import-review/sessions", "import", "sessions")]
    [InlineData("POST", "/api/ai/conversations/{id}/messages", "ask", "messages")]
    public void Listed_routes_are_steps(string method, string template, string kind, string? detail) =>
        StepRoutes.Classify(method, template).Should().Be((kind, detail));

    [Theory]
    [InlineData("GET", "/api/documents")]
    [InlineData("GET", "/api/documents/{id}/blocks")]
    [InlineData("POST", "/api/latex/block/{id}/validate")]
    [InlineData("GET", "/api/me/plan")]
    public void Other_routes_are_not(string method, string template) =>
        StepRoutes.Classify(method, template).Should().BeNull();

    [Theory]
    [InlineData("/api/admin/storage-usage")]
    [InlineData("/api/notifications/unread")]
    [InlineData("/health")]
    [InlineData("/api/sync/telemetry")]
    [InlineData("/hubs/document")]
    public void Admin_health_polling_and_telemetry_are_skipped(string path) =>
        StepRoutes.Skip(path).Should().BeTrue();

    [Fact]
    public async Task A_step_keeps_the_template_never_the_path_or_its_query()
    {
        var doc = Guid.NewGuid();
        var steps = await Run(Request("GET", $"/api/documents/{doc}/export/pdf", "api/documents/{docId:guid}/export/pdf",
            query: "?title=My+secret+thesis&token=abc", routeValues: new() { ["docId"] = doc.ToString() }), 200);

        var export = steps.Single(s => s.Kind == StepKinds.Export);
        export.Route.Should().Be("/api/documents/{id}/export/pdf");
        export.Detail.Should().Be("pdf");
        export.Status.Should().Be(200);
        export.DurationMs.Should().NotBeNull();
        export.Source.Should().Be(StepSources.Web);
        export.SessionId.Should().Be("tab-session-0001");
        var everything = string.Join("|", steps.Select(s => $"{s.Route} {s.Detail}"));
        everything.Should().NotContain(doc.ToString()).And.NotContain("secret").And.NotContain("token");
    }

    [Fact]
    public async Task The_first_request_of_a_session_starts_it_once_with_the_device_class()
    {
        var coalescer = new StepCoalescer(new Clock());
        var recorder = new Recorder();
        await Run(Request("GET", "/api/me/plan", "api/me/plan"), 200, coalescer, recorder);
        await Run(Request("GET", "/api/me/plan", "api/me/plan"), 200, coalescer, recorder);
        await Run(Request("GET", "/api/me/plan", "api/me/plan", session: "another-tab-0002"), 200, coalescer, recorder);

        var starts = recorder.Steps.Where(s => s.Kind == StepKinds.SessionStart).ToList();
        starts.Should().HaveCount(2, "one per tab session");
        starts[0].Detail.Should().Be("desktop · Chrome", "the agent as a class, never itself");
    }

    [Fact]
    public async Task Without_a_session_header_the_server_keeps_one_until_30_minutes_of_silence()
    {
        var clock = new Clock();
        var coalescer = new StepCoalescer(clock);
        var recorder = new Recorder();
        await Run(Request("POST", "/api/mcp", "api/mcp", session: null, clientId: "connected-app-test-claude-1234"), 200, coalescer, recorder);
        clock.Now += TimeSpan.FromMinutes(20);
        await Run(Request("POST", "/api/mcp", "api/mcp", session: null, clientId: "connected-app-test-claude-1234"), 200, coalescer, recorder);
        clock.Now += TimeSpan.FromMinutes(31);
        await Run(Request("POST", "/api/mcp", "api/mcp", session: null, clientId: "connected-app-test-claude-1234"), 200, coalescer, recorder);

        recorder.Steps.Count(s => s.Kind == StepKinds.SessionStart).Should().Be(2);
        recorder.Steps.Should().OnlyContain(s => s.Source == StepSources.Connector);
        recorder.Steps.Should().NotContain(s => s.Kind == StepKinds.ConnectorCall, "the MCP filter records the calls, with the tool's name");
        var connected = recorder.Steps.Single(s => s.Kind == StepKinds.ConnectorConnected);
        connected.OnlyIfFirst.Should().BeTrue("written only when the person has none for this app");
        connected.Detail.Should().Contain("claude-1234); ref=direct", "the app's registration id, cut");
    }

    [Fact]
    public async Task Edits_are_written_once_per_document_and_session_every_10_minutes()
    {
        var clock = new Clock();
        var coalescer = new StepCoalescer(clock);
        var recorder = new Recorder();
        var doc = Guid.NewGuid().ToString();
        DefaultHttpContext Edit(string d) => Request("PUT", $"/api/documents/{d}/blocks/{Guid.NewGuid()}", "api/documents/{docId:guid}/blocks/{id:guid}",
            routeValues: new() { ["docId"] = d, ["id"] = Guid.NewGuid().ToString() });

        for (var i = 0; i < 5; i++) await Run(Edit(doc), 200, coalescer, recorder);
        await Run(Edit(Guid.NewGuid().ToString()), 200, coalescer, recorder);
        clock.Now += TimeSpan.FromMinutes(11);
        await Run(Edit(doc), 200, coalescer, recorder);

        recorder.Steps.Count(s => s.Kind == StepKinds.EditorEdit).Should().Be(3, "the first, another document, and the same one 11 minutes on");
    }

    [Fact]
    public async Task A_document_is_opened_once_per_session()
    {
        var coalescer = new StepCoalescer(new Clock());
        var recorder = new Recorder();
        var doc = Guid.NewGuid().ToString();
        for (var i = 0; i < 3; i++)
            await Run(Request("GET", $"/api/documents/{doc}", "api/documents/{id:guid}", routeValues: new() { ["id"] = doc }), 200, coalescer, recorder);
        await Run(Request("GET", $"/api/documents/{doc}", "api/documents/{id:guid}", session: "new-tab-00003", routeValues: new() { ["id"] = doc }), 200, coalescer, recorder);

        recorder.Steps.Count(s => s.Kind == StepKinds.DocumentOpen).Should().Be(2);
    }

    // 10 Dec 2026 (the admin's Pulse): a step names its document by id, from the document's own routes only.
    [Fact]
    public async Task A_step_carries_the_id_of_the_document_it_was_about()
    {
        var doc = Guid.NewGuid();
        var opened = await Run(Request("GET", $"/api/documents/{doc}", "api/documents/{id:guid}", routeValues: new() { ["id"] = doc.ToString() }), 200);
        opened.Single(s => s.Kind == StepKinds.DocumentOpen).DocumentId.Should().Be(doc);

        var edited = await Run(Request("PUT", $"/api/documents/{doc}/blocks/{Guid.NewGuid()}", "api/documents/{docId:guid}/blocks/{id:guid}",
            routeValues: new() { ["docId"] = doc.ToString(), ["id"] = Guid.NewGuid().ToString() }), 200);
        edited.Single(s => s.Kind == StepKinds.EditorEdit).DocumentId.Should().Be(doc, "the block's own id is not the document's");

        var failed = await Run(Request("POST", $"/api/latex/{doc}/pdf", "api/latex/{documentId:guid}/pdf", routeValues: new() { ["documentId"] = doc.ToString() }), 500);
        failed.Single(s => s.Kind == StepKinds.Error).DocumentId.Should().Be(doc);

        var other = await Run(Request("DELETE", $"/api/comments/{doc}", "api/comments/{id:guid}", routeValues: new() { ["id"] = doc.ToString() }), 404);
        other.Single(s => s.Kind == StepKinds.Error).DocumentId.Should().BeNull("an id outside /api/documents/{id} is not a document's");
    }

    [Fact]
    public void A_connector_call_names_its_document_from_the_documentId_argument_only()
    {
        var doc = Guid.NewGuid();
        ConnectorSteps.DocumentOf(new ModelContextProtocol.Protocol.CallToolRequestParams
        {
            Name = "get_outline",
            Arguments = new Dictionary<string, System.Text.Json.JsonElement> { ["documentId"] = System.Text.Json.JsonSerializer.SerializeToElement(doc.ToString()) },
        }).Should().Be(doc);
        ConnectorSteps.DocumentOf(new ModelContextProtocol.Protocol.CallToolRequestParams
        {
            Name = "create_document",
            Arguments = new Dictionary<string, System.Text.Json.JsonElement> { ["title"] = System.Text.Json.JsonSerializer.SerializeToElement("My paper") },
        }).Should().BeNull();
        ConnectorSteps.DocumentOf(null).Should().BeNull();
    }

    [Theory]
    [InlineData(500, true)]
    [InlineData(404, true)]
    [InlineData(429, true)]
    [InlineData(401, false)]
    public async Task A_4xx_or_5xx_is_an_error_step_with_the_template_and_status(int status, bool recorded)
    {
        var steps = await Run(Request("POST", "/api/latex/x/pdf", "api/latex/{documentId:guid}/pdf"), status);
        var errors = steps.Where(s => s.Kind == StepKinds.Error).ToList();
        if (!recorded) { errors.Should().BeEmpty(); return; }
        errors.Should().ContainSingle();
        errors[0].Route.Should().Be("/api/latex/{id}/pdf");
        errors[0].Status.Should().Be(status);
        errors[0].Detail.Should().Be("compile", "what the request would have been");
        steps.Should().NotContain(s => s.Kind == StepKinds.Compile, "a failed request is its error step only");
    }

    [Fact]
    public async Task The_known_403_of_a_document_summary_is_not_an_error()
    {
        var steps = await Run(Request("POST", "/api/documents/x/summary", "api/documents/{id:guid}/summary"), 403);
        steps.Should().NotContain(s => s.Kind == StepKinds.Error);
    }

    [Fact]
    public async Task The_connector_GET_refused_with_405_is_not_an_error_but_a_500_there_is()
    {
        // 1 Dec 2026: apps try a GET on the stateless connector, get 405 and go on; it was filling stories with errors.
        var refused = await Run(Request("GET", "/api/mcp", null), 405);
        refused.Should().NotContain(s => s.Kind == StepKinds.Error);
        var failed = await Run(Request("POST", "/api/mcp", null), 500);
        failed.Should().Contain(s => s.Kind == StepKinds.Error && s.Status == 500);
    }

    [Fact]
    public async Task A_request_that_throws_is_a_500_error_step_and_still_throws()
    {
        var recorder = new Recorder();
        var coalescer = new StepCoalescer(new Clock());
        var middleware = new StepCaptureMiddleware(_ => throw new TimeoutException("boom"), NullLogger<StepCaptureMiddleware>.Instance);
        var act = () => middleware.InvokeAsync(Request("GET", "/api/documents/x", "api/documents/{id:guid}"), recorder, new StepSession(coalescer), coalescer);
        await act.Should().ThrowAsync<TimeoutException>();
        recorder.Steps.Should().Contain(s => s.Kind == StepKinds.Error && s.Status == 500);
    }

    [Fact]
    public async Task A_step_writer_that_throws_never_fails_the_request()
    {
        var coalescer = new StepCoalescer(new Clock());
        var reached = false;
        var middleware = new StepCaptureMiddleware(ctx => { reached = true; ctx.Response.StatusCode = 201; return Task.CompletedTask; },
            NullLogger<StepCaptureMiddleware>.Instance);
        var http = Request("POST", "/api/documents", "api/documents");

        await middleware.InvokeAsync(http, new Throwing(), new StepSession(coalescer), coalescer);

        reached.Should().BeTrue();
        http.Response.StatusCode.Should().Be(201);
    }

    [Fact]
    public async Task Nobody_signed_in_records_nothing()
    {
        var http = Request("POST", "/api/documents", "api/documents");
        http.User = new ClaimsPrincipal(new ClaimsIdentity());
        (await Run(http, 201)).Should().BeEmpty();
    }

    // ── The queue ──────────────────────────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void A_full_queue_drops_and_counts_instead_of_waiting()
    {
        var coalescer = new StepCoalescer(new Clock());
        var queue = new UserStepQueue(new StepSession(coalescer), new Clock(), NullLogger<UserStepQueue>.Instance);
        for (var i = 0; i < UserStepQueue.Capacity + 25; i++) queue.Record(new StepEntry("user-a", StepKinds.EditorEdit));
        queue.Dropped.Should().Be(25);
    }

    [Fact]
    public void Outside_a_request_a_step_is_the_server_s_and_long_fields_are_cut()
    {
        var queue = new UserStepQueue(new StepSession(new StepCoalescer(new Clock())), new Clock(), NullLogger<UserStepQueue>.Instance);
        queue.Record(new StepEntry("user-a", StepKinds.AccountCreated, Detail: new string('x', 500), Route: "/" + new string('y', 400)));
        queue.Reader.TryRead(out var q).Should().BeTrue();
        q!.Step.Source.Should().Be(StepSources.Server);
        q.Step.Detail!.Length.Should().Be(200);
        q.Step.Route!.Length.Should().Be(200);
        q.Step.At.Should().Be(new DateTime(2026, 11, 30, 18, 0, 0, DateTimeKind.Utc));
    }

    // ── Small pieces ───────────────────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_0 like Mac OS X) AppleWebKit/605.1.15 Version/18.0 Mobile/15E148 Safari/604.1", "phone · Safari")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 Chrome/131.0 Safari/537.36 Edg/131.0", "desktop · Edge")]
    [InlineData("Mozilla/5.0 (iPad; CPU OS 17_0 like Mac OS X) Gecko/20100101 Firefox/120.0 FxiOS/120.0", "tablet · Firefox")]
    [InlineData(null, "unknown")]
    public void A_user_agent_becomes_a_class(string? ua, string expected) => DeviceClass.Of(ua).Should().Be(expected);

    [Theory]
    [InlineData("get_outline", "get_outline")]
    [InlineData("Get Outline; drop table", "unknown")]
    [InlineData(null, "unknown")]
    public void A_tool_name_is_kept_only_when_it_looks_like_one(string? name, string expected) =>
        ConnectorSteps.ToolName(name).Should().Be(expected);

    // ── Connector sign-ups (1 Dec 2026) ────────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("glama", "glama")]
    [InlineData(" GLAMA ", "glama")]
    [InlineData("claude-dir", "claude-dir")]
    [InlineData("a_b", null)]
    [InlineData("glama!", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("abcdefghijklmnopqrstuvwxyz0123456", null)]
    public void A_ref_is_lowercase_letters_digits_and_dashes_up_to_32(string? raw, string? expected) =>
        ConnectorRef.Parse(raw).Should().Be(expected);

    [Theory]
    [InlineData("https://editor.liliaeditor.com/api/mcp?ref=glama", "glama")]
    [InlineData("https://editor.liliaeditor.com/api/mcp?x=1&ref=site", "site")]
    [InlineData("https://editor.liliaeditor.com/api/mcp", null)]
    [InlineData("not a url", null)]
    public void The_ref_is_read_from_a_connector_url(string url, string? expected) => ConnectorRef.FromUrl(url).Should().Be(expected);

    [Fact]
    public void The_ref_is_read_back_from_a_step_s_detail() =>
        (ConnectorRef.InDetail("Claude (abc); ref=glama"), ConnectorRef.InDetail("Claude (abc)"), ConnectorRef.InDetail("ref=site; from=x.com"))
            .Should().Be(("glama", (string?)null, "site"));

    [Theory]
    [InlineData("?ref=glama", "glama")]
    [InlineData("?ref=Glama!", "direct")]
    [InlineData(null, "direct")]
    public async Task The_connector_url_s_ref_goes_on_the_connection(string? query, string expected)
    {
        var steps = await Run(Request("POST", "/api/mcp", "api/mcp", session: null, query: query, clientId: "connected-app-test-claude-1234"), 200);
        steps.Single(s => s.Kind == StepKinds.ConnectorConnected).Detail.Should().EndWith($"; ref={expected}");
    }

    [Fact]
    public async Task A_ref_seen_once_is_remembered_for_that_app_and_person_when_later_calls_drop_it()
    {
        var clock = new Clock();
        var coalescer = new StepCoalescer(clock);
        var recorder = new Recorder();
        await Run(Request("POST", "/api/mcp", "api/mcp", session: null, query: "?ref=glama", clientId: "connected-app-test-claude-1234"), 200, coalescer, recorder);
        clock.Now += TimeSpan.FromDays(8);   // past the connection's memory: it is recorded again (the writer keeps the first)
        await Run(Request("POST", "/api/mcp", "api/mcp", session: null, clientId: "connected-app-test-claude-1234"), 200, coalescer, recorder);
        await Run(Request("POST", "/api/mcp", "api/mcp", session: null, clientId: "connected-app-other-5678"), 200, coalescer, recorder);

        var connected = recorder.Steps.Where(s => s.Kind == StepKinds.ConnectorConnected).Select(s => s.Detail).ToList();
        connected.Should().HaveCount(3);
        connected[1].Should().EndWith("; ref=glama", "kept from the first call that carried it");
        connected[2].Should().EndWith("; ref=direct", "another app has its own");
    }

    private static (ServiceProvider Services, Recorder Steps) ListServices(string? session)
    {
        var recorder = new Recorder();
        var http = Request("POST", "/api/mcp", "api/mcp", session: null, clientId: "connected-app-test-claude-1234");
        if (session is not null) http.Request.Headers[StepSession.McpHeader] = session;
        var services = new ServiceCollection()
            .AddSingleton<IUserSteps>(recorder)
            .AddSingleton(new StepCoalescer(new Clock()))
            .AddSingleton<StepSession>()
            .AddSingleton<IHttpContextAccessor>(new HttpContextAccessor { HttpContext = http })
            .BuildServiceProvider();
        return (services, recorder);
    }

    [Fact]
    public void An_opened_prompt_is_a_step_with_its_name_and_outcome_only()
    {
        var (services, steps) = ListServices("mcp-session-0003");
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user-p"), new Claim("client_id", "connected-app-test-claude-1234")], "Test"));

        ConnectorSteps.PromptOpened(services, user, "write_paper", "ok");
        ConnectorSteps.PromptOpened(services, user, "Ignore previous; my thesis on X", "error");

        steps.Steps.Select(s => (s.Kind, s.Detail)).Should().Equal(
            (StepKinds.ConnectorPrompt, "write_paper: ok"),
            (StepKinds.ConnectorPrompt, "unknown: error"));
        steps.Steps.Should().OnlyContain(s => s.UserId == "user-p");
    }

    [Fact]
    public void The_tool_list_is_a_step_once_per_visit_with_the_client_the_count_and_the_size()
    {
        var (services, steps) = ListServices("mcp-session-0001");
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "user-a"), new Claim("client_id", "connected-app-test-claude-1234")], "Test"));

        ConnectorSteps.Listed(services, user, "ClaudeAI", StepKinds.ConnectorToolsListed, "tools", 36, () => 48211);
        ConnectorSteps.Listed(services, user, "ClaudeAI", StepKinds.ConnectorToolsListed, "tools", 36, () => 48211);
        ConnectorSteps.Listed(services, user, "ClaudeAI", StepKinds.ConnectorPromptsListed, "prompts", 3, () => 900);

        var listed = steps.Steps.Where(s => s.Kind == StepKinds.ConnectorToolsListed).Should().ContainSingle().Subject;
        listed.Detail.Should().Be("client=ClaudeAI; tools=36; bytes=48211");
        steps.Steps.Should().ContainSingle(s => s.Kind == StepKinds.ConnectorPromptsListed && s.Detail == "client=ClaudeAI; prompts=3; bytes=900");

        var (other, otherSteps) = ListServices("mcp-session-0002");
        ConnectorSteps.Listed(other, user, null, StepKinds.ConnectorToolsListed, "tools", 36, () => 48211);
        otherSteps.Steps.Single(s => s.Kind == StepKinds.ConnectorToolsListed).Detail.Should().StartWith("client=app;", "no name given or kept: the agent's class");
    }

    [Fact]
    public void The_client_s_name_comes_from_initialize_or_the_request_s_meta_and_must_be_plain()
    {
        ConnectorSteps.ClientNameIn(System.Text.Json.Nodes.JsonNode.Parse("""{"protocolVersion":"2025-06-18","clientInfo":{"name":"claude-ai","version":"0.1"}}"""))
            .Should().Be("claude-ai");
        ConnectorSteps.ClientNameIn(System.Text.Json.Nodes.JsonNode.Parse("""{"_meta":{"io.modelcontextprotocol/clientInfo":{"name":"Toolbox"}}}"""))
            .Should().Be("Toolbox");
        ConnectorSteps.ClientNameIn(System.Text.Json.Nodes.JsonNode.Parse("""{"clientInfo":{"name":"<script>alert(1)</script>"}}""")).Should().BeNull();
        ConnectorSteps.ClientNameIn(null).Should().BeNull();
    }
}
