using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;

namespace Lilia.Admin.Data;

/// <summary>One person in one hour: their latest step, how many, and the documents they touched (ids only).</summary>
public sealed record PulsePerson(
    string UserId, string Who, bool Test, DateTime LastAt, string LastWhat, string LastSource, int Steps, IReadOnlyList<Guid> Documents,
    string LastKind = "", IReadOnlyList<string>? Kinds = null, IReadOnlyList<PulseStep>? StepList = null, bool LoadedOnly = false);

/// <summary>One step of a person's hour, for the row opened in the Pulse (10 Dec 2026, the owner: "clickable to go to
/// details on his operations"): when, what in plain words, from where, and its document's id.</summary>
public sealed record PulseStep(DateTime At, string Kind, string What, string Source, Guid? DocumentId);

/// <summary>A document saved in an hour, by its row's last change (it holds only the latest one), with its owner.</summary>
public sealed record PulseDocument(Guid Id, DateTime At, string OwnerId, string Owner, bool Test);

/// <summary>One Paris hour: who was active, and which documents were last saved in it.</summary>
public sealed record PulseHour(DateOnly Day, int Hour, IReadOnlyList<PulsePerson> People, IReadOnlyList<PulseDocument> Saved);

/// <summary>A cell of the day-by-hour grid.</summary>
/// <summary>A cell of the day-by-hour grid: <see cref="People"/> active, <see cref="Loaded"/> whose app only loaded the connector.</summary>
public sealed record PulseCell(DateOnly Day, int Hour, int People, int Steps, IReadOnlyList<string> Names, int Loaded = 0);

public sealed record PulseView(
    IReadOnlyList<DateOnly> Days, IReadOnlyDictionary<(DateOnly Day, int Hour), PulseCell> Cells, IReadOnlyList<PulseHour> Hours,
    IReadOnlyList<PulsePerson> Now, int Steps, int People, bool Capped,
    IReadOnlyDictionary<DateOnly, int>? DayPeople = null, IReadOnlyList<PulsePerson>? NowLoaded = null);

/// <summary>The colour family of a step kind, for the Pulse's squares (10 Dec 2026).</summary>
public static class PulseKinds
{
    /// <summary>
    /// Steps an app records on its own when a conversation starts with the connector on (11 Dec 2026, the owner: "we can
    /// keep it but as a sign of being loaded in users, but not necessarily as active"): the connector's session start and
    /// the tool and prompt lists. Claude or ChatGPT does these whenever a chat opens; the person did nothing in Lilia.
    /// </summary>
    public static bool LoadOnly(string kind, string source) =>
        kind is "connector.tools_listed" or "connector.prompts_listed" || (kind == "session.start" && source == "connector");

    public static readonly (string Family, string Label)[] Legend =
        [("arrive", "Arrived, signed in"), ("write", "Opened, created, edited"), ("out", "Compiled, exported, imported"), ("ai", "Ask Lilia, Claude or ChatGPT"), ("err", "Error")];

    public static string Family(string kind) => kind switch
    {
        "document.open" or "document.create" or "document.created" or "editor.edit" => "write",
        "compile" or "export" or "import" => "out",
        "ask" => "ai",
        "error" => "err",
        _ when kind.StartsWith("connector.", StringComparison.Ordinal) && kind != "connector.connected" => "ai",
        _ => "arrive",
    };
}

/// <summary>
/// The Pulse (10 Dec 2026, the owner: "latest action or active document and user per date and hour … visualize in one
/// go the most recent activity and by whom"). Read from the steps the API records (<c>user_steps</c>, kept 30 days),
/// grouped by Paris day and hour: each person's latest step in that hour, their step count, and the documents their
/// steps named (ids, recorded since 10 Dec). The documents table adds each document's last save, attributed to its
/// owner, so hours before 10 Dec show documents too. No titles, no content; addresses masked as everywhere here.
/// </summary>
public sealed class AdminPulse(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock, IConfiguration configuration)
{
    /// <summary>Most steps read for one view; above it the oldest hours are left out (and the page says so).</summary>
    public const int MaxSteps = 50_000;

    /// <summary>Most steps listed when a person's row is opened (their newest).</summary>
    public const int MaxStepsShown = 60;

    private sealed record Step(DateTime At, string UserId, string Kind, string Source, string? Detail, Guid? DocumentId, (DateOnly Day, int Hour) Slot, bool Test)
    {
        public bool LoadOnly => PulseKinds.LoadOnly(Kind, Source);
    }

    /// <summary>"Right now": a step within this many minutes.</summary>
    public static readonly TimeSpan NowWindow = TimeSpan.FromMinutes(15);

    private readonly TestAccountRule _rule = new(configuration);

