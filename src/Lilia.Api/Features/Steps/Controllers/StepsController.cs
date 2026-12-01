using Lilia.Api.Features.Steps.Contracts;
using Lilia.Api.Features.Steps.Services;
using Microsoft.AspNetCore.Authorization;
using Lilia.Infrastructure.Data;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Features.Steps.Controllers;

/// <summary>
/// Where a person came from (30 Nov 2026): the web keeps the first page a not-yet-signed-in visitor landed on, with
/// <c>utm_source</c>, <c>ref</c> and the referrer's host, and sends it once after the first signed-in load. Only those
/// fields, validated and cut; ids in the path become <c>{id}</c> (a shared link's token is a secret).
///
/// <para>Once per account (2 Dec 2026): the web now sends it per account rather than once per browser, so a second
/// account made in the same browser says where it came from too. The server keeps only an account's first entry, and
/// only within <see cref="NewAccountWindow"/> of its creation: an older account signing in on a new browser is not an
/// arrival.</para>
/// </summary>
[ApiController]
[Route("api/me/steps")]
[Authorize]
public sealed class StepsController(IUserSteps steps, StepCoalescer coalescer, LiliaDbContext db) : ControllerBase
{
    public static readonly TimeSpan NewAccountWindow = TimeSpan.FromDays(1);

    /// <param name="Resource">The authorize page's <c>resource</c> (the connector URL an app was given): only its <c>?ref=</c> is kept (1 Dec 2026).</param>
    public sealed record EntryRequest(string? Path, string? UtmSource, string? Ref, string? ReferrerHost, string? Resource = null);

    [HttpPost("entry")]
    public async Task<IActionResult> Entry([FromBody] EntryRequest? request, CancellationToken ct)
    {
        var userId = StepSession.UserIdOf(User);
        if (string.IsNullOrEmpty(userId)) return Unauthorized();
        var path = StepEntryPoint.Path(request?.Path);
        if (path is null) return BadRequest(new { message = "path must be a page path, like /connect" });
        var detail = StepEntryPoint.Detail(request?.UtmSource, request?.Ref ?? ConnectorRef.FromUrl(request?.Resource), request?.ReferrerHost);
        // Once per account: a second tab, a second browser or a later sign-in is not a second arrival.
        if (await db.UserSteps.AsNoTracking().AnyAsync(s => s.UserId == userId && s.Kind == StepKinds.Entry, ct)) return NoContent();
        var createdAt = await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => (DateTime?)u.CreatedAt).FirstOrDefaultAsync(ct);
        if (createdAt is { } created && created < DateTime.UtcNow - NewAccountWindow) return NoContent();
        // Two posts at once, before the first is written (the writer flushes every 2 s).
        if (coalescer.Allow($"entry|{userId}", TimeSpan.FromDays(1)))
            steps.Record(new StepEntry(userId, StepKinds.Entry, Route: path, Detail: detail));
        return NoContent();
    }
}
