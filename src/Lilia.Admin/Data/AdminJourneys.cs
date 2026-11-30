using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>One line of a person's story: "18:04 Connector: get_outline — ok, 120 ms".</summary>
public sealed record StoryLine(DateTime At, string Text, bool Bad, int Count = 1, DateTime? Until = null);

/// <summary>A session's lines, with the silence before it when it was an hour or more.</summary>
public sealed record StorySession(string? SessionId, string Source, DateTime Start, DateTime End, IReadOnlyList<StoryLine> Lines, string? GapBefore);

public sealed record StoryDay(DateOnly Day, IReadOnlyList<StorySession> Sessions);

/// <summary>A day older than the raw steps: what the summary kept.</summary>
public sealed record SummaryDay(DateOnly Day, IReadOnlyList<KindCount> Kinds);
public sealed record KindCount(string Kind, int Count, int Errors);

/// <summary>A badge of the first session's funnel: when it was reached, and how long after the badge before it.</summary>
public sealed record FunnelBadge(string Label, DateTime? At, string? After);

public sealed record UserStory(string UserId, string Email, bool Test, DateTime CreatedAt, IReadOnlyList<FunnelBadge> Funnel,
    IReadOnlyList<StoryDay> Days, IReadOnlyList<SummaryDay> Older);

public sealed record StageCount(string Stage, int Reached, int StoppedHere);
public sealed record JourneyRow(string UserId, string Email, DateTime CreatedAt, string Furthest, DateTime? LastStep, bool Test);
public sealed record Journeys(int Days, AccountFilter Filter, int Accounts, IReadOnlyList<StageCount> Stages, IReadOnlyList<JourneyRow> Rows);

public sealed record CompileFailureRow(DateTime At, string UserId, string Email, bool Test, string EventType, string? Category, string? Token,
    Guid? DocumentId, bool? FixedLater);
public sealed record ImportFailureRow(DateTime At, string UserId, string Email, bool Test, string? Format, string ErrorClass, bool FixedLater);

/// <summary>
/// People's journeys, as stories (30 Nov 2026, the owner: staff read each user's journey in the admin instead of the
/// server's logs; new users sign up and then stop, and we couldn't see where). Reads <c>user_steps</c> (the API's step
/// capture), the compile events and, for what came before the steps, the account's own dates. Like the rest of the
/// console: never a document's text or title, never a prompt, never the raw error of a compile.
/// </summary>
public sealed class AdminJourneys(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock, IConfiguration? configuration = null)
{
    public const int MaxSteps = 3000;
    public static readonly TimeSpan GapWorthSaying = TimeSpan.FromHours(1);

    /// <summary>The cross-user view's stages, in order: an account's furthest is the last one it reached.</summary>
    public static readonly string[] Stages =
        ["Signed up", "Confirmed the address", "Created a document", "Edited", "Exported or compiled", "Used the connector"];

    private readonly TestAccountRule _rule = new(configuration);

    // ── One person's story ──────────────────────────────────────────────────────────────────────────────────────────

