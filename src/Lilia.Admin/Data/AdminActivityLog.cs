using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Lilia.Admin.Data;

/// <summary>One action on the Activity log page: when, who (masked), from where, what, on which document, how it ended.</summary>
public sealed record ActivityLogRow(
    DateTime At, string? UserId, string Who, string Source, string Action, Guid? DocumentId, string? App, string? Result,
    int? ElapsedMs, bool Setup, bool Test)
{
    /// <summary>The result in a word for the page: ok, error, refused, limit, setup, or the status code.</summary>
    public string Outcome => Setup ? "setup" : Result ?? "–";

    /// <summary>For the colour: ok (a 2xx or 3xx too), refused or limit (a 4xx too), error (a 5xx too).</summary>
    public string Tone => Result switch
    {
        null => "setup",
        "ok" => "ok",
        "refused" or "limit" => "warn",
        "error" => "bad",
        _ when int.TryParse(Result, out var status) => status < 400 ? "ok" : status < 500 ? "warn" : "bad",
        _ => "",
    };
}

/// <summary>The feed's filters. <see cref="User"/> is an account id, or part of an email (looked up in users).</summary>
public sealed record ActivityLogFilter(string? Source = null, string? Action = null, string? User = null, bool HideSetup = false,
    bool IncludeTest = false, int Take = AdminActivityLog.FeedSize);

/// <summary>One day of the last 14: people who connected an app, people who did something (not setup), and the actions.</summary>
public sealed record ActivityLogDay(DateOnly Day, int Connected, int Active, int Actions);

public sealed record ActivityLogCount(string Action, string Source, int Count);

public sealed record ActivityLogSummary(IReadOnlyList<ActivityLogDay> Days, IReadOnlyList<ActivityLogCount> TopActions);

/// <summary>
/// The Activity log page (14 Dec 2026, the owner: "strong tracing", a pulse of what people do): the rows of
/// <c>activity_events</c>, one per action the API saw (a connector call, a write through the API, a document opened),
/// the same as its [Activity] log lines. A live feed with filters, one person's timeline, and the last 14 days in counts.
/// Ids, names of tools and routes, results and times only: there is no content in the table. Addresses masked; real
/// accounts by default, as on the other pages. Days are Paris days.
/// </summary>
public sealed class AdminActivityLog(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock, IConfiguration configuration)
{
    public const int FeedSize = 200;
    public const int TimelineSize = 500;
    public const int Days = 14;
    public const int TopActionsShown = 15;

    private readonly TestAccountRule _rule = new(configuration);

    /// <summary>The newest actions, newest first, filtered.</summary>
    public async Task<IReadOnlyList<ActivityLogRow>> FeedAsync(ActivityLogFilter filter, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.ActivityEvents.AsNoTracking();
        if (filter.Source is { Length: > 0 } source) q = q.Where(e => e.Source == source);
        if (filter.Action is { Length: > 0 } action)
        {
            var like = "%" + Escape(action.Trim()) + "%";
            q = q.Where(e => EF.Functions.ILike(e.Action, like, "\\"));
        }
        if (filter.HideSetup)
            q = q.Where(e => !((e.Source == "mcp" && ActivityEntry.SetupActions.Contains(e.Action))
                || (e.Source == ActivityEntry.HistorySource && ActivityEntry.HistorySetupActions.Contains(e.Action))));
        if (filter.User is { Length: > 0 } who)
        {
            var ids = await MatchingUsersAsync(db, who.Trim(), ct);
            q = q.Where(e => e.UserId != null && ids.Contains(e.UserId));
        }
        var testIds = await _rule.TestIdsAsync(db, ct);
        var take = Math.Clamp(filter.Take, 1, 1000);
        // Read more than shown when test accounts are left out, so the page still fills.
        var rows = await q.OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(filter.IncludeTest ? take : take * 4).ToListAsync(ct);
        return await ShapeAsync(db, rows.Where(r => filter.IncludeTest || r.UserId is null || !testIds.Contains(r.UserId)).Take(take).ToList(), testIds, ct);
    }

