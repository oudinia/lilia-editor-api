using Lilia.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lilia.Api.Filters;

/// <summary>
/// Refuses the action on a cap-locked document (<see cref="DocumentCapLock"/>, 8 Dec 2026, launch-bot #312): an edit,
/// the check or a clean export of a document over its owner's per-document caps. Before the action runs, so the
/// controller's own error handling can't turn the plan limit into a 400 or a 500: the global filter answers 402
/// <c>PLAN_DOCUMENT_CAP</c> with the cap's message. The document is the route's <c>docId</c>, <c>documentId</c> or
/// <c>id</c>. <see cref="ExceptQuery"/>, as <c>name=value</c>, lets one mode through (the LaTeX route's
/// <c>mode=preview</c>, the editor's source view: a view, not an export).
/// </summary>
public sealed class CapLockedAttribute(DocumentCapLock.Refused what) : TypeFilterAttribute(typeof(CapLockedFilter))
{
    public DocumentCapLock.Refused What { get; } = what;

    public string? ExceptQuery { get; set; }

    private sealed class CapLockedFilter(DocumentCapLock capLock) : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var attribute = context.ActionDescriptor.EndpointMetadata.OfType<CapLockedAttribute>().Last();
            if (DocumentOf(context) is { } documentId && !Excepted(context, attribute.ExceptQuery))
                await capLock.EnsureNotLockedAsync(documentId, attribute.What, context.HttpContext.RequestAborted);
            await next();
        }

        private static Guid? DocumentOf(ActionExecutingContext context)
        {
            foreach (var name in new[] { "docId", "documentId", "id" })
                if (context.RouteData.Values.TryGetValue(name, out var raw) && Guid.TryParse(raw?.ToString(), out var id))
                    return id;
            return null;
        }

        private static bool Excepted(ActionExecutingContext context, string? except)
        {
            if (except?.Split('=', 2) is not [var name, var value]) return false;
            return string.Equals(context.HttpContext.Request.Query[name].ToString().Trim(), value, StringComparison.OrdinalIgnoreCase);
        }
    }
}
