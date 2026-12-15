using System.Globalization;
using Lilia.Api.Features.Steps.Activity;
using Lilia.Api.Mcp;
using Microsoft.AspNetCore.Mvc;

namespace Lilia.Api.Services;

/// <summary>
/// The editor's side of the one wallet (the owner, 15 Dec 2026): an export or download from the editor is charged to
/// <see cref="CreditWallet"/> before it runs and settled after, by <see cref="Filters.RecordsExportAttribute"/> (the
/// export routes) and the Typst app's PDF. What it cost and what is left go back in headers, so the screens update the
/// balance without asking again; a refusal is 402 with what the export costs, what is left and when it renews.
/// Every download names its <c>[Activity]</c> line here too ("export pdf", with its credits).
/// </summary>
public static class ExportCharging
{
    /// <summary>What the export cost, in credits ("10", "0" for a re-download or a free PDF of the day).</summary>
    public const string CostHeader = "X-Lilia-Credits-Cost";
    /// <summary>The plan's price for this export, in credits, even when it cost nothing this time.</summary>
    public const string PriceHeader = "X-Lilia-Credits-Price";
    /// <summary>What is left of the month after it, in credits.</summary>
    public const string LeftHeader = "X-Lilia-Credits-Left";
    /// <summary>The month's credits, in credits.</summary>
    public const string CapHeader = "X-Lilia-Credits-Cap";
    /// <summary>The packs' credits (with the change).</summary>
    public const string PacksHeader = "X-Lilia-Credits-Packs";
    /// <summary>When the month renews (ISO 8601, UTC).</summary>
    public const string RenewsHeader = "X-Lilia-Credits-Renews";
    /// <summary>"reused" (paid within 24 h), or "free-pdf" (a PDF of the day past the credits).</summary>
    public const string WhyFreeHeader = "X-Lilia-Credits-Free";

    /// <summary>The refusal codes: the wallet is empty; the format is not on the plan.</summary>
    public const string EmptyCode = "PLAN_CREDITS", NotOnPlanCode = "PLAN_FORMAT";

    /// <summary>The <c>creditPoints</c> key an editor export is priced as.</summary>
    public static string ActionFor(string format, bool accessible = false) => format switch
    {
        "pdf" => accessible ? ConnectorCredits.AccessiblePdfKey : "export.pdf",
        "docx" => "export.docx",
        "tex" => "export.tex",
        "zip" or "latex" => "export.zip",
        "html" => "export.html",
        "markdown" or "md" => "export.md",
        _ => $"export.{format}",
    };

    /// <summary>The activity line's name for an export ("export pdf", "export accessible pdf", "download pdf").</summary>
    public static string ActivityName(string format, bool accessible, string? via) =>
        (via == "preview" ? "download" : "export") + " " + (accessible ? "accessible pdf" : format == "markdown" ? "md" : format);

    /// <summary>
    /// Charges the export before it runs. Null when it may run (the charge to settle with <see cref="EndAsync"/>), else
    /// the 402 to answer. Without a user, or without the wallet in the services, it runs uncharged.
    /// </summary>
    public static async Task<(IActionResult? Refusal, CreditWallet.ExportCharge? Charge)> BeginAsync(
        HttpContext http, string? userId, string action, string? reuseKey)
    {
        if (userId is null || http.RequestServices.GetService<CreditWallet>() is not { } wallet) return (null, null);
        var charge = await wallet.ChargeExportAsync(userId, action, reuseKey, http.RequestAborted);
        if (!charge.Refused) return (null, charge);
        WebActivityMiddleware.Credits(http, "0");
        return (Refused(charge), charge);
    }

    /// <summary>
    /// Settles the export: given (a file answered), it is not charged again within the reuse window and the headers say
    /// what it cost and what is left; not given (an error, or 202 still preparing), what it was charged goes back.
    /// </summary>
    public static async Task EndAsync(HttpContext http, string? userId, CreditWallet.ExportCharge? charge, bool given)
    {
        if (userId is null || charge is null || http.RequestServices.GetService<CreditWallet>() is not { } wallet) return;
        if (!given)
        {
            await wallet.RefundExportAsync(userId, charge);
            if (charge.Applies) WebActivityMiddleware.Credits(http, "0");
            return;
        }
        // Off, or no monthly limit (staff, the plan limits off): nothing charged, no credits on the line or in the headers.
        if (!charge.Applies) return;
        await wallet.ConfirmExportAsync(userId, charge, CancellationToken.None);
        WebActivityMiddleware.Credits(http, ConnectorCredits.Format(charge.Charged));
        var h = http.Response.Headers;
        h[CostHeader] = ConnectorCredits.Format(charge.Charged);
        h[PriceHeader] = ConnectorCredits.Format(Math.Max(0, charge.Price));
        h[LeftHeader] = ConnectorCredits.Format(charge.Left);
        h[CapHeader] = ConnectorCredits.Format(charge.Cap);
        h[PacksHeader] = ConnectorCredits.Format(charge.Packs);
        h[RenewsHeader] = charge.RenewsAt.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        if (charge.Reused) h[WhyFreeHeader] = "reused";
        else if (charge.Spent?.FreePdf == true) h[WhyFreeHeader] = "free-pdf";
    }

    /// <summary>The 402 a refused export answers: the managed error shape, with the wallet's figures in credits.</summary>
    public static ObjectResult Refused(CreditWallet.ExportCharge charge)
    {
        var code = charge.Refusal == CreditWallet.NotOnPlan ? NotOnPlanCode : EmptyCode;
        return new ObjectResult(new
        {
            code,
            message = charge.Message,
            statusCode = StatusCodes.Status402PaymentRequired,
            timestamp = DateTimeOffset.UtcNow,
            credits = new
            {
                action = charge.Action,
                cost = charge.Price < 0 ? (decimal?)null : ConnectorCredits.ToCredits(charge.Price),
                left = ConnectorCredits.ToCredits(charge.Left),
                cap = ConnectorCredits.ToCredits(charge.Cap),
                packs = ConnectorCredits.ToCredits(charge.Packs),
                renewsAt = charge.RenewsAt,
                notOnPlan = charge.Refusal == CreditWallet.NotOnPlan,
            },
        }) { StatusCode = StatusCodes.Status402PaymentRequired };
    }
}