    /// <summary>One person's actions, newest first (the newest 500).</summary>
    public async Task<IReadOnlyList<ActivityLogRow>> TimelineAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var rows = await db.ActivityEvents.AsNoTracking().Where(e => e.UserId == userId)
            .OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(TimelineSize).ToListAsync(ct);
        return await ShapeAsync(db, rows, await _rule.TestIdsAsync(db, ct), ct);
    }

    /// <summary>
    /// The last 14 Paris days, newest first: people who connected an app (any connector call, setup included), people who
    /// did at least one action that isn't setup (any source), and those actions; then the 15 most used actions over the
    /// 14 days. Real accounts only unless <paramref name="includeTest"/>.
    /// </summary>
    public async Task<ActivityLogSummary> SummaryAsync(bool includeTest = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var today = Fmt.ParisDay(clock.GetUtcNow().UtcDateTime);
        var firstDay = today.AddDays(-(Days - 1));
        // A day's start in Paris, as UTC, with a day's margin either side: the rows are bucketed by Paris day below.
        var since = firstDay.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc).AddDays(-1);
        var testIds = includeTest ? new HashSet<string>() : await _rule.TestIdsAsync(db, ct);
        var rows = await db.ActivityEvents.AsNoTracking().Where(e => e.At >= since && e.UserId != null)
            .Select(e => new { e.At, e.UserId, e.Source, e.Action })
            .ToListAsync(ct);
        var real = rows
            .Where(r => !testIds.Contains(r.UserId!))
            .Select(r => new { Day = Fmt.ParisDay(r.At), r.UserId, r.Source, r.Action, Setup = ActivityEntry.IsSetup(r.Source, r.Action) })
            .Where(r => r.Day >= firstDay && r.Day <= today)
            .ToList();
        var days = Enumerable.Range(0, Days).Select(i => today.AddDays(-i)).Select(day =>
        {
            var of = real.Where(r => r.Day == day).ToList();
            return new ActivityLogDay(day,
                of.Where(r => ActivityEntry.IsConnector(r.Source, r.Action)).Select(r => r.UserId).Distinct().Count(),
                of.Where(r => !r.Setup).Select(r => r.UserId).Distinct().Count(),
                of.Count(r => !r.Setup));
        }).ToList();
        var top = real.Where(r => !r.Setup).GroupBy(r => (r.Action, r.Source))
            .Select(g => new ActivityLogCount(g.Key.Action, g.Key.Source, g.Count()))
            .OrderByDescending(c => c.Count).ThenBy(c => c.Action, StringComparer.Ordinal)
            .Take(TopActionsShown).ToList();
        return new ActivityLogSummary(days, top);
    }

    /// <summary>An account id as given, or the accounts whose email contains the text (at most 50).</summary>
    private static async Task<List<string>> MatchingUsersAsync(LiliaDbContext db, string who, CancellationToken ct)
    {
        var like = "%" + Escape(who) + "%";
        var ids = await db.Users.AsNoTracking().Where(u => u.Id == who || EF.Functions.ILike(u.Email, like, "\\"))
            .Select(u => u.Id).Take(50).ToListAsync(ct);
        if (!ids.Contains(who)) ids.Add(who);
        return ids;
    }

    private async Task<IReadOnlyList<ActivityLogRow>> ShapeAsync(LiliaDbContext db, List<ActivityEntry> rows, HashSet<string> testIds, CancellationToken ct)
    {
        var ids = rows.Where(r => r.UserId is not null).Select(r => r.UserId!).Distinct().ToList();
        var emails = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Email }).ToDictionaryAsync(u => u.Id, u => u.Email, ct);
        return rows.Select(r => new ActivityLogRow(r.At, r.UserId,
                r.UserId is null ? "nobody signed in" : emails.TryGetValue(r.UserId, out var email) ? AdminEmails.Mask(email) : r.UserId,
                r.Source, r.Action, r.DocumentId, r.App, r.Result, r.ElapsedMs,
                ActivityEntry.IsSetup(r.Source, r.Action),
                r.UserId is not null && testIds.Contains(r.UserId)))
            .ToList();
    }

    private static string Escape(string s) => s.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
}
