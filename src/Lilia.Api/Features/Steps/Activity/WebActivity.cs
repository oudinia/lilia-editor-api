using System.Diagnostics;
using System.Text.RegularExpressions;
using Lilia.Api.Features.Steps.Services;
using Microsoft.AspNetCore.SignalR;

namespace Lilia.Api.Features.Steps.Activity;

/// <summary>
/// One <c>[Activity]</c> line per write through the API (14 Dec 2026): POST, PUT, PATCH and DELETE under <c>/api</c>,
/// after the answer, by route template so the lines group:
/// <c>[Activity] web POST /api/documents/{id}/versions user=… doc=… status=201 41ms</c>.
/// <list type="bullet">
/// <item>Not <c>/api/mcp</c> (<see cref="McpActivity"/> has its own lines), nor reads (GET), nor a path no endpoint
/// answers (scans).</item>
/// <item>Not the noise: the browser's own error reports (<c>/api/logs</c>), the journey beacons (<c>/api/me/steps</c>),
/// maths read aloud (<c>/api/tools/math-speech</c>, one call per equation) and live previews and renders
/// (<c>…/preview</c>, <c>…/render</c>, <c>…/png</c>), which follow typing.</item>
/// <item>The document is the route's <c>documentId</c> or <c>docId</c>, or its <c>id</c> under <c>/api/documents</c>.</item>
/// </list>
/// Sign-in and sign-up happen at Stytch, in the browser; what reaches the API (sign-out, two-step, the sign-in and reset
/// emails, onboarding) is a POST and gets its line like any other write.
/// <para>Downloads (15 Dec 2026, the owner: "Trace download actions from ui"): a GET gets a line only when its endpoint
/// names itself as an action (<see cref="Name"/>): the editor's exports and downloads, <c>export pdf</c>,
/// <c>download pdf</c>, <c>export typst pdf</c>…, with the credits they cost after the status
/// (<c>status=200 +10cr</c>; <c>+0cr</c> for a free re-download). Every other GET (the live preview, images, reads) stays
/// silent, and a 202 "still preparing" is not the download yet: only its last answer is.</para>
/// </summary>
public sealed partial class WebActivityMiddleware(RequestDelegate next)
{
    private const string NameItem = "lilia.activity.action", CreditsItem = "lilia.activity.credits";

    /// <summary>Names this request as an action for its <c>[Activity]</c> line: needed for a GET to get one at all.</summary>
    public static void Name(HttpContext http, string action) => http.Items[NameItem] = action;

    /// <summary>The credits this request cost, as text ("10", "0", "17.5"), shown after its status.</summary>
    public static void Credits(HttpContext http, string credits) => http.Items[CreditsItem] = credits;

    /// <summary>The line's result: the status, and the credits when the request says what it cost (<c>200 +10cr</c>; at most 16 characters).</summary>
    internal static string ResultOf(int status, string? credits) =>
        credits is null ? status.ToString() : $"{status} +{credits}cr";

    private static readonly string[] SkippedPrefixes = ["api/logs", "api/me/steps", "api/tools/math-speech"];
    private static readonly string[] SkippedEndings = ["/preview", "/render", "/png"];

    [GeneratedRegex(@"\{(\*{0,2}\w+)[^}]*\}")] private static partial Regex Constraint();

