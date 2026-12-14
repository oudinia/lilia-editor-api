using Microsoft.AspNetCore.Components;

namespace Lilia.Admin.Components.Pages;

/// <summary>
/// A person's Connections tab (14 Dec 2026, the owner: "Separate pages per category better."): the person page on its
/// own address, showing their app's connections. A component of its own so that switching tabs re-renders the page.
/// </summary>
[Route("/activity-log/{UserId}/connections")]
public sealed class ActivityPersonConnectionsPage : ActivityPersonPage
{
    protected override bool ConnectionsTab => true;
}