    public async Task<UserStory?> StoryAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.Id, u.Email, u.CreatedAt, Mark = db.AccountMarks.Where(m => m.UserId == u.Id).Select(m => m.Kind).FirstOrDefault() })
            .FirstOrDefaultAsync(ct);
        if (user is null) return null;

        var steps = (await db.UserSteps.AsNoTracking().Where(s => s.UserId == userId)
            .OrderByDescending(s => s.At).Take(MaxSteps).ToListAsync(ct)).OrderBy(s => s.At).ThenBy(s => s.Id).ToList();
        var since = steps.Count > 0 ? steps[0].At.AddDays(-1) : clock.GetUtcNow().UtcDateTime.AddDays(-30);
        // Never ErrorRaw: the category, the token and whether a later compile of the same document passed.
        var compiles = await db.LaTeXCompilationEvents.AsNoTracking()
            .Where(e => e.UserId == userId && e.OccurredAt >= since)
            .OrderByDescending(e => e.OccurredAt).Take(1000)
            .Select(e => new CompileItem(e.OccurredAt, e.EventType, e.Success, e.ErrorCategory, e.ErrorToken, e.DurationMs,
                e.Success || e.DocumentId == null ? null
                    : db.LaTeXCompilationEvents.Any(x => x.DocumentId == e.DocumentId && x.Success && x.OccurredAt > e.OccurredAt)))
            .ToListAsync(ct);

        var days = Build(steps, compiles);
        var oldest = steps.Count > 0 ? DateOnly.FromDateTime(steps[0].At) : DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
        var older = (await db.UserStepDays.AsNoTracking().Where(d => d.UserId == userId && d.Day < oldest)
                .OrderByDescending(d => d.Day).Take(400).ToListAsync(ct))
            .GroupBy(d => d.Day).OrderByDescending(g => g.Key)
            .Select(g => new SummaryDay(g.Key, g.OrderByDescending(k => k.Count).Select(k => new KindCount(k.Kind, k.Count, k.Errors)).ToList()))
            .ToList();

        var funnel = await FunnelAsync(db, userId, user.CreatedAt, steps, ct);
        return new UserStory(user.Id, user.Email, _rule.IsTest(user.Email, user.Id, user.Mark), user.CreatedAt, funnel, days, older);
    }

    internal sealed record CompileItem(DateTime At, string EventType, bool Success, string? Category, string? Token, int DurationMs, bool? FixedLater);

    private sealed record Item(DateTime At, string? Session, string Source, string Text, bool Bad);

    /// <summary>
    /// Steps and compiles into days (Paris) and sessions: a compile joins the session it happened in, else a session of
    /// its own; repeated lines in a row become one with a count; an hour or more of silence before a session is said.
    /// </summary>
    internal static IReadOnlyList<StoryDay> Build(IReadOnlyList<UserStep> steps, IReadOnlyList<CompileItem> compiles)
    {
        var items = steps.Select(s =>
        {
            var (text, bad) = StoryText.Describe(s.Kind, s.Source, s.Route, s.Status, s.DurationMs, s.Detail);
            return new Item(s.At, s.SessionId, s.Source, text, bad);
        }).ToList();

        // Each session's span, to place the compiles (which carry no session) in the one they happened in.
        var spans = items.Where(i => i.Session is not null).GroupBy(i => i.Session!)
            .Select(g => (Id: g.Key, Source: g.First().Source, From: g.Min(i => i.At), To: g.Max(i => i.At))).ToList();
        foreach (var c in compiles)
        {
            var (text, bad) = StoryText.Compile(c.EventType, c.Success, c.Category, c.Token, c.DurationMs, c.FixedLater);
            var span = spans.Where(s => c.At >= s.From.AddMinutes(-1) && c.At <= s.To.AddMinutes(10)).OrderByDescending(s => s.From).FirstOrDefault();
            items.Add(new Item(c.At, span.Id, span.Id is null ? "server" : span.Source, text, bad));
        }
        items.Sort((a, b) => a.At.CompareTo(b.At));

        // Sessions in order of their first line; lines without a session make one per quiet stretch.
        var sessions = new List<(string? Id, string Source, List<Item> Items)>();
        var open = new Dictionary<string, int>();
        foreach (var i in items)
        {
            var key = i.Session ?? "";
            if (open.TryGetValue(key, out var idx) && (i.Session is not null || i.At - sessions[idx].Items[^1].At < GapWorthSaying)
                && Fmt.ParisDay(sessions[idx].Items[0].At) == Fmt.ParisDay(i.At))
            {
                sessions[idx].Items.Add(i);
                continue;
            }
            sessions.Add((i.Session, i.Source, [i]));
            open[key] = sessions.Count - 1;
        }

        DateTime? lastEnd = null;
        var built = new List<(DateOnly Day, StorySession Session)>();
        foreach (var s in sessions)
        {
            var start = s.Items[0].At;
            var end = s.Items[^1].At;
            string? gap = lastEnd is { } le && start - le >= GapWorthSaying ? $"then nothing for {Fmt.Span(start - le)}" : null;
            lastEnd = lastEnd is { } l && l > end ? l : end;
            built.Add((Fmt.ParisDay(start), new StorySession(s.Id, s.Source, start, end, Merge(s.Items), gap)));
        }
        return built.GroupBy(b => b.Day).Select(g => new StoryDay(g.Key, g.Select(b => b.Session).ToList())).ToList();
    }

    private static List<StoryLine> Merge(List<Item> items)
    {
        var lines = new List<StoryLine>();
        foreach (var i in items)
        {
            if (lines.Count > 0 && StoryText.SameLine(lines[^1].Text, i.Text) && lines[^1].Bad == i.Bad)
            {
                var last = lines[^1];
                lines[^1] = last with { Count = last.Count + 1, Until = i.At };
                continue;
            }
            lines.Add(new StoryLine(i.At, i.Text, i.Bad));
        }
        return lines;
    }

    /// <summary>Signed up → confirmed → first document → first connector call, each with the time since the one before.</summary>
    private static async Task<IReadOnlyList<FunnelBadge>> FunnelAsync(LiliaDbContext db, string userId, DateTime createdAt,
        IReadOnlyList<UserStep> steps, CancellationToken ct)
    {
        DateTime? First(string kind) => steps.FirstOrDefault(s => s.Kind == kind)?.At;
        DateTime? Min(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a < b ? a : b;

        var signedUp = Min(First("account.created"), createdAt);
        var verified = await db.UserOnboarding.AsNoTracking().Where(o => o.UserId == userId).Select(o => o.VerifiedAt).FirstOrDefaultAsync(ct);
        var confirmed = Min(First("email.confirmed"), verified);
        var firstDoc = Min(First("document.create"), await db.Documents.IgnoreQueryFilters().AsNoTracking()
            .Where(d => d.OwnerId == userId && !d.IsPlayground).MinAsync(d => (DateTime?)d.CreatedAt, ct));
        var firstConnector = Min(First("connector.call"), await db.Operations.AsNoTracking()
            .Where(o => o.UserId == userId && o.Source == "connector").MinAsync(o => (DateTime?)o.CreatedAt, ct));

        var badges = new List<FunnelBadge>();
        DateTime? previous = null;
        foreach (var (label, at) in new[] { ("Signed up", signedUp), ("Confirmed", confirmed), ("First document", firstDoc), ("First connector call", firstConnector) })
        {
            badges.Add(new FunnelBadge(label, at, at is { } a && previous is { } p ? $"+{Fmt.Span(a > p ? a - p : TimeSpan.Zero)}" : null));
            if (at is not null) previous = at;
        }
        return badges;
    }

    // ── Where new accounts stopped ──────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The accounts created in the last <paramref name="days"/> days, real or test (<see cref="TestAccounts"/>): how many
    /// reached each stage, how many stopped there (their furthest), and each account's furthest.
    /// </summary>
    public async Task<Journeys> JourneysAsync(int days = 7, AccountFilter filter = AccountFilter.Real, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-days);
        var users = await _rule.Apply(db.Users.AsNoTracking(), db, filter).Where(u => u.CreatedAt >= since)
            .OrderByDescending(u => u.CreatedAt).Take(2000)
            .Select(u => new { u.Id, u.Email, u.CreatedAt, Mark = db.AccountMarks.Where(m => m.UserId == u.Id).Select(m => m.Kind).FirstOrDefault() })
            .ToListAsync(ct);
        var ids = users.Select(u => u.Id).ToList();

        var stepKinds = await db.UserSteps.AsNoTracking().Where(s => ids.Contains(s.UserId))
            .GroupBy(s => new { s.UserId, s.Kind }).Select(g => new { g.Key.UserId, g.Key.Kind, Last = g.Max(s => s.At) }).ToListAsync(ct);
        var has = stepKinds.ToLookup(s => s.UserId);
        var confirmed = (await db.UserOnboarding.AsNoTracking().Where(o => ids.Contains(o.UserId) && o.VerifiedAt != null).Select(o => o.UserId).ToListAsync(ct)).ToHashSet();
        var exported = (await db.UserOnboarding.AsNoTracking().Where(o => ids.Contains(o.UserId) && o.FirstExportAt != null).Select(o => o.UserId).ToListAsync(ct)).ToHashSet();
        var withDocs = (await db.Documents.IgnoreQueryFilters().AsNoTracking().Where(d => ids.Contains(d.OwnerId) && !d.IsPlayground)
            .Select(d => d.OwnerId).Distinct().ToListAsync(ct)).ToHashSet();
        var connector = (await db.Operations.AsNoTracking().Where(o => ids.Contains(o.UserId) && o.Source == "connector")
            .Select(o => o.UserId).Distinct().ToListAsync(ct)).ToHashSet();

        var rows = new List<JourneyRow>();
        var reached = new int[Stages.Length];
        var stopped = new int[Stages.Length];
        foreach (var u in users)
        {
            var kinds = has[u.Id].Select(k => k.Kind).ToHashSet();
            var at = new[]
            {
                true,
                confirmed.Contains(u.Id) || kinds.Contains("email.confirmed"),
                withDocs.Contains(u.Id) || kinds.Contains("document.create"),
                kinds.Contains("editor.edit"),
                exported.Contains(u.Id) || kinds.Contains("export") || kinds.Contains("compile"),
                connector.Contains(u.Id) || kinds.Contains("connector.call"),
            };
            var furthest = 0;
            for (var i = 0; i < at.Length; i++)
                if (at[i]) { reached[i]++; furthest = i; }
            stopped[furthest]++;
            rows.Add(new JourneyRow(u.Id, u.Email, u.CreatedAt, Stages[furthest], has[u.Id].Select(k => (DateTime?)k.Last).Max(),
                _rule.IsTest(u.Email, u.Id, u.Mark)));
        }
        return new Journeys(days, filter, users.Count,
            Stages.Select((s, i) => new StageCount(s, reached[i], stopped[i])).ToList(), rows.Take(200).ToList());
    }

    // ── Failed compiles and imports ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>The last days' failed compiles: who, the category and token, and whether a later compile of the same document passed.</summary>
    public async Task<IReadOnlyList<CompileFailureRow>> CompileFailuresAsync(int days = 7, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-days);
        var rows = await db.LaTeXCompilationEvents.AsNoTracking()
            .Where(e => e.OccurredAt >= since && !e.Success && e.UserId != null)
            .OrderByDescending(e => e.OccurredAt).Take(200)
            .Select(e => new
            {
                e.OccurredAt, UserId = e.UserId!, e.EventType, e.ErrorCategory, e.ErrorToken, e.DocumentId,
                Fixed = e.DocumentId == null ? (bool?)null
                    : db.LaTeXCompilationEvents.Any(x => x.DocumentId == e.DocumentId && x.Success && x.OccurredAt > e.OccurredAt),
            })
            .ToListAsync(ct);
        var who = await PeopleAsync(db, rows.Select(r => r.UserId), ct);
        return rows.Select(r =>
        {
            var p = who.GetValueOrDefault(r.UserId);
            return new CompileFailureRow(r.OccurredAt, r.UserId, p.Email ?? r.UserId, p.Test, r.EventType, r.ErrorCategory, r.ErrorToken, r.DocumentId, r.Fixed);
        }).ToList();
    }

    /// <summary>
    /// The last days' failed imports (the jobs table): who, the file's format, a class of the error (never its text, which
    /// can quote the file), and whether the same person imported successfully afterwards.
    /// </summary>
    public async Task<IReadOnlyList<ImportFailureRow>> ImportFailuresAsync(int days = 7, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-days);
        var rows = await db.Jobs.AsNoTracking()
            .Where(j => j.CreatedAt >= since && j.Status.ToLower() == "failed" && j.JobType.ToUpper().StartsWith("IMPORT"))
            .OrderByDescending(j => j.CreatedAt).Take(200)
            .Select(j => new
            {
                j.CreatedAt, j.UserId, j.SourceFormat, j.ErrorMessage,
                Fixed = db.Jobs.Any(x => x.UserId == j.UserId && x.JobType.ToUpper().StartsWith("IMPORT")
                    && x.Status.ToLower() == "completed" && x.CreatedAt > j.CreatedAt),
            })
            .ToListAsync(ct);
        var who = await PeopleAsync(db, rows.Select(r => r.UserId), ct);
        return rows.Select(r =>
        {
            var p = who.GetValueOrDefault(r.UserId);
            return new ImportFailureRow(r.CreatedAt, r.UserId, p.Email ?? r.UserId, p.Test, r.SourceFormat, StoryText.ErrorClass(r.ErrorMessage), r.Fixed);
        }).ToList();
    }

    private async Task<Dictionary<string, (string? Email, bool Test)>> PeopleAsync(LiliaDbContext db, IEnumerable<string> ids, CancellationToken ct)
    {
        var list = ids.Distinct().ToList();
        var users = await db.Users.AsNoTracking().Where(u => list.Contains(u.Id))
            .Select(u => new { u.Id, u.Email, Mark = db.AccountMarks.Where(m => m.UserId == u.Id).Select(m => m.Kind).FirstOrDefault() })
            .ToListAsync(ct);
        return users.ToDictionary(u => u.Id, u => ((string?)u.Email, _rule.IsTest(u.Email, u.Id, u.Mark)));
    }
}

