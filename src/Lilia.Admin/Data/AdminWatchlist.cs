using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>Who said an account looks fine, when, and at what score (a higher score since brings it back).</summary>
public sealed record WatchReview(string AdminEmail, DateTime At, int Score);

/// <summary>An account on the watchlist: its reasons and score, with the Users list's columns.</summary>
/// <param name="NewSinceReview">Reviewed, but its score went up since: shown again for review.</param>
public sealed record WatchRow(string UserId, string Email, string? Name, DateTime CreatedAt, bool Test, int Score, IReadOnlyList<WatchReason> Reasons,
    int Documents, DateTime? LastActive, WatchReview? Review, bool NewSinceReview)
{
    public bool Reviewed => Review is not null && !NewSinceReview;
}

/// <summary>To review (not reviewed, or a higher score since), reviewed, or every flagged account.</summary>
public enum WatchView { ToReview, Reviewed, All }

/// <summary>
/// The watchlist (1 Dec 2026, the owner: "a separate tab for hacking email and similar weird offensive naming. Although
/// real hackers won't do this I still think we should do something"). A review queue, never an automatic action: each
/// account gets reasons from its address and name (<see cref="WatchlistRules"/>) and from what Lilia already records of
/// its behaviour (bursts of errors, refusals for too many requests, the connector's daily allowance used up fast, a
/// compile asking for the server's files, an import refused as an archive or for its size, several new accounts in one
/// browser tab). An operator's "Looks fine" is written to admin_actions (<see cref="ReviewAction"/>) and hides the account
/// until its score goes up. Never an IP address, a document's text or title, or an import's or compile's raw error.
/// </summary>
public sealed class AdminWatchlist(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock, IConfiguration? configuration = null)
{
    public const string ReviewAction = "watchlist_ok";

    public const string ErrorBurst = "behaviour.errors";
    public const string Blocked = "behaviour.blocked";
    public const string ConnectorCap = "behaviour.connector_cap";
    public const string CompileFileAccess = "behaviour.compile_file";
    public const string ImportRefused = "behaviour.import_refused";
    public const string SharedSession = "behaviour.shared_tab";

    private readonly TestAccountRule _rule = new(configuration);
    private readonly WatchlistRules _rules = new(configuration);
    private WatchlistSettings S => _rules.Settings;

    /// <summary>The flagged accounts (score above 0), newest first; real accounts unless <paramref name="includeTest"/>.</summary>
    public async Task<IReadOnlyList<WatchRow>> ListAsync(WatchView view = WatchView.ToReview, bool includeTest = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var users = includeTest ? db.Users.AsNoTracking() : db.Users.AsNoTracking().Where(_rule.Real(db));
        var rows = await ScoreAsync(db, users, null, ct);
        return rows.Where(r => view switch
            {
                WatchView.ToReview => !r.Reviewed,
                WatchView.Reviewed => r.Reviewed,
                _ => true,
            })
            .OrderByDescending(r => r.CreatedAt).ToList();
    }

