using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>One line of a person's story: "18:04 Claude: get_outline — ok, 120 ms"; <paramref name="Title"/> is a tooltip.</summary>
public sealed record StoryLine(DateTime At, string Text, bool Bad, int Count = 1, DateTime? Until = null, string? Title = null);

/// <summary>A visit (a session): its lines, the app it came through, and the silence before it when it was an hour or more.</summary>
public sealed record StorySession(string? SessionId, string Source, DateTime Start, DateTime End, IReadOnlyList<StoryLine> Lines, string? GapBefore,
    string? App = null);

public sealed record StoryDay(DateOnly Day, IReadOnlyList<StorySession> Sessions);

/// <summary>A day older than the raw steps: what the summary kept.</summary>
public sealed record SummaryDay(DateOnly Day, IReadOnlyList<KindCount> Kinds);
public sealed record KindCount(string Kind, int Count, int Errors);

/// <summary>A getting-started card: when it was reached, and how long after sign-up (1 Dec 2026: every offset from sign-up).</summary>
/// <param name="Missing">What the card says when not reached, when "not yet" would mislead ("Connected Claude, no tool call yet").</param>
public sealed record FunnelBadge(string Label, DateTime? At, string? After, string? Missing = null);

/// <param name="ConnectorPath">For a person who came through an app: "Came from Glama → Connected Claude (first time) → Claude
/// loaded 36 tools → no tool call yet" (1 Dec 2026); null otherwise.</param>
public sealed record UserStory(string UserId, string Email, bool Test, DateTime CreatedAt, IReadOnlyList<FunnelBadge> Funnel,
    IReadOnlyList<StoryDay> Days, IReadOnlyList<SummaryDay> Older, string? ConnectorPath = null);

public sealed record StageCount(string Stage, int Reached, int StoppedHere);
/// <summary>An account in the cross-user view: its furthest stage (name and index), and whether it used an app (the connector).</summary>
/// <param name="LastStep">The newest step or operation, whichever is later; <paramref name="LastWhat"/> says what it was ("Claude: read").</param>
public sealed record JourneyRow(string UserId, string Email, DateTime CreatedAt, string Furthest, DateTime? LastStep, bool Test, int Stage = 0, bool UsedApp = false,
    string? LastWhat = null);
public sealed record Journeys(int Days, AccountFilter Filter, int Accounts, IReadOnlyList<StageCount> Stages, IReadOnlyList<JourneyRow> Rows, int UsedApp = 0);

/// <summary>One listing's connector sign-ups at each stage (1 Dec 2026).</summary>
public sealed record SourceRow(string Ref, string Name, int Accounts, int Connected, int ToolsListed, int ToolCall, int Document);

/// <summary>Connector sign-ups: connected → tools listed → first tool call → first document, overall and per listing.</summary>
public sealed record ConnectorFunnel(int Days, AccountFilter Filter, int Accounts, IReadOnlyList<StageCount> Stages, IReadOnlyList<SourceRow> BySource);