/// <summary>A step in plain words (30 Nov 2026): what the story says for each kind.</summary>
public static class StoryText
{
    public static (string Text, bool Bad) Describe(string kind, string source, string? route, int? status, int? ms, string? detail)
    {
        var time = ms is { } t ? $", {Fmt.Number(t)} ms" : "";
        var d = string.IsNullOrWhiteSpace(detail) ? "" : detail;
        return kind switch
        {
            "account.created" => ("Signed up", false),
            "session.start" => (source == "connector" ? $"Connector session{Paren(d)}" : $"Opened Lilia{Paren(d)}", false),
            "email.confirmed" => ($"Confirmed the email address{Paren(d)}", false),
            "entry" => ($"Came from {route ?? "an unknown page"}{Paren(d)}", false),
            "document.create" => ("Created a document", false),
            "document.open" => ("Opened a document", false),
            "editor.edit" => ("Edited a document", false),
            "import" => ($"Imported{Paren(d)}{time}", false),
            "export" => ($"Exported {(d.Length > 0 ? d : "a document")}{time}", false),
            "compile" => ($"Compiled{Paren(d)}{time}", false),
            "ask" => ($"Asked Lilia{Paren(d)}{time}", false),
            "connector.connected" => ($"Connected an app{(d.Length > 0 ? $": {d}" : "")}", false),
            "connector.call" => ConnectorCall(d, ms),
            "error" => ($"Error {status?.ToString() ?? "?"} on {route ?? "(no route)"}{(d.Length > 0 ? $" ({d})" : "")}{time}", true),
            _ => ($"{kind}{Paren(d)}", false),
        };
    }

