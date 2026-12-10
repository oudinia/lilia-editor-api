namespace Lilia.Core.Entities;

/// <summary>
/// An app the author allowed from Lilia's own approval page (connected_app_approvals, 10 Dec 2026). The page
/// records it through the API just before handing the consent to the sign-in service, so the request passes
/// the two-step check like any other. <see cref="TwoStepPassed"/> says whether the account had two-step on and
/// the approving session had passed it. For an account with two-step on, an app's token is accepted only
/// with such a record: the consent alone came from a browser session the API never checked.
/// </summary>
public class ConnectedAppApproval
{
    public string UserId { get; set; } = "";
    /// <summary>The app's client id, as its tokens carry it (claim <c>client_id</c>).</summary>
    public string ClientId { get; set; } = "";
    public bool TwoStepPassed { get; set; }
    public DateTime ApprovedAt { get; set; }
}
