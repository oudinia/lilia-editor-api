using Lilia.Api.Features.Steps.Contracts;
using Lilia.Api.Features.Steps.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lilia.Api.Features.Steps.Controllers;

/// <summary>
/// Where a person came from (30 Nov 2026): the web keeps the first page a not-yet-signed-in visitor landed on, with
/// <c>utm_source</c>, <c>ref</c> and the referrer's host, and sends it once after the first signed-in load. Only those
/// fields, validated and cut; ids in the path become <c>{id}</c> (a shared link's token is a secret).
/// </summary>
[ApiController]
[Route("api/me/steps")]
[Authorize]
public sealed class StepsController(IUserSteps steps, StepCoalescer coalescer) : ControllerBase
{
    /// <param name="Resource">The authorize page's <c>resource</c> (the connector URL an app was given): only its <c>?ref=</c> is kept (1 Dec 2026).</param>
    public sealed record EntryRequest(string? Path, string? UtmSource, string? Ref, string? ReferrerHost, string? Resource = null);

    [HttpPost("entry")]
    public IActionResult Entry([FromBody] EntryRequest? request)
    {
        var userId = StepSession.UserIdOf(User);
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var path = StepEntryPoint.Path(request?.Path);
        if (path is null) return BadRequest(new { message = "path must be a page path, like /connect" });
        var detail = StepEntryPoint.Detail(request?.UtmSource, request?.Ref ?? ConnectorRef.FromUrl(request?.Resource), request?.ReferrerHost);
        // Once: a second tab posting the same entry is not a second arrival.
        if (coalescer.Allow($"entry|{userId}", TimeSpan.FromDays(1)))
            steps.Record(new StepEntry(userId, StepKinds.Entry, Route: path, Detail: detail));
        return NoContent();
    }
}
