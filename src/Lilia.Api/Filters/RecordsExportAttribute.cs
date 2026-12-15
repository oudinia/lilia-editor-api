using System.Security.Claims;
using Lilia.Api.Features.Steps.Activity;
using Lilia.Api.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Lilia.Api.Filters;

/// <summary>
/// Records a download from the export screens as an operation (<see cref="OperationLog"/>; paying per operation, 10 Nov
/// 2026). Only when the request says it is a download (<c>download=true</c>): the editor's live preview fetches the same
/// PDF route and is not an export. Only a file answer counts, not a 202 "still preparing" or an error. The LaTeX route
/// names its format by <c>mode</c>: <c>zip</c> (the default) or <c>tex</c>; <c>preview</c> shows the source and isn't one.
/// A Word file counts with or without <c>download</c> (4 Dec 2026: the plans count Word exports a month).
///
/// <para>One wallet (the owner, 15 Dec 2026): the same downloads are charged to the plan's monthly credits
/// (<see cref="CreditWallet"/>, <see cref="ExportCharging"/>) before the action runs, at the plan's price for the format,
/// and given back when no file is answered. The live preview (no <c>download</c>) is never charged. Each download also
/// names its <c>[Activity]</c> line ("export pdf"; "download pdf" with <c>via=preview</c>, the preview's own button).</para>
/// </summary>
public sealed class RecordsExportAttribute(string format) : TypeFilterAttribute(typeof(RecordsExportFilter))
{
    public string Format { get; } = format;

    private sealed class RecordsExportFilter(OperationLog operations) : IAsyncActionFilter
    {
        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            var http = context.HttpContext;
            var request = http.Request;
            var attribute = context.ActionDescriptor.EndpointMetadata.OfType<RecordsExportAttribute>().First();
            var format = attribute.Format;
            // Word has no preview, so every .docx answered is an export (4 Dec 2026): Free's Word exports a month are
            // counted from this record, and a call without download=true mustn't get one past the count.
            var isExport = format == "docx" || bool.TryParse(request.Query["download"], out var download) && download;
            if (format == "latex")
            {
                var mode = ((string?)request.Query["mode"])?.Trim().ToLowerInvariant();
                if (mode == "preview") isExport = false;
                format = mode == "tex" ? "tex" : "zip";
            }
            if (!isExport)
            {
                await next();
                return;
            }

            var user = http.User;
            var userId = user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
            var docId = context.RouteData.Values.TryGetValue("docId", out var raw) && Guid.TryParse(raw?.ToString(), out var id) ? id : (Guid?)null;
            var accessible = format == "pdf" && bool.TryParse(request.Query["accessible"], out var a) && a;
            WebActivityMiddleware.Name(http, ExportCharging.ActivityName(format, accessible, ((string?)request.Query["via"])?.Trim().ToLowerInvariant()));

            // The same document version in the same format is not charged twice within a day (CreditWallet.ReuseWindow).
            var action = ExportCharging.ActionFor(format, accessible);
            string? reuse = null;
            if (docId is { } doc && http.RequestServices.GetService<DocumentVersions>() is { } versions
                && await versions.OfAsync(doc, http.RequestAborted) is { } version)
                reuse = CreditWallet.ReuseKey(doc, version, action);
            var (refusal, charge) = await ExportCharging.BeginAsync(http, userId, action, reuse);
            if (refusal is not null)
            {
                context.Result = refusal;
                return;
            }

            ActionExecutedContext executed;
            try
            {
                executed = await next();
            }
            catch
            {
                await ExportCharging.EndAsync(http, userId, charge, given: false);
                throw;
            }
            var given = (executed.Exception is null || executed.ExceptionHandled) && executed.Result is FileResult;
            await ExportCharging.EndAsync(http, userId, charge, given);
            if (!given || userId is null) return;
            await operations.RecordExportAsync(userId, docId, format, "screens", accessible);
        }
    }
}