    private static (string, bool) ConnectorCall(string detail, int? ms)
    {
        // "get_outline: ok" → "Connector: get_outline — ok, 120 ms"
        var parts = detail.Split(": ", 2);
        var tool = parts[0].Length > 0 ? parts[0] : "a tool";
        var outcome = parts.Length > 1 ? parts[1] : "ok";
        return ($"Connector: {tool} — {outcome}{(ms is { } t ? $", {Fmt.Number(t)} ms" : "")}", outcome != "ok");
    }

    /// <summary>A compile event in plain words: ok, or failed with its category and token, fixed later or still failing.</summary>
    public static (string Text, bool Bad) Compile(string eventType, bool success, string? category, string? token, int ms, bool? fixedLater)
    {
        var what = eventType switch
        {
            "validate_document" => "Checked the document",
            "validate_block" => "Checked a block",
            "validate" => "Checked LaTeX",
            _ => $"Compile ({eventType})",
        };
        if (success) return ($"{what} — ok, {Fmt.Number(ms)} ms", false);
        var why = string.Join(" ", new[] { category ?? "unknown", token }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var then = fixedLater switch { true => "fixed later", false => "still failing", null => "no document" };
        return ($"{what} — failed: {why} ({then})", fixedLater != true);
    }

    /// <summary>Two lines are the same step repeated when their words match, timings aside.</summary>
    public static bool SameLine(string a, string b) => Strip(a) == Strip(b);

    private static string Strip(string s)
    {
        var i = s.LastIndexOf(", ", StringComparison.Ordinal);
        return i > 0 && s.EndsWith(" ms", StringComparison.Ordinal) ? s[..i] : s;
    }

    private static string Paren(string d) => d.Length > 0 ? $" ({d})" : "";

    /// <summary>A failed import's error as a class, never its text (it can quote the file).</summary>
    public static string ErrorClass(string? message)
    {
        var m = (message ?? "").ToLowerInvariant();
        if (m.Length == 0) return "no message";
        if (m.Contains("timeout") || m.Contains("timed out")) return "timeout";
        if (m.Contains("password") || m.Contains("encrypted")) return "protected file";
        if (m.Contains("too large") || m.Contains("too big") || m.Contains("size") || m.Contains("limit") || m.Contains("quota")) return "too large or over a limit";
        if (m.Contains("unsupported") || m.Contains("not supported") || m.Contains("invalid file") || m.Contains("format")) return "unsupported file";
        if (m.Contains("mathpix")) return "PDF reader";
        if (m.Contains("cancel")) return "cancelled";
        if (m.Contains("parse") || m.Contains("syntax") || m.Contains("unexpected")) return "could not be read";
        return "other";
    }
}
