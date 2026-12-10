using System.Diagnostics;
using Lilia.Api.Features.Steps.Contracts;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// The request side of a person's journey (30 Nov 2026). After the user sync, so the person is known: each signed-in
/// request in <see cref="StepRoutes"/>' list becomes a step with its route template, status and duration; any 4xx or
/// 5xx (but 401, and the known 403 of a document's summary) becomes an <c>error</c> step. Noisy steps are coalesced in
/// memory: an edit at most once per person, document and session every 10 minutes, a document opened once per
/// session, a compile once every 2 minutes, the same error once a minute.
///
/// <para>Never in the request's way: everything it does is wrapped, and the steps are queued, not written.</para>
/// </summary>
public sealed class StepCaptureMiddleware(RequestDelegate next, ILogger<StepCaptureMiddleware> logger)
{
    public static readonly TimeSpan EditWindow = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan OpenWindow = TimeSpan.FromHours(12);
    public static readonly TimeSpan CompileWindow = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan ErrorWindow = TimeSpan.FromMinutes(1);

    public async Task InvokeAsync(HttpContext http, IUserSteps steps, StepSession sessions, StepCoalescer coalescer)
    {
        StepSession.SessionOfRequest? info = null;
        try
        {
            if (!StepRoutes.Skip(http.Request.Path)) info = sessions.Resolve(http, steps);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Steps] session not resolved");
        }
        if (info is null)
        {
            await next(http);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        var threw = false;
        try
        {
            await next(http);
        }
        catch
        {
            threw = true;
            throw;
        }
        finally
        {
            try
            {
                Capture(http, info, steps, coalescer, threw ? 500 : http.Response.StatusCode,
                    (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(started).TotalMilliseconds));
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Steps] request step not captured");
            }
        }
    }

    internal static void Capture(HttpContext http, StepSession.SessionOfRequest info, IUserSteps steps, StepCoalescer coalescer, int status, int ms)
    {
        // The connector's calls are steps of their own (ConnectorSteps), with the tool's name.
        var mcp = http.Request.Path.StartsWithSegments("/api/mcp");
        var template = StepRoutes.Normalize((http.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText);
        var step = StepRoutes.Classify(http.Request.Method, template);

        if (status >= 400)
        {
            if (status == 401) return;
            // 1 Dec 2026: apps open the connector with a GET (an event stream the stateless server doesn't offer), get
            // 405 and carry on with POSTs. Not a failure anyone saw; recorded, it filled stories with "errors".
            if (mcp && status == 405) return;
            if (status == 403 && template is not null && template.EndsWith("/summary", StringComparison.Ordinal)) return;
            var route = template ?? "(no route)";
            var failedDoc = DocumentId(http, template);
            if (!coalescer.Allow($"error|{info.UserId}|{info.SessionId}|{route}|{status}", ErrorWindow)) return;
            steps.Record(new StepEntry(info.UserId, StepKinds.Error, route, status, ms, step?.Kind ?? (mcp ? StepKinds.ConnectorCall : null),
                info.Source, info.SessionId, DocumentId: failedDoc));
            return;
        }
        if (mcp || step is not { } s) return;

        var doc = DocumentId(http, template);
        var window = s.Kind switch
        {
            StepKinds.EditorEdit => EditWindow,
            StepKinds.DocumentOpen => OpenWindow,
            StepKinds.Compile => CompileWindow,
            _ => TimeSpan.Zero,
        };
        if (window > TimeSpan.Zero && !coalescer.Allow($"{s.Kind}|{info.UserId}|{info.SessionId}|{doc}", window)) return;
        steps.Record(new StepEntry(info.UserId, s.Kind, template, status, ms, s.Detail, info.Source, info.SessionId, DocumentId: doc));
    }

    /// <summary>
    /// The document a request is about: for coalescing, and stored with the step since 10 Dec 2026 (the admin's Pulse,
    /// the owner: "active document and user per date and hour"). A route value named <c>docId</c> or
    /// <c>documentId</c>, or <c>id</c> under <c>/api/documents/{id}</c> (elsewhere an <c>id</c> is something else).
    /// </summary>
    internal static Guid? DocumentId(HttpContext http, string? template)
    {
        var values = http.Request.RouteValues;
        foreach (var name in new[] { "docId", "documentId" })
            if (values.TryGetValue(name, out var v) && Guid.TryParse(v?.ToString(), out var g)) return g;
        if (template is not null && template.StartsWith("/api/documents/{id}", StringComparison.Ordinal)
            && values.TryGetValue("id", out var id) && Guid.TryParse(id?.ToString(), out var d)) return d;
        return null;
    }
}

public static class StepCaptureExtensions
{
    public static IApplicationBuilder UseUserSteps(this IApplicationBuilder app) => app.UseMiddleware<StepCaptureMiddleware>();
}