/// <summary>The week's (or month's) compiles: how many failed, of how many.</summary>
public sealed record CompileTotals(int Failed, int Total);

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

    /// <summary>
    /// The cross-user view's stages, in order: an account's furthest is the last one it reached. Using an app (the
    /// connector) is a side path, counted apart, not a stage after exporting (1 Dec 2026, launch-bot #305).
    /// </summary>
    public static readonly string[] Stages =
        ["Signed up", "Confirmed the address", "Created a document", "Edited", "Exported or compiled"];

    /// <summary>When the API began recording steps (30 Nov 2026, 19:34 Paris): what reads only steps fills from then.</summary>
    public static readonly DateTime StepsSince = new(2026, 11, 30, 18, 34, 0, DateTimeKind.Utc);

    /// <summary>Connector tools that change a document's content: Edited (1 Dec 2026). Comments and reads don't.</summary>
    public static readonly HashSet<string> WriteTools =
    [
        "add_block", "add_section", "edit_block", "remove_block", "reorder_blocks", "set_title", "set_document_settings", "set_venue",
        "add_figure_image", "restore_version", "add_reference", "paste_content", "rewrite_document", "apply_lml",
    ];

    /// <summary>Connector tools that export or compile: Exported or compiled.</summary>
    public static readonly HashSet<string> ExportTools = ["export_document", "check_document"];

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
        var firstOp = await db.Operations.AsNoTracking().Where(o => o.UserId == userId && o.Source == "connector")
            .OrderBy(o => o.CreatedAt).Select(o => new { o.CreatedAt, o.Kind }).FirstOrDefaultAsync(ct);
        return new UserStory(user.Id, user.Email, _rule.IsTest(user.Email, user.Id, user.Mark), user.CreatedAt, funnel, days, older,
            ConnectorPath(steps, firstOp?.CreatedAt, firstOp?.Kind));
    }

    /// <summary>
    /// The app path in one line, for a person who came through an app (1 Dec 2026, the owner: "master this process now"):
    /// where they came from, the connection, the tool list, and the first tool call or that none came.
    /// </summary>
    internal static string? ConnectorPath(IReadOnlyList<UserStep> steps, DateTime? firstOperationAt = null, string? firstOperationKind = null)
    {
        var connected = steps.FirstOrDefault(s => s.Kind == "connector.connected");
        var entry = steps.FirstOrDefault(s => s.Kind == "entry" && (s.Route ?? "").StartsWith("/oauth/authorize", StringComparison.Ordinal));
        if (connected is null && entry is null) return null;
        var parts = new List<string>();
        var reference = StoryText.RefOf(connected?.Detail) ?? StoryText.RefOf(entry?.Detail);
        if (reference is not null) parts.Add($"Came from {StoryText.RefName(reference)}");
        else if (entry is not null) parts.Add("Came to the sign-in page for apps");
        var app = StoryText.Named(StoryText.AppName(connected?.Detail ?? ""));
        var who = app == "an app" ? "The app" : app;
        if (connected is not null) parts.Add($"Connected {app} (first time)");
        if (steps.FirstOrDefault(s => s.Kind == "connector.tools_listed") is { } listed && StoryText.ListedOf(listed.Detail) is { } l)
            parts.Add($"{who} loaded {l.Count} tools");
        var call = steps.FirstOrDefault(s => s.Kind == "connector.call");
        var from = connected?.At ?? entry?.At;
        if (call is not null)
        {
            var tool = (call.Detail ?? "").Split(':')[0];
            parts.Add(from is { } f && call.At >= f ? $"first tool call {Fmt.Span(call.At - f)} later: {tool}" : $"first tool call: {tool}");
        }
        else if (firstOperationAt is { } opAt)
            parts.Add($"first tool call {Fmt.When(opAt)} ({firstOperationKind}, from the operations log)");
        else parts.Add("no tool call yet");
        return string.Join(" → ", parts);
    }

    internal sealed record CompileItem(DateTime At, string EventType, bool Success, string? Category, string? Token, int DurationMs, bool? FixedLater);

    private sealed record Item(DateTime At, string? Session, string Source, string Text, bool Bad, string Kind = "", string? Title = null);

    /// <summary>
    /// Steps and compiles into days (Paris) and sessions: a compile joins the session it happened in, else a session of
    /// its own; repeated lines in a row become one with a count; an hour or more of silence before a session is said.
    /// </summary>
    internal static IReadOnlyList<StoryDay> Build(IReadOnlyList<UserStep> steps, IReadOnlyList<CompileItem> compiles)
    {
        // The app each connector visit came through ("Claude"), from its first step that names it.
        var apps = steps.Where(s => s.SessionId is not null && s.Source == "connector"
                && s.Kind is "session.start" or "connector.connected" && !string.IsNullOrWhiteSpace(s.Detail))
            .GroupBy(s => s.SessionId!).ToDictionary(g => g.Key, g => StoryText.AppName(g.First().Detail));
        // A visit whose app connected for the first time says it once: "Connected Claude (first time)" stands for both
        // the visit's start and the connection (1 Dec 2026, launch-bot #305: two near-identical lines).
        var connected = steps.Where(s => s.Kind == "connector.connected" && s.SessionId is not null).Select(s => s.SessionId!).ToHashSet();
        var items = steps
            .Where(s => !(s.Kind == "session.start" && s.Source == "connector" && s.SessionId is not null && connected.Contains(s.SessionId)))
            .Select(s =>
            {
                var app = s.SessionId is not null && apps.TryGetValue(s.SessionId, out var a) ? a : null;
                var (text, bad) = StoryText.Describe(s.Kind, s.Source, s.Route, s.Status, s.DurationMs, s.Detail, app);
                return new Item(s.At, s.SessionId, s.Source, text, bad, s.Kind, StoryText.Tooltip(s.Kind, s.Detail));
            }).ToList();

        // The prompt list joins the tool list's line of the same visit: "Claude loaded 36 tools and 3 prompts" (1 Dec 2026).
        foreach (var prompts in items.Where(i => i.Kind == "connector.prompts_listed" && i.Session is not null).ToList())
        {
            var tools = items.FindIndex(i => i.Kind == "connector.tools_listed" && i.Session == prompts.Session);
            if (tools < 0) continue;
            var count = StoryText.ListedOf(steps.First(s => s.Kind == "connector.prompts_listed" && s.SessionId == prompts.Session).Detail)?.Count;
            if (count is null) continue;
            var t = items[tools];
            var cut = t.Text.IndexOf(" tools", StringComparison.Ordinal);
            items[tools] = t with { Text = cut > 0 ? $"{t.Text[..(cut + 6)]} and {count} prompts{t.Text[(cut + 6)..]}" : t.Text };
            items.Remove(prompts);
        }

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
            var app = s.Id is not null && apps.TryGetValue(s.Id, out var named) ? named : null;
            built.Add((Fmt.ParisDay(start), new StorySession(s.Id, s.Source, start, end, Merge(s.Items), gap, app)));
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
            lines.Add(new StoryLine(i.At, i.Text, i.Bad, Title: i.Title));
        }
        return lines;
    }

    /// <summary>
    /// Account created → email address confirmed → first document created → first tool call through an app, each with the
    /// time after sign-up (1 Dec 2026: the time after the card before read as a riddle when the order differed).
    /// </summary>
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

        // An app connected without a tool call yet: the card says so (connecting is not a tool call).
        var connectedApp = steps.FirstOrDefault(s => s.Kind == "connector.connected" || (s.Kind == "session.start" && s.Source == "connector"));
        var noCallYet = connectedApp is null ? null
            : $"Connected {StoryText.Named(StoryText.AppName(connectedApp.Detail))}, no tool call yet";

        var badges = new List<FunnelBadge> { new("Account created", signedUp, null) };
        foreach (var (label, at, missing) in new[]
                 {
                     ("Email address confirmed", confirmed, (string?)null), ("First document created", firstDoc, null),
                     ("First tool call through an app", firstConnector, noCallYet),
                 })
            badges.Add(new FunnelBadge(label, at, at is { } a && signedUp is { } s0
                ? a >= s0 ? $"{Fmt.Span(a - s0)} after sign-up" : $"{Fmt.Span(s0 - a)} before sign-up"
                : null, missing));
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
        // The operations log (since 11 Nov 2026) says what the connector and the downloads did before the steps began:
        // a connector edit is "edit.small" or "document.write", a check "check", every export "export.*" (any source).
        var operations = (await db.Operations.AsNoTracking().Where(o => ids.Contains(o.UserId))
            .GroupBy(o => new { o.UserId, o.Kind, o.Source })
            .Select(g => new { g.Key.UserId, g.Key.Kind, g.Key.Source, Last = g.Max(o => o.CreatedAt) }).ToListAsync(ct)).ToLookup(o => o.UserId);
        // The app each person used, by name, when a step says it ("Claude"): for the last operation's label.
        var appNames = (await db.UserSteps.AsNoTracking()
                .Where(s => ids.Contains(s.UserId) && s.Source == "connector" && (s.Kind == "connector.connected" || s.Kind == "session.start") && s.Detail != null)
                .Select(s => new { s.UserId, s.Detail }).Distinct().ToListAsync(ct))
            .Select(a => (a.UserId, Name: StoryText.AppName(a.Detail)))
            .Where(a => a.Name is { Length: > 0 } and not "app")
            .GroupBy(a => a.UserId).ToDictionary(g => g.Key, g => g.First().Name);
        // The connector's tool calls (steps): which tools each person called with success.
        var tools = (await db.UserSteps.AsNoTracking().Where(s => ids.Contains(s.UserId) && s.Kind == "connector.call" && s.Detail != null)
            .Select(s => new { s.UserId, s.Detail }).Distinct().ToListAsync(ct))
            .Where(t => t.Detail!.EndsWith(": ok", StringComparison.Ordinal))
            .ToLookup(t => t.UserId, t => t.Detail![..t.Detail!.IndexOf(':')]);

        var rows = new List<JourneyRow>();
        var reached = new int[Stages.Length];
        var stopped = new int[Stages.Length];
        var usedApp = 0;
        foreach (var u in users)
        {
            var kinds = has[u.Id].Select(k => k.Kind).ToHashSet();
            var ops = operations[u.Id].ToList();
            var called = tools[u.Id].ToHashSet();
            var at = new[]
            {
                true,
                confirmed.Contains(u.Id) || kinds.Contains("email.confirmed"),
                withDocs.Contains(u.Id) || kinds.Contains("document.create"),
                kinds.Contains("editor.edit") || called.Overlaps(WriteTools) || ops.Any(o => o.Kind is "edit.small" or "document.write"),
                exported.Contains(u.Id) || kinds.Contains("export") || kinds.Contains("compile") || called.Overlaps(ExportTools)
                    || ops.Any(o => o.Kind == "check" || o.Kind.StartsWith("export.")),
            };
            var app = kinds.Contains("connector.call") || kinds.Contains("connector.connected") || ops.Any(o => o.Source == "connector");
            if (app) usedApp++;
            var furthest = 0;
            for (var i = 0; i < at.Length; i++)
                if (at[i]) { reached[i]++; furthest = i; }
            stopped[furthest]++;
            // Last step: the newest step, or the newest operation when it is later (the log goes back to 11 Nov).
            var appName = appNames.GetValueOrDefault(u.Id);
            var lastStep = has[u.Id].MaxBy(k => k.Last);
            var lastOp = ops.MaxBy(o => o.Last);
            DateTime? lastAt = null;
            string? lastWhat = null;
            if (lastStep is not null) { lastAt = lastStep.Last; lastWhat = StoryText.Short(lastStep.Kind, appName); }
            if (lastOp is not null && (lastAt is null || lastOp.Last > lastAt))
            {
                lastAt = lastOp.Last;
                lastWhat = $"{(lastOp.Source == "connector" ? appName ?? "App" : "Web")}: {lastOp.Kind}";
            }
            rows.Add(new JourneyRow(u.Id, u.Email, u.CreatedAt, Stages[furthest], lastAt,
                _rule.IsTest(u.Email, u.Id, u.Mark), furthest, app, lastWhat));
        }
        // Furthest first, then newest (1 Dec 2026, launch-bot #305: sort by stage).
        return new Journeys(days, filter, users.Count,
            Stages.Select((s, i) => new StageCount(s, reached[i], stopped[i])).ToList(),
            rows.OrderByDescending(r => r.Stage).ThenByDescending(r => r.CreatedAt).ToList(), usedApp);
    }

    // ── Connector sign-ups ──────────────────────────────────────────────────────────────────────────────────────────

    public static readonly string[] ConnectorStages = ["Connected", "Tools listed", "First tool call", "First document"];

    /// <summary>
    /// The accounts created in the last <paramref name="days"/> days that came through an app (1 Dec 2026): an entry at
    /// the apps' sign-in page (<c>/oauth/authorize</c>), a <c>connector.connected</c> step, or an app action in the
    /// operations log (accounts from before the steps). Per stage and per listing ref (the connector URL's <c>?ref=</c>).
    /// </summary>
    public async Task<ConnectorFunnel> ConnectorFunnelAsync(int days = 7, AccountFilter filter = AccountFilter.Real, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-days);
        var users = await _rule.Apply(db.Users.AsNoTracking(), db, filter).Where(u => u.CreatedAt >= since)
            .Select(u => u.Id).Take(5000).ToListAsync(ct);
        string[] kinds = ["entry", "connector.connected", "connector.tools_listed", "connector.call"];
        var steps = (await db.UserSteps.AsNoTracking().Where(s => users.Contains(s.UserId) && kinds.Contains(s.Kind))
            .Select(s => new { s.UserId, s.Kind, s.Route, s.Detail, s.At }).ToListAsync(ct)).ToLookup(s => s.UserId);
        var appOps = (await db.Operations.AsNoTracking().Where(o => users.Contains(o.UserId) && o.Source == "connector")
            .Select(o => o.UserId).Distinct().ToListAsync(ct)).ToHashSet();
        var withDocs = (await db.Documents.IgnoreQueryFilters().AsNoTracking().Where(d => users.Contains(d.OwnerId) && !d.IsPlayground)
            .Select(d => d.OwnerId).Distinct().ToListAsync(ct)).ToHashSet();

        var reached = new int[ConnectorStages.Length];
        var stopped = new int[ConnectorStages.Length];
        var bySource = new Dictionary<string, int[]>();
        var accounts = 0;
        foreach (var id in users)
        {
            var mine = steps[id].OrderBy(s => s.At).ToList();
            var entry = mine.FirstOrDefault(s => s.Kind == "entry" && (s.Route ?? "").StartsWith("/oauth/authorize", StringComparison.Ordinal));
            var connected = mine.FirstOrDefault(s => s.Kind == "connector.connected");
            var called = mine.Any(s => s.Kind == "connector.call") || appOps.Contains(id);
            if (entry is null && connected is null && !called) continue;
            accounts++;
            var at = new[] { connected is not null || called, mine.Any(s => s.Kind == "connector.tools_listed"), called, withDocs.Contains(id) };
            var furthest = -1;
            for (var i = 0; i < at.Length; i++)
                if (at[i]) { reached[i]++; furthest = i; }
            if (furthest >= 0) stopped[furthest]++;
            var reference = StoryText.RefOf(connected?.Detail) ?? StoryText.RefOf(entry?.Detail) ?? "not-tracked";
            if (!bySource.TryGetValue(reference, out var row)) bySource[reference] = row = new int[5];
            row[0]++;
            for (var i = 0; i < at.Length; i++) if (at[i]) row[i + 1]++;
        }
        return new ConnectorFunnel(days, filter, accounts,
            ConnectorStages.Select((s, i) => new StageCount(s, reached[i], stopped[i])).ToList(),
            bySource.OrderByDescending(kv => kv.Value[0])
                .Select(kv => new SourceRow(kv.Key, kv.Key == "not-tracked" ? "not tracked (before 1 Dec 2026)" : StoryText.RefName(kv.Key),
                    kv.Value[0], kv.Value[1], kv.Value[2], kv.Value[3], kv.Value[4]))
                .ToList());
    }

    // ── Failed compiles and imports ─────────────────────────────────────────────────────────────────────────────────

    /// <summary>How many compiles (checks) failed in the last days, of how many: every account, as the Overview counts.</summary>
    public async Task<CompileTotals> CompileTotalsAsync(int days = 7, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-days);
        var window = db.LaTeXCompilationEvents.AsNoTracking().Where(e => e.OccurredAt >= since);
        return new CompileTotals(await window.CountAsync(e => !e.Success, ct), await window.CountAsync(ct));
    }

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
    /// <param name="app">The app a connector visit came through ("Claude"), when known.</param>
    public static (string Text, bool Bad) Describe(string kind, string source, string? route, int? status, int? ms, string? detail, string? app = null)
    {
        var time = ms is { } t ? $", {Fmt.Number(t)} ms" : "";
        var d = string.IsNullOrWhiteSpace(detail) ? "" : detail;
        return kind switch
        {
            "account.created" => ("Signed up", false),
            "session.start" => (source == "connector" ? $"Started a visit through {Named(AppName(d))}" : $"Opened Lilia{Paren(d)}", false),
            "email.confirmed" => ($"Confirmed the email address{Paren(d)}", false),
            "entry" => ($"Came from {EntryPlace(route)}{Paren(d)}", false),
            "document.create" => ("Created a document", false),
            "document.open" => ("Opened a document", false),
            "editor.edit" => ("Edited a document", false),
            "import" => ($"Imported{Paren(d)}{time}", false),
            "export" => ($"Exported {(d.Length > 0 ? d : "a document")}{time}", false),
            "compile" => ($"Compiled{Paren(d)}{time}", false),
            "ask" => ($"Asked Lilia{Paren(d)}{time}", false),
            // The step is the first call seen from this app for this person: the app's registration id goes in the tooltip.
            "connector.connected" => ($"Connected {Named(AppName(d))} (first time){(RefOf(d) is { } r ? $", came from {RefName(r)}" : "")}", false),
            "connector.tools_listed" => (Listed(d, "tools", app), false),
            "connector.prompts_listed" => (Listed(d, "prompts", app), false),
            "connector.call" => ConnectorCall(d, ms, app),
            "connector.prompt" => ($"{(app is { Length: > 0 } and not "app" ? app : "An app")}: opened the prompt \u201c{PromptTitle(d.Split(": ")[0])}\u201d{(d.EndsWith(": error") ? " — error" : "")}", d.EndsWith(": error")),
            "error" => (ErrorText(status, route, d, ms), true),
            _ => ($"{kind}{Paren(d)}", false),
        };
    }

    private static (string, bool) ConnectorCall(string detail, int? ms, string? app)
    {
        // "get_outline: ok" → "Claude: get_outline — ok, 120 ms" (the app's name when the visit says it).
        var parts = detail.Split(": ", 2);
        var tool = parts[0].Length > 0 ? parts[0] : "a tool";
        var outcome = parts.Length > 1 ? parts[1] : "ok";
        var who = app is { Length: > 0 } and not "app" ? app : "Tool call through an app";
        return ($"{who}: {tool} — {outcome}{(ms is { } t ? $", {Fmt.Number(t)} ms" : "")}", outcome != "ok");
    }

    /// <summary>The app's name from a step's detail: "Claude" from "Claude (a808971e2c4c)".</summary>
    public static string AppName(string? detail)
    {
        var d = (detail ?? "").Trim();
        var paren = d.IndexOf(" (", StringComparison.Ordinal);
        return paren > 0 ? d[..paren] : d;
    }

    /// <summary>Lilia's connector prompts by their titles (Mcp/LiliaMcpPrompts.cs); an unknown name as it is.</summary>
    public static string PromptTitle(string name) => name switch
    {
        "get_started" => "Get started",
        "write_paper" => "Write a paper",
        "format_for_venue" => "Format for a venue",
        "fix_compile" => "Fix what doesn't compile",
        "add_references" => "Add references",
        "export_files" => "Export",
        "import_and_tidy" => "Import a file",
        _ => name,
    };

    public static string Named(string app) => app is { Length: > 0 } and not "app" ? app : "an app";

    /// <summary>An HTTP status in short words (1 Dec 2026, launch-bot #305).</summary>
    public static string? StatusWords(int? status) => status switch
    {
        400 => "bad request",
        403 => "refused",
        404 => "not found",
        405 => "method not allowed",
        409 => "conflict",
        413 => "too large",
        429 => "too many requests",
        500 => "server error",
        502 => "bad gateway",
        503 => "unavailable",
        _ => null,
    };

    /// <summary>
    /// "Error 405 (method not allowed) on an app call", "Error 500 (server error) on /api/documents/{id}/compile": never
    /// "(no route)" or a step code.
    /// </summary>
    private static string ErrorText(int? status, string? route, string detail, int? ms)
    {
        var words = StatusWords(status) is { } w ? $" ({w})" : "";
        var where = route is { Length: > 0 } and not "(no route)" ? route
            : detail == "connector.call" ? "an app call"
            : "a request";
        return $"Error {status?.ToString() ?? "?"}{words} on {where}{(ms is > 0 ? $", {Fmt.Number(ms.Value)} ms" : "")}";
    }

    /// <summary>A step in two or three words, for a list's "Last step" column.</summary>
    public static string Short(string kind, string? app = null) => kind switch
    {
        "account.created" => "Signed up",
        "session.start" => "Visit",
        "email.confirmed" => "Confirmed the email",
        "entry" => "Arrived",
        "document.create" => "Created a document",
        "document.open" => "Opened a document",
        "editor.edit" => "Edited",
        "import" => "Imported",
        "export" => "Exported",
        "compile" => "Compiled",
        "ask" => "Asked Lilia",
        "connector.call" => $"{app ?? "App"}: tool call",
        "connector.connected" => $"Connected {Named(app ?? "")}",
        "connector.tools_listed" => $"{app ?? "App"}: loaded the tools",
        "connector.prompts_listed" => $"{app ?? "App"}: loaded the prompts",
        "connector.prompt" => $"{app ?? "App"}: used a prompt",
        "error" => "Error",
        _ => kind,
    };

    /// <summary>A line's tooltip: the app's registration id for a connection ("Claude (a808971e2c4c); ref=glama"), nothing otherwise.</summary>
    public static string? Tooltip(string kind, string? detail)
    {
        if (kind != "connector.connected" || detail is null) return null;
        var open = detail.IndexOf(" (", StringComparison.Ordinal);
        var close = open < 0 ? -1 : detail.IndexOf(')', open);
        return open > 0 && close > open + 2 ? $"App registration …{detail[(open + 2)..close]}" : null;
    }

    /// <summary>The listing ref in a step's detail ("…; ref=glama"), or null when the detail has none (written before 1 Dec 2026).</summary>
    public static string? RefOf(string? detail)
    {
        if (detail is null) return null;
        var i = detail.IndexOf("ref=", StringComparison.Ordinal);
        if (i < 0) return null;
        var rest = detail[(i + 4)..];
        var end = rest.IndexOf(';');
        var r = (end < 0 ? rest : rest[..end]).Trim();
        return System.Text.RegularExpressions.Regex.IsMatch(r, "^[a-z0-9-]{1,32}$") ? r : null;
    }

    /// <summary>A listing ref in plain words: "glama" → "Glama"; an unknown ref shown as it is.</summary>
    public static string RefName(string? reference) => reference switch
    {
        null => "not tracked",
        "direct" => "a direct link (no ref)",
        "glama" => "Glama",
        "claude-dir" => "Claude's connector directory",
        "chatgpt" => "ChatGPT's app directory",
        "site" => "Lilia's site",
        _ => reference,
    };

    /// <summary>"client=ClaudeAI; tools=36; bytes=48211" → (ClaudeAI, 36, 48211); null when it isn't one.</summary>
    public static (string Client, int Count, int Bytes)? ListedOf(string? detail)
    {
        if (detail is null) return null;
        var fields = detail.Split("; ").Select(p => p.Split('=', 2)).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        var count = fields.FirstOrDefault(f => f.Key is "tools" or "prompts").Value;
        if (!int.TryParse(count, out var n)) return null;
        return (fields.GetValueOrDefault("client") ?? "unknown", n, int.TryParse(fields.GetValueOrDefault("bytes"), out var b) ? b : 0);
    }

    private static string Listed(string detail, string what, string? app)
    {
        var who = app is { Length: > 0 } and not "app" ? app : "The app";
        return ListedOf(detail) is { } l
            ? $"{who} loaded {l.Count} {what} (client {l.Client}, {Math.Max(1, (l.Bytes + 512) / 1024)} KB)"
            : $"{who} loaded the {what}";
    }

    /// <summary>A compile's kind in plain words (1 Dec 2026), else the raw value.</summary>
    public static string KindLabel(string? eventType) => eventType switch
    {
        "validate_document" => "Whole-document check",
        "validate_block" => "Block check",
        "validate" => "LaTeX check",
        "compile" => "Compile",
        "render_pdf" => "PDF compile",
        "render_png" or "render_svg" or "render_block" => "Preview render",
        null or "" => "—",
        _ => eventType,
    };

    /// <summary>A compile error's category in plain words, else the raw value.</summary>
    public static string CategoryLabel(string? category) => category switch
    {
        "undefined_control_sequence" => "Unknown command",
        "undefined_environment" => "Unknown environment",
        "missing_package" => "Missing package",
        "math_mode_error" => "Maths outside a maths block",
        "environment_mismatch" => "\\begin and \\end don't match",
        "missing_file" => "Missing file",
        "syntax_error" => "Syntax error",
        "bibliography_error" => "Bibliography problem",
        "timeout" => "Took too long",
        "unicode_character" => "Character LaTeX can't print",
        "already_defined" => "Defined twice",
        "fontspec" => "Font setup problem",
        "needs_xelatex" => "Needs XeLaTeX",
        "package_error" => "Package error",
        null or "" or "unknown" => "Unknown error",
        _ => category,
    };

    /// <summary>A compile event in plain words: ok, or failed with its category and token, fixed later or still failing.</summary>
    public static (string Text, bool Bad) Compile(string eventType, bool success, string? category, string? token, int ms, bool? fixedLater)
    {
        var what = KindLabel(eventType);
        if (success) return ($"{what} — ok, {Fmt.Number(ms)} ms", false);
        var why = string.Join(" ", new[] { CategoryLabel(category), token }.Where(s => !string.IsNullOrWhiteSpace(s)));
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

    /// <summary>
    /// The first page in plain words (1 Dec 2026, Grok: the Story read "Came from /oauth/authorize"). Pages not listed
    /// keep their path.
    /// </summary>
    internal static string EntryPlace(string? route)
    {
        if (string.IsNullOrWhiteSpace(route)) return "an unknown page";
        var path = route.Split('?')[0];
        var example = route.Contains("example=", StringComparison.Ordinal) ? route[(route.IndexOf("example=", StringComparison.Ordinal) + 8)..] : null;
        return path switch
        {
            "/oauth/authorize" => "an app's sign-in page (connecting Claude, ChatGPT or another app)",
            "/connect" => "the Connect page",
            "/new" when example is not null => $"a blog example ({example})",
            "/sign-up" => "the sign-up page",
            "/sign-in" => "the sign-in page",
            "/" => "the home page",
            _ when path.StartsWith("/help", StringComparison.Ordinal) => $"the help ({path})",
            _ => route,
        };
    }

    /// <summary>A file format in plain words: "Word" for docx.</summary>
    public static string FormatName(string? format) => (format ?? "").ToLowerInvariant() switch
    {
        "" => "unknown",
        "docx" or "doc" => "Word",
        "latex" or "tex" => "LaTeX",
        "pdf" => "PDF",
        "markdown" or "md" => "Markdown",
        "epub" => "EPUB",
        "overleaf" or "zip" => "Overleaf/zip",
        "html" => "HTML",
        "image" or "png" or "jpg" or "jpeg" => "Scanned image",
        _ => format!,
    };

    /// <summary>A failed import's error class with its format: "Other Word import problem" for docx's "other".</summary>
    public static string ImportErrorLabel(string? format, string errorClass) =>
        errorClass == "other" ? $"Other {FormatName(format)} import problem" : errorClass;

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
