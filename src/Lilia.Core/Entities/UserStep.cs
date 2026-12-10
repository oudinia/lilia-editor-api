namespace Lilia.Core.Entities;

/// <summary>
/// One step of a person's journey through Lilia (30 Nov 2026, the owner: staff read each user's journey as a story in
/// the admin, instead of reconstructing it from server logs). Written by the API's step capture
/// (<c>Features/Steps</c>), never on a request's own path: a bounded queue and a background writer.
///
/// <para>What a row never holds: document text, titles, prompts, block content, email addresses, IP addresses or
/// secrets. The route is a template (<c>/api/documents/{id}/blocks</c>), never the raw path or its query string;
/// <see cref="Detail"/> is a short non-personal note (a connector tool's name, an error code, an entry path's
/// referrer host, a device class). Kept 30 days (errors and the one-off milestones 90), then rolled up into
/// <see cref="UserStepDay"/>.</para>
/// </summary>
public class UserStep
{
    public long Id { get; set; }
    public string UserId { get; set; } = string.Empty;

    /// <summary>When it happened, UTC.</summary>
    public DateTime At { get; set; }

    /// <summary>A short code: <c>account.created</c>, <c>session.start</c>, <c>document.open</c>, <c>error</c>…</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary><c>web</c> | <c>connector</c> | <c>server</c>: where the step came from.</summary>
    public string Source { get; set; } = "server";

    /// <summary>The endpoint's route template, ids replaced; null for a step not tied to a request.</summary>
    public string? Route { get; set; }

    /// <summary>The HTTP status answered, when the step is a request.</summary>
    public int? Status { get; set; }

    public int? DurationMs { get; set; }

    /// <summary>The browser tab's session (<c>X-Lilia-Session</c>), the connector's (<c>Mcp-Session-Id</c>), or one the server made.</summary>
    public string? SessionId { get; set; }

    /// <summary>At most 200 characters, never personal.</summary>
    public string? Detail { get; set; }

    /// <summary>
    /// The document the step was about, when there is one (10 Dec 2026, the owner: the admin's Pulse shows "active
    /// document and user per date and hour"): its id only, never its title or content. From the route
    /// (<c>/api/documents/{id}…</c>) or a connector call's <c>documentId</c> argument.
    /// </summary>
    public Guid? DocumentId { get; set; }
}

/// <summary>
/// A day of one person's steps of one kind, kept 90 days after the raw steps are gone (30 Nov 2026).
/// </summary>
public class UserStepDay
{
    public string UserId { get; set; } = string.Empty;
    public DateOnly Day { get; set; }
    public string Kind { get; set; } = string.Empty;
    public int Count { get; set; }
    public int Errors { get; set; }
    public long TotalMs { get; set; }
}
