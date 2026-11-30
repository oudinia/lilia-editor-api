using System.Diagnostics;
using Lilia.Api.Features.Steps.Contracts;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// Each connector (MCP) tool call as a step (30 Nov 2026): the tool's name, ok or error, and how long it took. The
/// outermost call-tool filter, so a call the daily allowance refuses is a step too (an error). Never the arguments.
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
                        $"{ToolName(request.Params?.Name)}: {outcome}"));
            }
            catch
            {
                // A step is never worth a failed call.
            }
        }
    };

    /// <summary>A tool's name as the server knows them (lowercase words and underscores), else "unknown".</summary>
    internal static string ToolName(string? name) =>
        name is { Length: > 0 and <= 60 } && name.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '_') ? name : "unknown";
}
