using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;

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
    bool IncludeTest = false, int Take = AdminActivityLog.FeedSize, DateTime? Since = null);

/// <summary>One day of the last 14: people who connected an app, people who did something (not setup), and the actions.</summary>
public sealed record ActivityLogDay(DateOnly Day, int Connected, int Active, int Actions);

public sealed record ActivityLogCount(string Action, string Source, int Count);

public sealed record ActivityLogSummary(IReadOnlyList<ActivityLogDay> Days, IReadOnlyList<ActivityLogCount> TopActions);

/// <summary>
/// The cards at the top of the Activity log (14 Dec 2026, the owner: "I prefer clicking on a card and going to list of
/// activities and users"). Today is the Paris day so far; 14 days are today and the 13 Paris days before it.
/// </summary>
public sealed record ActivityLogCards(int ActiveToday, int Connected, int Active, int NewAccounts, int ActionsToday);

/// <summary>Which people the people list shows: one per card, or everyone seen in the 14 days.</summary>
public enum ActivityPeopleFilter
{
    /// <summary>Anyone with a row in the 14 days, setup calls included.</summary>
    All,
    /// <summary>At least one action today that isn't a setup call.</summary>
    Today,
    /// <summary>At least one connector call in the 14 days, setup included.</summary>
    Connected,
    /// <summary>At least one action in the 14 days that isn't a setup call.</summary>
    Active,
    /// <summary>Accounts created in the 14 days, with or without activity.</summary>
    New,
}

/// <summary>The people list's order, always largest or newest first.</summary>
public enum ActivityPeopleSort { Recent, Joined, Actions }

/// <summary>
/// One person on the people list. <see cref="LastAt"/> and <see cref="LastAction"/> are their newest row ever (a setup
/// call included: an app connecting is a visit); the counts and apps are over the list's period.
/// </summary>
public sealed record ActivityPerson(string UserId, string Who, bool Test, DateTime Joined, DateTime? LastAt, string? LastAction,
    string? LastSource, bool LastSetup, int Actions, int SetupCalls, IReadOnlyList<string> Apps, int Documents);

