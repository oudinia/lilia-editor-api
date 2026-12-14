using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using Lilia.Api.Features.Steps.Contracts;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// Each connector (MCP) tool call as a step (30 Nov 2026): the tool's name, ok or error, and how long it took. The
/// outermost call-tool filter, so a call the daily allowance refuses is a step too (an error). Never the arguments,
/// but for the <c>documentId</c> (10 Dec 2026, the admin's Pulse): an id, never content.
/// </summary>
public static class ConnectorSteps
{
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (request, ct) =>
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = "error";
        try
        {
            var result = await next(request, ct);
            outcome = result.IsError == true ? "error" : "ok";
            return result;
        }
        finally
        {
            try
            {
                var userId = StepSession.UserIdOf(request.User);
                if (userId is not null && request.Services?.GetService<IUserSteps>() is { } steps)
                    steps.Record(new StepEntry(userId, StepKinds.ConnectorCall, "/api/mcp", null,
                        (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(started).TotalMilliseconds),
                        $"{ToolName(request.Params?.Name)}: {outcome}", DocumentId: DocumentOf(request.Params)));
            }
            catch
            {
                // A step is never worth a failed call.
            }
        }
    };

    /// <summary>The call's <c>documentId</c> argument, when it is a document id.</summary>
    internal static Guid? DocumentOf(CallToolRequestParams? p) =>
        p?.Arguments is { } args && args.TryGetValue("documentId", out var v) && v.ValueKind == JsonValueKind.String
        && Guid.TryParse(v.GetString(), out var id) ? id : null;

    /// <summary>
    /// The tool list an app loaded, once per visit (1 Dec 2026: six of eight connector sign-ups connected Claude, which
    /// listed the tools and never called one): the client's name, how many tools, and the answer's size in bytes.
    /// </summary>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ListToolsFilter(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) => async (request, ct) =>
    {
        var result = await next(request, ct);
        try
        {
            Listed(request.Services, request.User, request.Server?.ClientInfo?.Name, StepKinds.ConnectorToolsListed, "tools", result.Tools.Count,
                () => JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions).Length);
        }
        catch
        {
            // A step is never worth a failed list.
        }
        return result;
    };

    /// <summary>The prompt list an app loaded, once per visit.</summary>
    public static McpRequestHandler<ListPromptsRequestParams, ListPromptsResult> ListPromptsFilter(
        McpRequestHandler<ListPromptsRequestParams, ListPromptsResult> next) => async (request, ct) =>
    {
        var result = await next(request, ct);
        try
        {
            Listed(request.Services, request.User, request.Server?.ClientInfo?.Name, StepKinds.ConnectorPromptsListed, "prompts", result.Prompts.Count,
                () => JsonSerializer.SerializeToUtf8Bytes(result, McpJsonUtilities.DefaultOptions).Length);
        }
        catch
        {
        }
        return result;
    };

    /// <summary>
    /// The Lilia prompt an app opened (10 Dec 2026, the owner: which prompts people pick, for the admin's insights): its
    /// name and whether it worked. The arguments the person filled in (a topic, a venue) are never recorded.
    /// </summary>
    public static McpRequestHandler<GetPromptRequestParams, GetPromptResult> GetPromptFilter(
        McpRequestHandler<GetPromptRequestParams, GetPromptResult> next) => async (request, ct) =>
    {
        var outcome = "error";
        try
        {
            var result = await next(request, ct);
            outcome = "ok";
            return result;
        }
        finally
        {
            try
            {
                PromptOpened(request.Services, request.User, request.Params?.Name, outcome);
            }
            catch
            {
                // A step is never worth a failed prompt.
            }
        }
    };

    /// <summary>The prompt step: "write_paper: ok", in the person's current visit. Nothing else from the request.</summary>
    internal static void PromptOpened(IServiceProvider? services, System.Security.Claims.ClaimsPrincipal? user, string? name, string outcome)
    {
        var userId = StepSession.UserIdOf(user);
        if (userId is null || services?.GetService<IUserSteps>() is not { } steps) return;
        steps.Record(new StepEntry(userId, StepKinds.ConnectorPrompt, "/api/mcp", null, null, $"{ToolName(name)}: {outcome}"));
    }

    /// <summary>
    /// Keeps the client's name from <c>initialize</c> (or a request's <c>_meta</c> clientInfo) per person and app: the
    /// server runs stateless, so a later <c>tools/list</c> on an initialize-handshake revision doesn't carry it.
    /// </summary>
    public static McpMessageHandler RememberClient(McpMessageHandler next) => async (context, ct) =>
    {
        try
        {
            if (context.JsonRpcMessage is JsonRpcRequest { Method: "initialize" or "server/discover" } rpc
                && StepSession.UserIdOf(context.User) is { } userId
                && ClientNameIn(rpc.Params) is { } name
                && context.Services?.GetService<StepCoalescer>() is { } memory)
                memory.Remember(ClientKey(userId, context.User), name);
        }
        catch
        {
        }
        await next(context, ct);
    };

    internal static void Listed(IServiceProvider? services, System.Security.Claims.ClaimsPrincipal? user, string? clientName, string kind, string what,
        int count, Func<int> bytes)
    {
        var userId = StepSession.UserIdOf(user);
        if (userId is null || services?.GetService<IUserSteps>() is not { } steps || services.GetService<StepCoalescer>() is not { } memory) return;
        var http = services.GetService<IHttpContextAccessor>()?.HttpContext;
        var session = http is not null ? services.GetService<StepSession>()?.Resolve(http, steps)?.SessionId : null;
        if (!memory.Allow($"{kind}|{userId}|{session}", TimeSpan.FromHours(12))) return;
        var name = Clean(clientName) ?? memory.Remember(ClientKey(userId, user), null)
            ?? DeviceClass.AppOf(http?.Request.Headers.UserAgent.ToString());
        steps.Record(new StepEntry(userId, kind, "/api/mcp", null, null, $"client={name}; {what}={count}; bytes={bytes()}"));
    }

    internal static string ClientKey(string userId, System.Security.Claims.ClaimsPrincipal? user) =>
        $"clientname|{userId}|{user?.FindFirst("client_id")?.Value}";

    /// <summary>clientInfo.name from initialize's params, or from <c>_meta["io.modelcontextprotocol/clientInfo"]</c>.</summary>
    internal static string? ClientNameIn(JsonNode? parameters)
    {
        var name = parameters?["clientInfo"]?["name"] ?? parameters?["_meta"]?["io.modelcontextprotocol/clientInfo"]?["name"];
        return name is JsonValue v && v.TryGetValue<string>(out var s) ? Clean(s) : null;
    }

    /// <summary>A client's name, kept only when it is short plain text (letters, digits, space, dot, dash, underscore).</summary>
    internal static string? Clean(string? name)
    {
        var n = name?.Trim();
        return n is { Length: > 0 and <= 40 } && n.All(c => char.IsAsciiLetterOrDigit(c) || c is ' ' or '.' or '-' or '_') ? n : null;
    }

    /// <summary>A tool's name as the server knows them (lowercase words and underscores), else "unknown".</summary>
    internal static string ToolName(string? name) =>
        name is { Length: > 0 and <= 60 } && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_') ? name : "unknown";
}