    /// <summary>One account's watchlist row, or null when nothing flags it (the account page's card).</summary>
    public async Task<WatchRow?> ForUserAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return (await ScoreAsync(db, db.Users.AsNoTracking().Where(u => u.Id == userId), userId, ct)).FirstOrDefault();
    }

    /// <summary>"Looks fine": recorded in admin_actions with the operator and the score it had, which hides the account.</summary>
    public async Task<ActionResult> LooksFineAsync(string admin, string userId, string? note = null, CancellationToken ct = default)
    {
        var row = await ForUserAsync(userId, ct);
        if (row is null) return new(false, "This account is not on the watchlist.");
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        db.AdminActions.Add(new AdminAction
        {
            Id = Guid.NewGuid(), AdminEmail = admin, Action = ReviewAction, TargetUserId = userId,
            Reason = string.IsNullOrWhiteSpace(note) ? "Looks fine (watchlist review)" : note.Trim(),
            Details = JsonSerializer.SerializeToDocument(new { score = row.Score, reasons = row.Reasons.Select(r => r.Code).ToArray() }),
            CreatedAt = now,
        });
        await db.SaveChangesAsync(ct);
        return new(true, "Marked as looking fine: hidden from the list until its score goes up.");
    }

    private async Task<IReadOnlyList<WatchRow>> ScoreAsync(LiliaDbContext db, IQueryable<User> users, string? onlyUser, CancellationToken ct)
    {
        var people = await users.Select(u => new
        {
            u.Id, u.Email, u.Name, u.CreatedAt,
            Mark = db.AccountMarks.Where(m => m.UserId == u.Id).Select(m => m.Kind).FirstOrDefault(),
        }).ToListAsync(ct);
        if (people.Count == 0) return [];

        var behaviour = await BehaviourAsync(db, onlyUser, people.ToDictionary(p => p.Id, p => p.CreatedAt), ct);
        var flagged = new List<(string Id, string Email, string? Name, DateTime CreatedAt, bool Test, List<WatchReason> Reasons)>();
        foreach (var p in people)
        {
            var reasons = _rules.ForName(p.Email, p.Name).ToList();
            if (behaviour.TryGetValue(p.Id, out var more)) reasons.AddRange(more);
            if (reasons.Count == 0) continue;
            flagged.Add((p.Id, p.Email, p.Name, p.CreatedAt, _rule.IsTest(p.Email, p.Id, p.Mark), reasons));
        }
        if (flagged.Count == 0) return [];

        var ids = flagged.Select(f => f.Id).ToArray();
        var reviews = await LatestReviewsAsync(db, ids, ct);
        var extra = (await new AdminQueries(factory, clock, configuration).RowsForAsync(db, ids, ct)).ToDictionary(r => r.Id);
        return flagged.Select(f =>
        {
            var score = f.Reasons.Sum(r => r.Weight);
            reviews.TryGetValue(f.Id, out var review);
            extra.TryGetValue(f.Id, out var row);
            return new WatchRow(f.Id, f.Email, f.Name, f.CreatedAt, f.Test, score, f.Reasons.OrderByDescending(r => r.Weight).ToList(),
                row?.Documents ?? 0, row?.LastActive, review, review is not null && score > review.Score);
        }).ToList();
    }

    private static async Task<Dictionary<string, WatchReview>> LatestReviewsAsync(LiliaDbContext db, string[] ids, CancellationToken ct)
    {
        var rows = await db.AdminActions.AsNoTracking()
            .Where(a => a.Action == ReviewAction && a.TargetUserId != null && ids.Contains(a.TargetUserId))
            .Select(a => new { a.TargetUserId, a.AdminEmail, a.CreatedAt, a.Details }).ToListAsync(ct);
        return rows.GroupBy(a => a.TargetUserId!).ToDictionary(g => g.Key, g =>
        {
            var last = g.MaxBy(a => a.CreatedAt)!;
            var score = last.Details is { } d && d.RootElement.ValueKind == JsonValueKind.Object
                && d.RootElement.TryGetProperty("score", out var s) && s.ValueKind == JsonValueKind.Number ? s.GetInt32() : 0;
            return new WatchReview(last.AdminEmail, last.CreatedAt, score);
        });
    }

    // ── Behaviour ────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// The behaviour reasons, per account, from the last <see cref="WatchlistSettings.LookbackDays"/> days of steps,
    /// operations, Ask Lilia requests, compile events and import jobs. <paramref name="onlyUser"/> narrows every read
    /// to one account (the account page), except the shared-tab check, which needs the others in the tab.
    /// </summary>
    internal async Task<Dictionary<string, List<WatchReason>>> BehaviourAsync(LiliaDbContext db, string? onlyUser,
        IReadOnlyDictionary<string, DateTime> createdAt, CancellationToken ct)
    {
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-Math.Max(1, S.LookbackDays));
        var result = new Dictionary<string, List<WatchReason>>(StringComparer.Ordinal);
        void Add(string userId, WatchReason r)
        {
            if (r.Weight <= 0) return;
            if (!result.TryGetValue(userId, out var list)) result[userId] = list = [];
            list.Add(r);
        }

        var steps = db.UserSteps.AsNoTracking().Where(s => s.At >= since);
        if (onlyUser is not null) steps = steps.Where(s => s.UserId == onlyUser);

        // Errors: the error steps (a request answered 4xx or 5xx, 401 left out by the API) and the connector's tool calls
        // that failed (a call the daily allowance refuses among them).
        var errors = await steps.Where(s => s.Kind == "error" || (s.Kind == "connector.call" && s.Detail != null && s.Detail.EndsWith(": error")))
            .Select(s => new { s.UserId, s.At, s.Status }).ToListAsync(ct);
        foreach (var g in errors.GroupBy(e => e.UserId))
        {
            var burst = MaxInWindow(g.Select(e => e.At), TimeSpan.FromMinutes(S.ErrorBurstMinutes));
            if (burst >= S.ErrorBurstCount)
                Add(g.Key, new WatchReason(ErrorBurst, $"{burst} errors in {S.ErrorBurstMinutes} minutes", S.ErrorBurstWeight));
        }

        // Refused for too many requests: a 429 answered, or an Ask Lilia request refused by its rate limit.
        var asks = db.AiRequests.AsNoTracking().Where(r => r.CreatedAt >= since && r.Status == "rate_limited");
        if (onlyUser is not null) asks = asks.Where(r => r.UserId == onlyUser);
        var limited = errors.Where(e => e.Status == 429).Select(e => e.UserId)
            .Concat(await asks.Select(r => r.UserId).ToListAsync(ct));
        foreach (var g in limited.GroupBy(u => u))
            Add(g.Key, new WatchReason(Blocked, g.Count() == 1 ? "Refused once for too many requests" : $"Refused {g.Count()} times for too many requests",
                S.BlockedWeight));

        await ConnectorCapAsync(db, onlyUser, since, Add, ct);

        // Compiles that asked for the server's files or commands: the error's token only, never its raw text.
        var compiles = db.LaTeXCompilationEvents.AsNoTracking()
            .Where(e => e.OccurredAt >= since && !e.Success && e.UserId != null && (e.ErrorToken != null || e.ErrorCategory != null));
        if (onlyUser is not null) compiles = compiles.Where(e => e.UserId == onlyUser);
        foreach (var g in (await compiles.Select(e => new { e.UserId, e.ErrorToken, e.ErrorCategory }).ToListAsync(ct)).GroupBy(e => e.UserId!))
        {
            var hits = g.Select(e => CompileAccess(e.ErrorToken, e.ErrorCategory, _rules.Lists.CompileFileAccess)).OfType<(string Text, string Token)>().ToList();
            if (hits.Count == 0) continue;
            var worst = hits.OrderBy(h => Array.IndexOf<string>([RunCommand, WriteFile, ReadFile, HideCommands], h.Text)).First();
            Add(g.Key, new WatchReason(CompileFileAccess, hits.Count == 1 ? worst.Text : $"{worst.Text} ({hits.Count} times)", S.CompileFileAccessWeight,
                string.Join(", ", hits.Select(h => h.Token).Distinct().Take(5))));
        }

        // Imports refused as an archive or for their size: matched on the job's error, which is never shown.
        var jobs = db.Jobs.AsNoTracking().Where(j => j.CreatedAt >= since && j.JobType.ToUpper().StartsWith("IMPORT")
            && j.Status.ToUpper() == "FAILED" && j.ErrorMessage != null);
        if (onlyUser is not null) jobs = jobs.Where(j => j.UserId == onlyUser);
        foreach (var g in (await jobs.Select(j => new { j.UserId, j.ErrorMessage }).ToListAsync(ct)).GroupBy(j => j.UserId))
        {
            var n = g.Count(j => ImportWasRefused(j.ErrorMessage, _rules.Lists.ImportRefused));
            if (n > 0)
                Add(g.Key, new WatchReason(ImportRefused, n == 1 ? "Import refused: archive or size" : $"{n} imports refused: archive or size", S.ImportRefusedWeight));
        }

        // Several new accounts in one browser tab (the web app's own session id; never an IP address).
        var tabs = db.UserSteps.AsNoTracking().Where(s => s.At >= since && s.SessionId != null && s.Source == "web");
        if (onlyUser is not null)
        {
            var mine = db.UserSteps.Where(s => s.UserId == onlyUser && s.At >= since && s.SessionId != null && s.Source == "web").Select(s => s.SessionId);
            tabs = tabs.Where(s => mine.Contains(s.SessionId));
        }
        var pairs = await tabs.Select(s => new { s.SessionId, s.UserId }).Distinct().ToListAsync(ct);
        var otherIds = pairs.Select(p => p.UserId).Where(id => !createdAt.ContainsKey(id)).Distinct().ToArray();
        var created = new Dictionary<string, DateTime>(createdAt, StringComparer.Ordinal);
        if (otherIds.Length > 0)
            foreach (var u in await db.Users.AsNoTracking().Where(u => otherIds.Contains(u.Id)).Select(u => new { u.Id, u.CreatedAt }).ToListAsync(ct))
                created[u.Id] = u.CreatedAt;
        foreach (var (user, others) in SharedTabs(pairs.Select(p => (p.SessionId!, p.UserId)), created, TimeSpan.FromMinutes(S.SharedSessionMinutes)))
            if (onlyUser is null || user == onlyUser)
                Add(user, new WatchReason(SharedSession,
                    others == 1 ? "Same browser tab as another new account" : $"Same browser tab as {others} other new accounts", S.SharedSessionWeight));
        return result;
    }

    /// <summary>The day's connector allowance used up within <see cref="WatchlistSettings.ConnectorCapMinutes"/> of its first action.</summary>
    private async Task ConnectorCapAsync(LiliaDbContext db, string? onlyUser, DateTime since, Action<string, WatchReason> add, CancellationToken ct)
    {
        var ops = db.Operations.AsNoTracking().Where(o => o.Source == "connector" && o.Kind != "help" && o.CreatedAt >= since);
        if (onlyUser is not null) ops = ops.Where(o => o.UserId == onlyUser);
        var list = await ops.Select(o => new { o.UserId, o.CreatedAt }).ToListAsync(ct);
        if (list.Count == 0) return;
        var ids = list.Select(o => o.UserId).Distinct().ToArray();
        // The plan as the API finds it (AdminConnector): the latest active one, else Free; staff have no limit.
        var free = AdminConnector.ReadCap(await db.Plans.AsNoTracking().Where(p => p.Slug == "free").Select(p => p.Caps).FirstOrDefaultAsync(ct));
        var plans = (await db.UserPlans.AsNoTracking().Where(p => ids.Contains(p.UserId) && p.Status == "active")
                .Select(p => new { p.UserId, p.StartedAt, p.Plan!.Caps }).ToListAsync(ct))
            .GroupBy(p => p.UserId).ToDictionary(g => g.Key, g => AdminConnector.ReadCap(g.MaxBy(p => p.StartedAt)!.Caps));
        foreach (var g in list.GroupBy(o => o.UserId))
        {
            if (_rule.StaffIds.Contains(g.Key)) continue;
            var cap = plans.TryGetValue(g.Key, out var c) ? c : free;
            if (cap is not { } n || n <= 0) continue;
            if (FastestCap(g.Select(o => o.CreatedAt), n) is { } took && took <= TimeSpan.FromMinutes(S.ConnectorCapMinutes))
                add(g.Key, new WatchReason(ConnectorCap, $"Used the day's {n} connector actions in {Fmt.Span(took)}", S.ConnectorCapWeight));
        }
    }

    // ── The pieces, without the database (tested on their own) ────────────────────────────────────────────────────────

    /// <summary>The most moments that fall in any window of this length.</summary>
    internal static int MaxInWindow(IEnumerable<DateTime> times, TimeSpan window)
    {
        var t = times.OrderBy(x => x).ToArray();
        var best = 0;
        for (int i = 0, j = 0; j < t.Length; j++)
        {
            while (t[j] - t[i] > window) i++;
            best = Math.Max(best, j - i + 1);
        }
        return best;
    }

    /// <summary>
    /// The quickest a UTC day's allowance was used up: from the day's first action to its <paramref name="cap"/>-th.
    /// Null when no day reached the cap.
    /// </summary>
    internal static TimeSpan? FastestCap(IEnumerable<DateTime> actions, int cap)
    {
        TimeSpan? best = null;
        foreach (var day in actions.GroupBy(a => a.Date))
        {
            var t = day.OrderBy(a => a).ToArray();
            if (t.Length < cap) continue;
            var took = t[cap - 1] - t[0];
            if (best is null || took < best) best = took;
        }
        return best;
    }

    internal const string RunCommand = "Compile tried to run a command";
    internal const string WriteFile = "Compile tried to write a file";
    internal const string ReadFile = "Compile tried to read a file";
    internal const string HideCommands = "Compile tried to hide commands";

    // The server's own paths, as the TeX guard knows them (TexSourceGuard.HostPath), without /tmp: Lilia's own compile
    // folders live there and could show in an honest "file not found".
    private static readonly Regex HostPath = new(
        @"(?<![A-Za-z0-9_])(/(?:etc|proc|sys|root|home|var|usr|opt|app|dev|run|mnt|srv|boot|bin|sbin|lib|lib64|media)(?:/|\b)|~/|\.\./|[A-Za-z]:\\|file:)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly string[] Shell = ["\\write18", "\\directlua", "\\ShellEscape"];
    private static readonly string[] Writes = ["\\write", "\\openout", "\\immediate"];
    // Building command names out of pieces: how a scan of the source is walked around (TexSourceGuard's own warning).
    private static readonly string[] Tricks = ["\\catcode", "\\csname", "\\scantokens"];

    /// <summary>What a failed compile's token says it tried, or null: a file or shell command, or one of the server's paths.</summary>
    internal static (string Text, string Token)? CompileAccess(string? token, string? category, IReadOnlyList<string> commands)
    {
        var t = (token ?? "").Trim();
        if (t.Length > 0)
        {
            foreach (var c in commands)
            {
                if (!IsCommand(t, c)) continue;
                var text = Shell.Any(s => IsCommand(t, s)) || t.Contains("write18", StringComparison.Ordinal) ? RunCommand
                    : Writes.Any(w => IsCommand(t, w)) ? WriteFile
                    : Tricks.Any(w => IsCommand(t, w)) ? HideCommands : ReadFile;
                return (text, Cut(t));
            }
            if (HostPath.IsMatch(t)) return (ReadFile, Cut(t));
        }
        // The TeX guard's refusal, if it is ever recorded with a category of its own.
        if ((category ?? "").Contains("unsafe", StringComparison.OrdinalIgnoreCase)) return (ReadFile, category!);
        return null;
    }

    /// <summary>The token is the command itself, or starts with it and then not a letter (\input{…}, not \inputenc).</summary>
    private static bool IsCommand(string token, string command) =>
        token.StartsWith(command, StringComparison.Ordinal)
        && (token.Length == command.Length || !char.IsLetter(token[command.Length]) && token[command.Length] != '@');

    private static string Cut(string s) => s.Length > 60 ? s[..60] + "…" : s;

    internal static bool ImportWasRefused(string? error, IReadOnlyList<string> phrases) =>
        !string.IsNullOrEmpty(error) && phrases.Any(p => error.Contains(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// For each account, how many other accounts used the same browser tab and were created within
    /// <paramref name="window"/> of it. Accounts alone in their tabs are left out.
    /// </summary>
    internal static Dictionary<string, int> SharedTabs(IEnumerable<(string Session, string User)> pairs, IReadOnlyDictionary<string, DateTime> createdAt,
        TimeSpan window)
    {
        var others = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var tab in pairs.GroupBy(p => p.Session))
        {
            var users = tab.Select(p => p.User).Distinct().Where(createdAt.ContainsKey).ToList();
            if (users.Count < 2) continue;
            foreach (var a in users)
                foreach (var b in users)
                    if (a != b && (createdAt[a] - createdAt[b]).Duration() <= window)
                    {
                        if (!others.TryGetValue(a, out var set)) others[a] = set = new(StringComparer.Ordinal);
                        set.Add(b);
                    }
        }
        return others.ToDictionary(kv => kv.Key, kv => kv.Value.Count, StringComparer.Ordinal);
    }
}
