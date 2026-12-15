using Lilia.Api.Mcp;
using Lilia.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Lilia.Api.Controllers;

/// <summary>
/// <c>GET /api/me/wallet</c> (15 Dec 2026, one wallet; <c>/api/me/credits</c> is Ask Lilia's, kept apart): where the signed-in person's monthly credits stand and what each
/// editor export costs on their plan, so the export screens can say "PDF · 10 credits · 57.5 left" before the click.
/// The same figures the connector's counter shows (one counter). With <c>documentId</c>, also which exports of that
/// document's current version were paid within a day (a re-download is free). All figures in credits.
/// </summary>
[ApiController]
[Route("api/me/wallet")]
[Authorize]
public sealed class WalletController(CreditWallet wallet, DocumentVersions versions) : ControllerBase
{
    /// <summary>The editor's export formats and the <c>creditPoints</c> key each is priced as.</summary>
    internal static readonly IReadOnlyDictionary<string, string> Formats = new Dictionary<string, string>
    {
        ["pdf"] = ExportCharging.ActionFor("pdf"),
        ["pdf.accessible"] = ExportCharging.ActionFor("pdf", accessible: true),
        ["docx"] = ExportCharging.ActionFor("docx"),
        ["tex"] = ExportCharging.ActionFor("tex"),
        ["zip"] = ExportCharging.ActionFor("zip"),
        ["html"] = ExportCharging.ActionFor("html"),
        ["md"] = ExportCharging.ActionFor("markdown"),
        ["lml"] = ExportCharging.ActionFor("lml"),
    };

    [HttpGet]
    public async Task<IActionResult> Get([FromQuery] Guid? documentId, CancellationToken ct)
    {
        var userId = User.FindFirst("sub")?.Value ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (userId is null) return Unauthorized();
        if (!wallet.On) return Ok(new { wallet = false, limited = false });
        var plan = await wallet.PlanAsync(userId, ct);
        if (plan is null) return Ok(new { wallet = true, limited = false });
        var month = await wallet.MonthAsync(userId, ct);
        var prices = Formats.ToDictionary(f => f.Key, f =>
            plan.Rules.Points.TryGetValue(f.Value, out var units) ? units == ConnectorCredits.NotOnPlan ? (decimal?)null : ConnectorCredits.ToCredits(units) : 0m);

        var paid = new List<string>();
        if (documentId is { } doc && await versions.OfAsync(doc, ct) is { } version)
            foreach (var (format, action) in Formats)
                if (await wallet.PaidRecentlyAsync(userId, CreditWallet.ReuseKey(doc, version, action), ct))
                    paid.Add(format);

        return Ok(new
        {
            wallet = true,
            limited = true,
            plan = plan.Slug,
            cap = ConnectorCredits.ToCredits(month!.Cap),
            used = ConnectorCredits.ToCredits(month.Used),
            left = ConnectorCredits.ToCredits(month.Left),
            packs = ConnectorCredits.ToCredits(month.Packs),
            renewsAt = month.ResetsAt,
            freePdfPerDay = plan.FreePdfPerDay,
            prices,
            paid,
        });
    }
}
