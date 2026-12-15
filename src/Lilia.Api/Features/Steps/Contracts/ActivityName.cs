using Microsoft.AspNetCore.Http;

namespace Lilia.Api.Features.Steps.Contracts;

/// <summary>
/// Names a request as an action for its <c>[Activity]</c> line (15 Dec 2026, the owner: "Trace download actions from
/// ui"): a GET gets a line only when its endpoint names itself ("export pdf", "download pdf", "export typst pdf"…),
/// with the credits it cost after its status. A contract, so the export routes and filters outside the slice may name
/// their downloads; <c>WebActivityMiddleware</c> reads it.
/// </summary>
public static class ActivityName
{
    internal const string NameItem = "lilia.activity.action", CreditsItem = "lilia.activity.credits";

    /// <summary>Names this request as an action for its <c>[Activity]</c> line: needed for a GET to get one at all.</summary>
    public static void Name(HttpContext http, string action) => http.Items[NameItem] = action;

    /// <summary>The credits this request cost, as text ("10", "0", "17.5"), shown after its status.</summary>
    public static void Credits(HttpContext http, string credits) => http.Items[CreditsItem] = credits;
}