    public async Task<PulseView> LoadAsync(int days = 7, bool includeTest = false, CancellationToken ct = default)
    {
        days = Math.Clamp(days, 1, 30);
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var today = DateOnly.FromDateTime(Fmt.ParisLocal(now));
        var firstDay = today.AddDays(1 - days);
        // A day early in UTC, then trimmed to Paris days: Paris is ahead of UTC.
        var since = DateTime.SpecifyKind(firstDay.ToDateTime(TimeOnly.MinValue).AddDays(-1), DateTimeKind.Utc);

        var testIds = await _rule.TestIdsAsync(db, ct);
        var steps = await db.UserSteps.AsNoTracking().Where(s => s.At >= since)
            .OrderByDescending(s => s.At).Take(MaxSteps + 1)
            .Select(s => new { s.At, s.UserId, s.Kind, s.Source, s.Detail, s.DocumentId })
            .ToListAsync(ct);
        var capped = steps.Count > MaxSteps;
        if (capped) steps.RemoveAt(steps.Count - 1);

        var saved = await db.Documents.AsNoTracking()
            .Where(d => d.UpdatedAt >= since && !d.IsPlayground && !d.IsHelpContent && !d.IsStarter && !d.IsPublicTemplate)
            .OrderByDescending(d => d.UpdatedAt).Take(2_000)
            .Select(d => new { d.Id, d.UpdatedAt, d.OwnerId })
            .ToListAsync(ct);

        var ids = steps.Select(s => s.UserId).Concat(saved.Select(d => d.OwnerId)).Distinct().ToList();
        var emails = await db.Users.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Email }).ToDictionaryAsync(u => u.Id, u => u.Email, ct);
        string Who(string id) => AdminEmails.Mask(emails.GetValueOrDefault(id));

        static (DateOnly Day, int Hour) Slot(DateTime utc)
        {
            var local = Fmt.ParisLocal(utc);
            return (DateOnly.FromDateTime(local), local.Hour);
        }

        var kept = steps
            .Select(s => new Step(s.At, s.UserId, s.Kind, s.Source, s.Detail, s.DocumentId, Slot(s.At), testIds.Contains(s.UserId)))
            .Where(s => s.Slot.Day >= firstDay && (includeTest || !s.Test))
            .ToList();
        var savedKept = saved
            .Select(d => new PulseDocument(d.Id, d.UpdatedAt, d.OwnerId, Who(d.OwnerId), testIds.Contains(d.OwnerId)))
            .Where(d => Slot(d.At).Day >= firstDay && (includeTest || !d.Test))
            .ToList();

        // Steps come newest first, so each group's first step is the person's latest in that hour.
        PulsePerson Person(string userId, IReadOnlyList<Step> mine)
        {
            var last = mine[0];
            var list = mine.Take(MaxStepsShown).Reverse()
                .Select(s => new PulseStep(s.At, s.Kind, AdminActivity.What(s.Kind, s.Detail), s.Source, s.DocumentId)).ToList();
            return new PulsePerson(userId, Who(userId), last.Test, last.At, AdminActivity.What(last.Kind, last.Detail), last.Source,
                mine.Count, mine.Where(s => s.DocumentId is not null).Select(s => s.DocumentId!.Value).Distinct().ToList(),
                last.Kind, mine.Select(s => s.Kind).Reverse().ToList(), list, mine.All(s => s.LoadOnly));
        }
        var hours = kept.GroupBy(s => s.Slot)
            .Select(h => new
            {
                h.Key,
                // Active people first, then those whose app only loaded the connector.
                People = h.GroupBy(s => s.UserId).Select(p => Person(p.Key, p.ToList()))
                    .OrderBy(p => p.LoadedOnly).ThenByDescending(p => p.LastAt).ToList(),
            })
            .ToDictionary(h => h.Key, h => h.People);
        var savedBySlot = savedKept.GroupBy(d => Slot(d.At)).ToDictionary(g => g.Key, g => (IReadOnlyList<PulseDocument>)g.ToList());

        var slots = hours.Keys.Concat(savedBySlot.Keys).Distinct()
            .OrderByDescending(k => k.Day).ThenByDescending(k => k.Hour).ToList();
        var hourList = slots.Select(k => new PulseHour(k.Day, k.Hour,
                hours.TryGetValue(k, out var p) ? p : [],
                savedBySlot.TryGetValue(k, out var d) ? d : []))
            .ToList();

        var cells = hours.ToDictionary(h => h.Key,
            h => new PulseCell(h.Key.Day, h.Key.Hour, h.Value.Count(p => !p.LoadedOnly), h.Value.Sum(p => p.Steps),
                h.Value.Where(p => !p.LoadedOnly).Select(p => p.Who).ToList(), h.Value.Count(p => p.LoadedOnly)));

        var recentPeople = kept.Where(s => now - s.At <= NowWindow).GroupBy(s => s.UserId)
            .Select(p => Person(p.Key, p.ToList())).OrderByDescending(p => p.LastAt).ToList();
        var dayPeople = kept.Where(s => !s.LoadOnly).GroupBy(s => s.Slot.Day)
            .ToDictionary(g => g.Key, g => g.Select(s => s.UserId).Distinct().Count());

        var dayList = Enumerable.Range(0, days).Select(i => today.AddDays(-i)).ToList();
        // Active: anything but the connector loads. Those loads stay visible as "loaded" (11 Dec 2026).
        return new PulseView(dayList, cells, hourList, recentPeople.Where(p => !p.LoadedOnly).ToList(), kept.Count,
            kept.Where(s => !s.LoadOnly).Select(s => s.UserId).Distinct().Count(), capped, dayPeople,
            recentPeople.Where(p => p.LoadedOnly).ToList());
    }
}