public sealed record ActivityPeople(ActivityPeopleFilter Filter, ActivityPeopleSort Sort, DateTime Since, IReadOnlyList<ActivityPerson> People, bool Capped);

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
    public const int PeopleShown = 500;

    private readonly TestAccountRule _rule = new(configuration);

    /// <summary>The newest actions, newest first, filtered.</summary>
    public async Task<IReadOnlyList<ActivityLogRow>> FeedAsync(ActivityLogFilter filter, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.ActivityEvents.AsNoTracking();
        if (filter.Source is { Length: > 0 } source) q = q.Where(e => e.Source == source);
        if (filter.Since is { } from) q = q.Where(e => e.At >= from);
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

    /// <summary>When today (Paris) started, and when the 14 days did, as UTC.</summary>
    public (DateTime Today, DateTime Since) Window()
    {
        var today = Fmt.ParisDay(clock.GetUtcNow().UtcDateTime);
        return (Fmt.ParisDayStartUtc(today), Fmt.ParisDayStartUtc(today.AddDays(-(Days - 1))));
    }

    // A row's kind in SQL, the same as ActivityEntry.IsSetup and IsConnector (the tests hold them together).
    private const string EventsSql = """
        select e.user_id, e.at, e.app,
               ((e.source = 'mcp' and e.action = any(@setup)) or (e.source = @history and e.action = any(@history_setup))) as setup,
               (e.source = 'mcp' or (e.source = @history and e.action like 'mcp %')) as connector
        from activity_events e
        where e.at >= @since and e.at <= @until and e.user_id is not null and not (e.user_id = any(@exclude))
        """;

    // "Until now" (a few minutes' margin for a row's own clock): the period never reaches past the console's clock.
    private List<NpgsqlParameter> Parameters(DateTime since, string[] exclude) =>
    [
        new("until", clock.GetUtcNow().UtcDateTime.AddMinutes(5)),
        new("setup", ActivityEntry.SetupActions),
        new("history_setup", ActivityEntry.HistorySetupActions),
        new("history", ActivityEntry.HistorySource),
        new("since", DateTime.SpecifyKind(since, DateTimeKind.Utc)),
        new("exclude", exclude),
    ];

    /// <summary>
    /// The numbers on the cards, counted by the database (one pass over the 14 days, grouped by person): people with an
    /// action today, people who connected an app, people who did something, new accounts, and today's actions. Setup
    /// calls are never actions; copied history rows count. Real accounts only unless <paramref name="includeTest"/>.
    /// </summary>
    public async Task<ActivityLogCards> CardsAsync(bool includeTest = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var (today, since) = Window();
        var exclude = includeTest ? [] : (await _rule.TestIdsAsync(db, ct)).ToArray();
        var parameters = Parameters(since, exclude);
        parameters.Add(new NpgsqlParameter("today", today));
        var rows = await db.Database.SqlQueryRaw<CardsRow>($"""
            with ev as ({EventsSql}),
            per as (
                select user_id,
                       count(*) filter (where not setup and at >= @today) as actions_today,
                       bool_or(connector) as connected,
                       count(*) filter (where not setup) as actions
                from ev
                where exists (select 1 from users u where u.id = ev.user_id)
                group by user_id)
            select (select count(*) from per where actions_today > 0)::int as "ActiveToday",
                   (select count(*) from per where connected)::int as "Connected",
                   (select count(*) from per where actions > 0)::int as "Active",
                   (select count(*) from users u where u.created_at >= @since and u.created_at <= @until and not (u.id = any(@exclude)))::int as "NewAccounts",
                   (select coalesce(sum(actions_today), 0) from per)::int as "ActionsToday"
            """, parameters.ToArray<object>()).ToListAsync(ct);
        var r = rows.Single();
        return new ActivityLogCards(r.ActiveToday, r.Connected, r.Active, r.NewAccounts, r.ActionsToday);
    }

    /// <summary>
    /// The people behind a card, one row each, grouped by the database (the 14 days, or today for
    /// <see cref="ActivityPeopleFilter.Today"/>): their newest row ever (by the (user_id, at) index), their actions and
    /// setup calls in the period, the apps they used, their documents. At most <see cref="PeopleShown"/>.
    /// </summary>
    public async Task<ActivityPeople> PeopleAsync(ActivityPeopleFilter filter = ActivityPeopleFilter.All,
        ActivityPeopleSort sort = ActivityPeopleSort.Recent, bool includeTest = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var (today, fourteen) = Window();
        var since = filter == ActivityPeopleFilter.Today ? today : fourteen;
        var testIds = await _rule.TestIdsAsync(db, ct);
        var parameters = Parameters(since, includeTest ? [] : testIds.ToArray());
        parameters.Add(new NpgsqlParameter("take", PeopleShown + 1));
        // Fixed fragments only: nothing from the address reaches the text of the query.
        var (from, where) = filter switch
        {
            ActivityPeopleFilter.New => ("users u left join per p on p.user_id = u.id",
                "u.created_at >= @since and u.created_at <= @until and not (u.id = any(@exclude))"),
            ActivityPeopleFilter.Connected => ("per p join users u on u.id = p.user_id", "p.connected"),
            ActivityPeopleFilter.Today or ActivityPeopleFilter.Active => ("per p join users u on u.id = p.user_id", "p.actions > 0"),
            _ => ("per p join users u on u.id = p.user_id", "true"),
        };
        var order = sort switch
        {
            ActivityPeopleSort.Joined => "u.created_at desc, l.at desc nulls last",
            ActivityPeopleSort.Actions => "coalesce(p.actions, 0) desc, l.at desc nulls last",
            _ => "l.at desc nulls last, u.created_at desc",
        };
        var rows = await db.Database.SqlQueryRaw<PersonRow>($"""
            with ev as ({EventsSql}),
            per as (
                select user_id,
                       count(*) filter (where not setup)::int as actions,
                       count(*) filter (where setup)::int as setup_calls,
                       bool_or(connector) as connected,
                       string_agg(distinct app, '|') filter (where app is not null) as apps
                from ev
                group by user_id)
            select u.id as "UserId", u.email as "Email", u.created_at as "Joined",
                   l.at as "LastAt", l.action as "LastAction", l.source as "LastSource",
                   coalesce(p.actions, 0) as "Actions", coalesce(p.setup_calls, 0) as "SetupCalls", p.apps as "Apps",
                   (select count(*) from documents d where d.owner_id = u.id and d.deleted_at is null and not d.is_playground)::int as "Documents"
            from {from}
            left join lateral (select x.at, x.action, x.source from activity_events x
                               where x.user_id = u.id order by x.at desc limit 1) l on true
            where {where}
            order by {order}, u.id
            limit @take
            """, parameters.ToArray<object>()).ToListAsync(ct);
        var people = rows.Take(PeopleShown).Select(r => new ActivityPerson(r.UserId, AdminEmails.Mask(r.Email), testIds.Contains(r.UserId),
                DateTime.SpecifyKind(r.Joined, DateTimeKind.Utc), r.LastAt is { } at ? DateTime.SpecifyKind(at, DateTimeKind.Utc) : null,
                r.LastAction, r.LastSource, r.LastSource is { } src && r.LastAction is { } act && ActivityEntry.IsSetup(src, act),
                r.Actions, r.SetupCalls, r.Apps is { Length: > 0 } apps ? apps.Split('|').Order(StringComparer.OrdinalIgnoreCase).ToList() : [],
                r.Documents))
            .ToList();
        return new ActivityPeople(filter, sort, since, people, rows.Count > PeopleShown);
    }

    public static ActivityPeopleFilter ParseFilter(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "today" => ActivityPeopleFilter.Today,
        "connected" => ActivityPeopleFilter.Connected,
        "active" => ActivityPeopleFilter.Active,
        "new" => ActivityPeopleFilter.New,
        _ => ActivityPeopleFilter.All,
    };

    public static ActivityPeopleSort ParseSort(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "joined" => ActivityPeopleSort.Joined,
        "actions" => ActivityPeopleSort.Actions,
        _ => ActivityPeopleSort.Recent,
    };

    private sealed class CardsRow
    {
        public int ActiveToday { get; set; }
        public int Connected { get; set; }
        public int Active { get; set; }
        public int NewAccounts { get; set; }
        public int ActionsToday { get; set; }
    }

    private sealed class PersonRow
    {
        public string UserId { get; set; } = "";
        public string? Email { get; set; }
        public DateTime Joined { get; set; }
        public DateTime? LastAt { get; set; }
        public string? LastAction { get; set; }
        public string? LastSource { get; set; }
        public int Actions { get; set; }
        public int SetupCalls { get; set; }
        public string? Apps { get; set; }
        public int Documents { get; set; }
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