    public async Task InvokeAsync(HttpContext http)
    {
        var write = IsWrite(http.Request.Method);
        if (!(write || HttpMethods.IsGet(http.Request.Method)) || !http.Request.Path.StartsWithSegments("/api")
            || http.Request.Path.StartsWithSegments("/api/mcp"))
        {
            await next(http);
            return;
        }
        var started = Stopwatch.GetTimestamp();
        var status = 500;
        try
        {
            await next(http);
            status = http.Response.StatusCode;
        }
        finally
        {
            try
            {
                var ms = (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                if (http.Items.TryGetValue(NameItem, out var named) && named is string action)
                {
                    // A download: its own name; a 202 is "still preparing", and the answer that gives the file gets the line.
                    if (status != StatusCodes.Status202Accepted && http.RequestServices.GetService<ActivityLog>() is { } log)
                        log.Record(new ActivityEvent(ActivityLog.Web, action, StepSession.UserIdOf(http.User), null, DocumentOfNamed(http),
                            ResultOf(status, http.Items.TryGetValue(CreditsItem, out var c) ? c as string : null), ms));
                }
                else if (write && Route(http) is { } route && http.RequestServices.GetService<ActivityLog>() is { } log)
                    log.Record(new ActivityEvent(ActivityLog.Web, $"{http.Request.Method} {route}", StepSession.UserIdOf(http.User),
                        null, DocumentOf(http, route), status.ToString(), ms));
            }
            catch
            {
            }
        }
    }

    /// <summary>A named request's document: the route's <c>documentId</c>, <c>docId</c> or <c>id</c>.</summary>
    private static Guid? DocumentOfNamed(HttpContext http)
    {
        foreach (var key in new[] { "documentId", "docId", "id" })
            if (http.Request.RouteValues.TryGetValue(key, out var v) && Guid.TryParse(v?.ToString(), out var id)) return id;
        return null;
    }

    internal static bool IsWrite(string method) =>
        HttpMethods.IsPost(method) || HttpMethods.IsPut(method) || HttpMethods.IsPatch(method) || HttpMethods.IsDelete(method);

    /// <summary><c>/api/documents/{id}/blocks</c>: the endpoint's template, without its constraints; null when no endpoint or skipped.</summary>
    internal static string? Route(HttpContext http)
    {
        if (http.GetEndpoint() is not RouteEndpoint { RoutePattern.RawText: { } raw }) return null;
        // "api/[controller]" resolves to the class's name ("api/Documents/{id:guid}"): literal parts in lowercase, as the
        // paths are, and parameters without their constraints.
        var template = string.Join('/', Constraint().Replace(raw.TrimStart('/'), "{$1}").Split('/')
            .Select(s => s.StartsWith('{') ? s : s.ToLowerInvariant()));
        if (SkippedPrefixes.Any(p => template.StartsWith(p, StringComparison.OrdinalIgnoreCase))
            || SkippedEndings.Any(e => template.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
            return null;
        return "/" + template;
    }

    internal static Guid? DocumentOf(HttpContext http, string route)
    {
        var values = http.Request.RouteValues;
        foreach (var key in new[] { "documentId", "docId" })
            if (values.TryGetValue(key, out var v) && Guid.TryParse(v?.ToString(), out var id)) return id;
        return route.StartsWith("/api/documents/{id}", StringComparison.Ordinal)
            && values.TryGetValue("id", out var d) && Guid.TryParse(d?.ToString(), out var doc) ? doc : null;
    }
}

/// <summary>
/// One <c>[Activity]</c> line when someone opens a document in the editor (14 Dec 2026): the hub joins
/// (<c>JoinDocument</c>, <c>JoinTypstDocument</c>), not the edits that follow (one per keystroke would drown the rest).
/// <c>[Activity] hub JoinDocument user=… doc=… result=ok 12ms</c>; a join the hub limit refuses is <c>refused</c>.
/// Registered before the rate filter, so it is the outer one.
/// </summary>
public sealed class ActivityHubFilter(ActivityLog log) : IHubFilter
{
    public static readonly IReadOnlySet<string> Joins = new HashSet<string>(StringComparer.Ordinal) { "JoinDocument", "JoinTypstDocument" };

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext context, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (!Joins.Contains(context.HubMethodName)) return await next(context);
        var started = Stopwatch.GetTimestamp();
        var result = "error";
        try
        {
            var value = await next(context);
            result = "ok";
            return value;
        }
        catch (HubException)
        {
            result = "refused";
            throw;
        }
        finally
        {
            try
            {
                Guid? doc = context.HubMethodArguments.Count > 0 && Guid.TryParse(context.HubMethodArguments[0]?.ToString(), out var id) ? id : null;
                log.Record(new ActivityEvent(ActivityLog.Hub, context.HubMethodName, StepSession.UserIdOf(context.Context.User), null, doc, result,
                    (int)Math.Min(int.MaxValue, Stopwatch.GetElapsedTime(started).TotalMilliseconds)));
            }
            catch
            {
            }
        }
    }
}

public static class ActivityRegistration
{
    /// <summary>The activity log, and its hub filter on every hub (before the rate filter's registration, so outside it).</summary>
    public static IServiceCollection AddActivityLog(this IServiceCollection services)
    {
        services.AddSingleton<ActivityLog>();
        services.AddSingleton<ActivityHubFilter>();
        services.Configure<HubOptions>(o => o.AddFilter<ActivityHubFilter>());
        return services;
    }
}
