using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lilia.Api.Features.Steps.Contracts;
using Lilia.Api.Features.Steps.Services;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lilia.Api.Features.Steps.Activity;

/// <summary>
/// One <c>[Activity]</c> line per connector (MCP) call (14 Dec 2026). Before this, a call left only the request line
/// "HTTP POST /api/mcp responded 200", with no tool and no person in its text.
/// <list type="bullet">
/// <item>A tool call, after it ends: <c>[Activity] mcp add_block user=… app=Claude doc=… result=ok 84ms</c>. The outermost
/// call-tool filter, so a call the allowance refuses is logged too, as <c>limit</c>.</item>
/// <item>Every other request (initialize, tools/list, prompts/list, resources/list, prompts/get…), as it arrives:
/// <c>[Activity] mcp tools/list user=… app=Claude</c>. Not <c>ping</c> or notifications: they're no one's action.</item>
/// </list>
/// Never an argument's content: the tool's name, the <c>documentId</c> when it is an id, and a prompt's name.
/// </summary>
public static class McpActivity
{
    /// <summary>A refusal a tool writes in its own reply, before doing anything (no write permission for this app).</summary>
    private const string ReadOnlyApp = "This app was connected to Lilia before it could edit";

    public static McpRequestHandler<CallToolRequestParams, CallToolResult> CallToolFilter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (request, ct) =>
    {
        var started = Stopwatch.GetTimestamp();
        var outcome = ActivityOutcome.Open();
        string result = "error";
        try
        {
            var reply = await next(request, ct);
            result = outcome.Result ?? ResultOf(reply);
            return reply;
        }
        finally
        {
            try
            {
                request.Services?.GetService<ActivityLog>()?.Record(new ActivityEvent(
                    ActivityLog.Mcp,
                    ConnectorSteps.ToolName(request.Params?.Name),
                    StepSession.UserIdOf(request.User),
                    ActivityLog.AppOf(request.Services, request.User, request.Server?.ClientInfo?.Name),
                    ConnectorSteps.DocumentOf(request.Params),
                    result,
                    (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(started).TotalMilliseconds)));
            }
            catch
            {
                // A log line is never worth a failed call.
            }
        }
    };

    /// <summary>
    /// <c>ok</c>, <c>error</c>, or <c>refused</c> when the tool refused before doing anything: its reply says
    /// <c>"category": "refused"</c> (unsafe LaTeX, a protected document) or that this app may only read. Only a short
    /// error reply is read, and only for those two markers; nothing of it is logged.
    /// </summary>
    internal static string ResultOf(CallToolResult reply)
    {
        if (reply.IsError != true) return "ok";
        if (reply.Content is not { Count: > 0 } || reply.Content[0] is not TextContentBlock { Text: { Length: < 4096 } text })
            return "error";
        if (text.Contains(ReadOnlyApp, StringComparison.Ordinal)) return "refused";
        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("category", out var c) && c.ValueKind == JsonValueKind.String
                && c.GetString() == "refused" ? "refused" : "error";
        }
        catch (JsonException)
        {
            return "error";
        }
    }

    /// <summary>The setup calls: one line each, as they arrive (tool calls have theirs from <see cref="CallToolFilter"/>).</summary>
    public static McpMessageHandler MessageFilter(McpMessageHandler next) => async (context, ct) =>
    {
        try
        {
            if (context.JsonRpcMessage is JsonRpcRequest rpc && Method(rpc) is { } method
                && context.Services?.GetService<ActivityLog>() is { } log)
                log.Record(new ActivityEvent(ActivityLog.Mcp, method, StepSession.UserIdOf(context.User),
                    ActivityLog.AppOf(context.Services, context.User, ConnectorSteps.ClientNameIn(rpc.Params)), null, null, null));
        }
        catch
        {
        }
        await next(context, ct);
    };

    /// <summary>
    /// The method as logged, or null for one that isn't logged here: <c>tools/call</c> (its own line), <c>ping</c>.
    /// A prompt asked for carries its name (<c>prompts/get:write_paper</c>); a name that isn't one of ours is "unknown".
    /// </summary>
    internal static string? Method(JsonRpcRequest rpc)
    {
        var m = rpc.Method;
        if (m is null or "tools/call" or "ping") return null;
        if (m.Length > 40 || !m.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '_' or '-' or '.')) return "unknown";
        if (m == "prompts/get")
        {
            var name = rpc.Params?["name"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            return $"prompts/get:{ConnectorSteps.ToolName(name)}";
        }
        return m;
    }
}
