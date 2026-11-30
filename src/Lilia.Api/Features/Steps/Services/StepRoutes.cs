using System.Text.RegularExpressions;
using Lilia.Api.Features.Steps.Contracts;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// Which requests are steps, by their route template and method (30 Nov 2026): a curated list, so a new endpoint is
/// noise until it is added here. The template comes from the endpoint, never the raw path: ids are <c>{id}</c> and a
/// query string is never seen.
/// </summary>
public static partial class StepRoutes
{
    [GeneratedRegex(@"\{\*{1,2}[^}]*\}")] private static partial Regex CatchAll();
    [GeneratedRegex(@"\{[^}]*\}")] private static partial Regex Parameter();

    /// <summary><c>api/Documents/{docId:guid}/Blocks</c> → <c>/api/documents/{id}/blocks</c>.</summary>
    public static string? Normalize(string? rawTemplate)
    {
        if (string.IsNullOrWhiteSpace(rawTemplate)) return null;
        var t = CatchAll().Replace(rawTemplate.Trim(), "{*}");
        t = Parameter().Replace(t, m => m.Value == "{*}" ? m.Value : "{id}");
        t = "/" + t.Trim('/').ToLowerInvariant();
        return t.Length > 200 ? t[..200] : t;
    }

    /// <summary>Paths never captured: the admin's, health, polling, telemetry, test hooks and the public pages.</summary>
    private static readonly string[] Skipped =
    [
        "/api/admin", "/api/health", "/api/notifications", "/api/logs", "/api/sync/telemetry", "/api/e2e", "/api/dev",
        "/api/public", "/api/webhooks", "/api/me/steps", "/api/diagnostics", "/api/lilia/insertions",
    ];

    public static bool Skip(PathString path) =>
        !path.StartsWithSegments("/api") || Skipped.Any(s => path.StartsWithSegments(s, StringComparison.OrdinalIgnoreCase));

    private static readonly HashSet<string> Creates =
        ["/api/documents", "/api/documents/from-example", "/api/documents/{id}/duplicate", "/api/documents/shared/{id}/copy"];

    private static readonly HashSet<string> Imports =
    [
        "/api/lilia/imports/latex", "/api/lilia/imports/epub", "/api/lilia/jobs/import", "/api/lilia/import-review/sessions",
        "/api/lilia/import-review/sessions/{id}/finalize", "/api/bulk-imports", "/api/bulk-imports/{id}/files",
    ];

    private static readonly HashSet<string> Asks =
    [
        "/api/ai/ask", "/api/ai/architect", "/api/ai/conversations", "/api/ai/conversations/{id}/messages",
        "/api/ai/generate-block", "/api/ai/block/revise", "/api/ai/improve-text", "/api/ai/suggest-equation",
        "/api/ai/grammar-check", "/api/ai/citation-check", "/api/ai/generate-abstract",
    ];

    private static readonly HashSet<string> Compiles =
        ["/api/latex/{id}/pdf", "/api/latex/{id}/pdf/auto-fit", "/api/latex/{id}/png", "/api/latex/{id}/validate"];

    /// <summary>The step a request is, with a short detail taken from the template's own words; null when it is none.</summary>
    public static (string Kind, string? Detail)? Classify(string method, string? template)
    {
        if (template is null) return null;
        var get = HttpMethods.IsGet(method);
        var post = HttpMethods.IsPost(method);
        if (post && Creates.Contains(template)) return (StepKinds.DocumentCreate, null);
        if (get && template == "/api/documents/{id}") return (StepKinds.DocumentOpen, null);
        if (HttpMethods.IsPut(method) && template == "/api/documents/{id}") return (StepKinds.EditorEdit, null);
        if (!get && !HttpMethods.IsHead(method) && template.StartsWith("/api/documents/{id}/blocks", StringComparison.Ordinal))
            return (StepKinds.EditorEdit, null);
        if (get && template.StartsWith("/api/documents/{id}/export/", StringComparison.Ordinal)) return (StepKinds.Export, LastWord(template));
        if (post && template == "/api/lilia/jobs/export") return (StepKinds.Export, "job");
        if (post && Compiles.Contains(template)) return (StepKinds.Compile, LastWord(template));
        if (post && Imports.Contains(template)) return (StepKinds.Import, LastWord(template));
        if (post && Asks.Contains(template)) return (StepKinds.Ask, LastWord(template));
        return null;
    }

    /// <summary>The template's last literal word: <c>pdf</c> in <c>…/export/pdf</c>.</summary>
    internal static string? LastWord(string template) =>
        template.Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault(s => !s.StartsWith('{'));
}
