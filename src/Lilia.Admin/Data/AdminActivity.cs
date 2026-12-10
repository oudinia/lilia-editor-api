using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Lilia.Admin.Data;

/// <summary>One line of the activity log: when, who (masked), what, from where.</summary>
public sealed record ActivityRow(DateTime At, string UserId, string Who, string Kind, string What, string Source, bool Test);

/// <summary>
/// The activity log (4 Dec 2026, Oussama: "a log on activity, since we know who's online … every time someone connects
/// or is online"): the steps the API already records in <c>user_steps</c> (sign-ups, session starts, an app connected,
/// documents opened, edits, imports, exports, connector calls, errors), newest first. Nothing new is tracked; no text,
/// title or content is in a step. Addresses are masked as everywhere in the console. Real accounts by default.
/// </summary>
public sealed class AdminActivity(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock, IConfiguration configuration)
{
    private readonly TestAccountRule _rule = new(configuration);

    /// <summary>The "connections" filter: arriving, not working.</summary>
    public static readonly string[] ConnectionKinds = ["account.created", "email.confirmed", "session.start", "connector.connected", "entry"];

    public async Task<IReadOnlyList<ActivityRow>> ListAsync(int hours = 24, bool includeTest = false, bool connectionsOnly = false,
        int take = 300, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = clock.GetUtcNow().UtcDateTime.AddHours(-Math.Clamp(hours, 1, 24 * 30));
        var q = db.UserSteps.AsNoTracking().Where(s => s.At >= since);
        if (connectionsOnly) q = q.Where(s => ConnectionKinds.Contains(s.Kind));
        var testIds = await _rule.TestIdsAsync(db, ct);
        // Read a little more than shown, so leaving test accounts out still fills the page.
        var steps = await q.OrderByDescending(s => s.At).Take(includeTest ? take : take * 4)
            .Select(s => new { s.At, s.UserId, s.Kind, s.Source, s.Detail }).ToListAsync(ct);
        var ids = steps.Select(s => s.UserId).Distinct().ToList();
        var emails = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)).Select(u => new { u.Id, u.Email }).ToDictionaryAsync(u => u.Id, u => u.Email, ct);
        return steps
            .Select(s => new ActivityRow(s.At, s.UserId, AdminEmails.Mask(emails.GetValueOrDefault(s.UserId)), s.Kind,
                What(s.Kind, s.Detail), s.Source, testIds.Contains(s.UserId)))
            .Where(r => includeTest || !r.Test)
            .Take(take)
            .ToList();
    }

    /// <summary>A step in plain words. A connector call names its tool (the step's Detail is a tool name, never content).</summary>
    public static string What(string kind, string? detail) => kind switch
    {
        "account.created" => "Signed up",
        "email.confirmed" => "Confirmed their email",
        "session.start" => "Started a session",
        "entry" => "Arrived",
        "connector.connected" => "Connected an app" + (detail is { Length: > 0 } ? $" ({detail})" : ""),
        "connector.tools_listed" => "App loaded Lilia's tools",
        "connector.prompts_listed" => "App loaded Lilia's prompts",
        "connector.prompt" => "App opened a Lilia prompt" + (detail is { Length: > 0 } ? $": {StoryText.PromptTitle(detail.Split(": ")[0])}" : ""),
        "connector.call" => "App used a tool" + (detail is { Length: > 0 } ? $": {detail}" : ""),
        "document.open" => "Opened a document",
        "document.create" or "document.created" => "Created a document",
        "editor.edit" => "Edited a document",
        "import" => "Imported a file",
        "export" => "Exported a document",
        "compile" => "Compiled a PDF",
        "ask" => "Asked Lilia",
        "error" => "Met an error" + (detail is { Length: > 0 } ? $" ({detail})" : ""),
        _ => kind,
    };
}
