using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

public sealed record DayCount(DateOnly Day, int Count);

/// <summary>
/// The Overview's numbers. Since 29 Nov 2026 each says what it counts: the account numbers (<c>Users</c>, the new
/// ones, the sign-ups by day, the active authors) are real accounts only, with the test accounts beside them
/// (<c>TestUsers</c>, see <see cref="TestAccounts"/>); "new" is given both ways it was being read, over the last
/// 24 hours and since midnight UTC; documents are the live ones (not in the Trash, not the playground) with the
/// Trash apart, and blocks are those documents' blocks; import jobs keep failed and stuck apart.
/// </summary>
public sealed record Overview(
    int Users, int NewUsers24h, int NewUsers7d, IReadOnlyList<DayCount> SignupsByDay,
    int ActiveAuthors7d, int DocumentsCreated7d,
    int AskRequests7d, long AskTokens7d, int AskFailed7d,
    int Compiles7d, int CompilesFailed7d, int ImportErrors7d,
    int JobsFailed7d, int JobsStuck, int FeedbackNew,
    int TestUsers = 0, int NewUsersToday = 0,
    int LiveDocuments = 0, int TrashedDocuments = 0, long LiveBlocks = 0,
    int ImportJobsFailed7d = 0, int ImportJobsStuck = 0,
    AiSpend? AiSpend = null, int CompilesFailedReal7d = 0, KeySpend? KeySpend = null);

/// <summary>
/// This month's AI spend from Lilia's own ledger, in dollars, against the caps the API applies
/// (<c>AI:MonthlyBudgetUsd</c>, <c>AI:FreeMonthlyBudgetUsd</c>; 0 = none), 4 Nov 2026. Grok Bot's daily
/// check compares it with the Anthropic Console: a gap is spend outside Lilia's records.
/// </summary>
public sealed record AiSpend(decimal MonthUsd, decimal FreeUsd, decimal CapUsd, decimal FreeCapUsd);

public sealed record UserRow(string Id, string Email, string? Name, DateTime CreatedAt, int Documents, DateTime? LastActive, string? Plan, bool DeletionRequested, bool Suspended = false, bool TwoStep = false,
    bool Test = false, string? Mark = null, int ConnectorToday = 0, int Connector30d = 0);

/// <summary>No title: titles can be sensitive and stay hidden unless the author grants it (17 Oct).</summary>
public sealed record DocumentRow(Guid Id, DateTime CreatedAt, DateTime UpdatedAt, bool Deleted, int Blocks);
public sealed record LedgerRow(DateTime At, int Delta, string Reason, string? Note);
/// <summary>An Ask Lilia credit pack (bought, or a gift like the 30 Nov 2026 win-back): what it gave, what's used, until when.</summary>
public sealed record PackRow(DateTime At, int Credits, int Used, DateTime ExpiresAt, bool Gift, long? AmountPaid, string? Currency);
public sealed record AuditRow(DateTime At, string Action, string EntityType, string? EntityId);
public sealed record CompileFailure(DateTime At, Guid? DocumentId, string? Category, string? Token);

public sealed record UserDetail(
    UserRow User, int? TermsVersion, DateTime? TermsAcceptedAt, IReadOnlyList<DocumentRow> Documents,
    int AskRequests30d, long AskTokens30d, IReadOnlyList<LedgerRow> Ledger,
    IReadOnlyList<AuditRow> Audit, IReadOnlyList<CompileFailure> RecentCompileFailures, IReadOnlyList<PackRow>? Packs = null);

public sealed record ErrorGroup(string Kind, string Detail, int Count, DateTime LastSeen, string? Example);
public sealed record FailedJob(DateTime At, string Type, string Status, string? Error, string UserId);
public sealed record Errors(IReadOnlyList<ErrorGroup> Compiles, IReadOnlyList<ErrorGroup> Imports, IReadOnlyList<FailedJob> Jobs);

public sealed record FeedbackRow(Guid Id, DateTime At, string Type, string Status, string Message, string? Page, string? UserId, string? DocumentId);

/// <summary>
/// What the admin console reads. Never a document's content or a block's text: titles, dates and
/// counts only (the Privacy Policy promises that the operator doesn't read documents).
/// </summary>
public sealed class AdminQueries(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock, IConfiguration? configuration = null)
{
    /// <summary>A credit's worth, as the API prices them (<c>AiArchitectPricing.UsdPerCredit</c>).</summary>
    private const decimal UsdPerCredit = 0.006m;

    public static readonly string[] FeedbackStatuses = ["new", "acknowledged", "in-progress", "resolved", "dismissed"];

    /// <summary>A job still "processing" after this long is stuck.</summary>
    public static readonly TimeSpan StuckAfter = TimeSpan.FromMinutes(30);

    private readonly TestAccountRule _rule = new(configuration);

    /// <summary>How long ago a step or an app action still counts as "online now".</summary>
    public static readonly TimeSpan OnlineWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// "Online now", approximate (4 Dec 2026, Oussama: "a users online would be nice … if easy"): accounts with a recorded
    /// step (sign-in, page visit, edit, export, app call…) or a connector action in the last <see cref="OnlineWindow"/>.
    /// Someone only reading a document records nothing, so this counts fewer people than are really there; an exact
    /// count needs the editor to report presence, which is a separate change. Real and test accounts apart.
    /// </summary>
    public async Task<(int Real, int Test)> OnlineNowAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = clock.GetUtcNow().UtcDateTime - OnlineWindow;
        var fromSteps = await db.UserSteps.AsNoTracking().Where(s => s.At >= since).Select(s => s.UserId).Distinct().ToListAsync(ct);
        var fromOps = await db.Operations.AsNoTracking().Where(o => o.CreatedAt >= since && o.UserId != null).Select(o => o.UserId!).Distinct().ToListAsync(ct);
        var ids = fromSteps.Concat(fromOps).Where(id => !string.IsNullOrEmpty(id)).Distinct().ToList();
        if (ids.Count == 0) return (0, 0);
        var testIds = await _rule.TestIdsAsync(db, ct);
        var test = ids.Count(testIds.Contains);
        return (ids.Count - test, test);
    }

    public async Task<Overview> OverviewAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var d1 = now.AddDays(-1); var d7 = now.AddDays(-7); var d14 = now.Date.AddDays(-13);

        // Real accounts only (29 Nov 2026): the test accounts are counted beside them, not in them.
        var real = db.Users.AsNoTracking().Where(_rule.Real(db));
        var testIds = await _rule.TestIdsAsync(db, ct);
        var signups = await real.Where(u => u.CreatedAt >= d14)
            .GroupBy(u => u.CreatedAt.Date).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var byDay = Enumerable.Range(0, 14).Select(i => d14.AddDays(i))
            .Select(day => new DayCount(DateOnly.FromDateTime(day), signups.FirstOrDefault(s => s.Key == day)?.Count ?? 0))
            .ToList();

        var ask = db.AiRequests.AsNoTracking().Where(r => r.CreatedAt >= d7);
        var compiles = db.LaTeXCompilationEvents.AsNoTracking().Where(e => e.OccurredAt >= d7);
        var stuckBefore = now - StuckAfter;
        var importJobs = db.Jobs.AsNoTracking().Where(j => j.JobType.ToUpper().StartsWith("IMPORT"));
        // Live = not in the Trash (the model's own filter on Documents) and not the playground.
        var live = db.Documents.AsNoTracking().Where(d => !d.IsPlayground);

        return new Overview(
            Users: await real.CountAsync(ct),
            NewUsers24h: await real.CountAsync(u => u.CreatedAt >= d1, ct),
            NewUsers7d: await real.CountAsync(u => u.CreatedAt >= d7, ct),
            SignupsByDay: byDay,
            ActiveAuthors7d: (await db.Documents.AsNoTracking().Where(d => d.UpdatedAt >= d7 && d.DeletedAt == null)
                .Select(d => d.OwnerId).Distinct().ToListAsync(ct)).Count(id => !testIds.Contains(id)),
            DocumentsCreated7d: await db.Documents.CountAsync(d => d.CreatedAt >= d7 && !d.IsPlayground, ct),
            AskRequests7d: await ask.CountAsync(ct),
            AskTokens7d: await ask.SumAsync(r => (long)r.PromptTokens + r.CompletionTokens, ct),
            // ck_ai_request_status: pending, success, error, rate_limited, redacted_refused.
            AskFailed7d: await ask.CountAsync(r => r.Status == "error" || r.Status == "rate_limited", ct),
            Compiles7d: await compiles.CountAsync(ct),
            CompilesFailed7d: await compiles.CountAsync(e => !e.Success, ct),
            // 1 Dec 2026: the tile said "Compiles 40 · 3 failed" in warning colour, and read as 40 errors; the 3 were the
            // owner's own tests. Real accounts' failures are counted apart, and only they turn the tile to a warning.
            CompilesFailedReal7d: (await compiles.Where(e => !e.Success).Select(e => e.UserId).ToListAsync(ct))
                .Count(id => id is not null && !testIds.Contains(id)),
            ImportErrors7d: await db.ImportTelemetryEvents.CountAsync(e => e.CreatedAt >= d7 && e.Severity == "error", ct),
            JobsFailed7d: await db.Jobs.CountAsync(j => j.CreatedAt >= d7 && j.Status.ToLower() == "failed", ct),
            JobsStuck: await db.Jobs.CountAsync(j => (j.Status.ToLower() == "pending" || j.Status.ToLower() == "processing") && j.UpdatedAt < stuckBefore, ct),
            FeedbackNew: await db.Feedback.CountAsync(f => f.Status == "new", ct),
            TestUsers: testIds.Count,
            NewUsersToday: await real.CountAsync(u => u.CreatedAt >= now.Date, ct),
            LiveDocuments: await live.CountAsync(ct),
            TrashedDocuments: await db.Documents.IgnoreQueryFilters().CountAsync(d => d.DeletedAt != null && !d.IsPlayground, ct),
            LiveBlocks: await db.Blocks.LongCountAsync(b => live.Any(d => d.Id == b.DocumentId), ct),
            ImportJobsFailed7d: await importJobs.CountAsync(j => j.CreatedAt >= d7 && j.Status.ToLower() == "failed", ct),
            ImportJobsStuck: await importJobs.CountAsync(j => j.Status.ToLower() == "processing" && j.UpdatedAt < stuckBefore, ct),
            AiSpend: await AiSpendAsync(db, now, ct),
            // Our Anthropic key, every path, 30 days (1 Dec 2026).
            KeySpend: await new AdminSpend(factory, clock, configuration).LastDaysAsync(30, ct: ct));
    }

    /// <summary>
    /// The month's spend as the API's cap counts it: every "spend" row since the 1st, and the free
    /// share without accounts on an active paid plan or the staff accounts (which the cap exempts).
    /// </summary>
    private async Task<AiSpend> AiSpendAsync(LiliaDbContext db, DateTime now, CancellationToken ct)
    {
        var monthStart = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var spends = db.AiCreditLedger.AsNoTracking().Where(l => l.Reason == "spend" && l.CreatedAt >= monthStart);
        var paid = db.UserPlans.Where(p => p.Status == "active" && p.Plan!.Slug != "free").Select(p => p.UserId);
        var staff = _rule.StaffIds.ToArray();
        var all = -(await spends.SumAsync(l => (int?)l.Delta, ct) ?? 0);
        var free = -(await spends.Where(l => !paid.Contains(l.UserId) && !staff.Contains(l.UserId)).SumAsync(l => (int?)l.Delta, ct) ?? 0);
        return new AiSpend(all * UsdPerCredit, free * UsdPerCredit,
            configuration?.GetValue("AI:MonthlyBudgetUsd", 0m) ?? 0m, configuration?.GetValue("AI:FreeMonthlyBudgetUsd", 0m) ?? 0m);
    }

    /// <summary>
    /// Accounts, newest first; <paramref name="q"/> matches a part of the email, the name or the id (29 Nov 2026: the
    /// id only matched typed in full, so <c>bc48a1e9</c> didn't find <c>user-live-bc48a1e9-…</c>);
    /// <paramref name="filter"/> keeps real accounts, test accounts or both (<see cref="TestAccounts"/>).
    /// </summary>
    public async Task<IReadOnlyList<UserRow>> UsersAsync(string? q, AccountFilter filter = AccountFilter.Real, int take = 50, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var users = _rule.Apply(db.Users.AsNoTracking(), db, filter);
        if (!string.IsNullOrWhiteSpace(q))
        {
            // What was typed, taken literally: a "_" or "%" in it is not a wildcard.
            var like = $"%{q.Trim().Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
            users = users.Where(u => EF.Functions.ILike(u.Email, like) || (u.Name != null && EF.Functions.ILike(u.Name, like)) || EF.Functions.ILike(u.Id, like));
        }
        return await Rows(db, users.OrderByDescending(u => u.CreatedAt).Take(take), ct);
    }

    /// <summary>How many accounts are real and how many test, for the Users list's filter.</summary>
    public async Task<(int Real, int Test)> AccountCountsAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var test = await db.Users.CountAsync(_rule.Test(db), ct);
        return (await db.Users.CountAsync(ct) - test, test);
    }

    public async Task<UserDetail?> UserAsync(string id, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var row = (await Rows(db, db.Users.AsNoTracking().Where(u => u.Id == id), ct)).FirstOrDefault();
        if (row is null) return null;
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-30);
        var ask = db.AiRequests.AsNoTracking().Where(r => r.UserId == id && r.CreatedAt >= since);
        var terms = await db.Users.Where(u => u.Id == id).Select(u => new { u.LegalAcceptedVersion, u.LegalAcceptedAt }).FirstAsync(ct);
        return new UserDetail(
            row, terms.LegalAcceptedVersion, terms.LegalAcceptedAt,
            await db.Documents.IgnoreQueryFilters().AsNoTracking().Where(d => d.OwnerId == id).OrderByDescending(d => d.UpdatedAt).Take(100)
                .Select(d => new DocumentRow(d.Id, d.CreatedAt, d.UpdatedAt, d.DeletedAt != null, db.Blocks.Count(b => b.DocumentId == d.Id))).ToListAsync(ct),
            await ask.CountAsync(ct),
            await ask.SumAsync(r => (long)r.PromptTokens + r.CompletionTokens, ct),
            await db.AiCreditLedger.AsNoTracking().Where(l => l.UserId == id).OrderByDescending(l => l.CreatedAt).Take(20)
                .Select(l => new LedgerRow(l.CreatedAt, l.Delta, l.Reason, l.Note)).ToListAsync(ct),
            await db.AuditLogs.AsNoTracking().Where(a => a.UserId == id).OrderByDescending(a => a.CreatedAt).Take(30)
                .Select(a => new AuditRow(a.CreatedAt, a.Action, a.EntityType, a.EntityId)).ToListAsync(ct),
            await db.LaTeXCompilationEvents.AsNoTracking().Where(e => e.UserId == id && !e.Success).OrderByDescending(e => e.OccurredAt).Take(10)
                .Select(e => new CompileFailure(e.OccurredAt, e.DocumentId, e.ErrorCategory, e.ErrorToken)).ToListAsync(ct),
            // Packs (30 Nov 2026): the Credits section read only the monthly allowance's ledger, so a bought or gifted
            // pack looked like "No credit movements".
            await db.AskCreditPacks.AsNoTracking().Where(p => p.UserId == id).OrderByDescending(p => p.CreatedAt).Take(20)
                .Select(p => new PackRow(p.CreatedAt, p.Credits, p.Used, p.ExpiresAt, p.StripeSessionId.StartsWith("gift:"), p.AmountPaid, p.Currency))
                .ToListAsync(ct));
    }

    /// <summary>The last week's failures, grouped: compiles by category and token, imports by kind, failed jobs.</summary>
    public async Task<Errors> ErrorsAsync(int days = 7, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var since = clock.GetUtcNow().UtcDateTime.AddDays(-days);
        var compiles = await db.LaTeXCompilationEvents.AsNoTracking().Where(e => e.OccurredAt >= since && !e.Success)
            .GroupBy(e => new { e.ErrorCategory, e.ErrorToken })
            .Select(g => new { g.Key.ErrorCategory, g.Key.ErrorToken, Count = g.Count(), Last = g.Max(e => e.OccurredAt), Doc = g.Max(e => e.DocumentId.ToString()) })
            .OrderByDescending(g => g.Count).Take(25).ToListAsync(ct);
        var imports = await db.ImportTelemetryEvents.AsNoTracking().Where(e => e.CreatedAt >= since && e.Severity == "error")
            .GroupBy(e => new { e.EventKind, e.TokenOrEnv })
            .Select(g => new { g.Key.EventKind, g.Key.TokenOrEnv, Count = g.Count(), Last = g.Max(e => e.CreatedAt), Doc = g.Max(e => e.DocumentId.ToString()) })
            .OrderByDescending(g => g.Count).Take(25).ToListAsync(ct);
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.CreatedAt >= since && j.Status.ToLower() == "failed")
            .OrderByDescending(j => j.CreatedAt).Take(25)
            .Select(j => new FailedJob(j.CreatedAt, j.JobType, j.Status, j.ErrorMessage, j.UserId)).ToListAsync(ct);
        return new Errors(
            compiles.Select(g => new ErrorGroup(g.ErrorCategory ?? "unknown", g.ErrorToken ?? "", g.Count, g.Last, g.Doc)).ToList(),
            imports.Select(g => new ErrorGroup(g.EventKind, g.TokenOrEnv ?? "", g.Count, g.Last, g.Doc)).ToList(),
            jobs);
    }

    public async Task<IReadOnlyList<FeedbackRow>> FeedbackAsync(string? status, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var q = db.Feedback.AsNoTracking();
        if (!string.IsNullOrEmpty(status)) q = q.Where(f => f.Status == status);
        return await q.OrderByDescending(f => f.CreatedAt).Take(100)
            .Select(f => new FeedbackRow(f.Id, f.CreatedAt, f.Type, f.Status, f.Message, f.Page, f.UserId, f.DocumentId)).ToListAsync(ct);
    }

    /// <summary>Triage. Returns false for an unknown id or status; recorded in admin_actions with the operator.</summary>
    public async Task<bool> SetFeedbackStatusAsync(Guid id, string status, string? admin = null, CancellationToken ct = default)
    {
        if (!FeedbackStatuses.Contains(status)) return false;
        await using var db = await factory.CreateDbContextAsync(ct);
        // Tracked on purpose: the console's contexts are no-tracking (read-only by default), and
        // without it this change was never saved.
        var f = await db.Feedback.AsTracking().FirstOrDefaultAsync(x => x.Id == id, ct);
        if (f is null) return false;
        var before = f.Status;
        f.Status = status;
        f.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        if (admin is not null)
            db.AdminActions.Add(new Lilia.Core.Entities.AdminAction
            {
                Id = Guid.NewGuid(), AdminEmail = admin, Action = "feedback_status", TargetUserId = f.UserId, Reason = "triage",
                Details = System.Text.Json.JsonSerializer.SerializeToDocument(new { feedback = id, from = before, to = status }),
                CreatedAt = clock.GetUtcNow().UtcDateTime,
            });
        await db.SaveChangesAsync(ct);
        return true;
    }

    /// <summary>The Users list's rows for these accounts (the watchlist's documents and last activity, 1 Dec 2026).</summary>
    internal Task<IReadOnlyList<UserRow>> RowsForAsync(LiliaDbContext db, string[] ids, CancellationToken ct = default) =>
        Rows(db, db.Users.AsNoTracking().Where(u => ids.Contains(u.Id)), ct);

    private async Task<IReadOnlyList<UserRow>> Rows(LiliaDbContext db, IQueryable<Lilia.Core.Entities.User> users, CancellationToken ct)
    {
        // Connector actions (1 Dec 2026): today since midnight UTC, when the allowance renews, and the last 30 days; help
        // calls left out, as the allowance leaves them out (AdminConnector).
        var now = clock.GetUtcNow().UtcDateTime;
        var (midnight, d30) = (now.Date, now.AddDays(-30));
        var connector = db.Operations.Where(o => o.Source == "connector" && o.Kind != "help");
        var list = await users.Select(u => new
        {
            u.Id, u.Email, u.Name, u.CreatedAt, Deletion = u.DeletionRequestedAt != null, Suspended = u.Banned && u.BanReason == "suspended", u.TwoStepEnabled,
            Documents = db.Documents.Count(d => d.OwnerId == u.Id && d.DeletedAt == null),
            // Last active (30 Nov 2026): the latest of a document change, a step (sign-ins, visits, app calls) and an
            // operation (the connector's actions since 11 Nov). Documents alone left people who only signed in or used
            // an app at "–".
            LastDocument = db.Documents.Where(d => d.OwnerId == u.Id).Max(d => (DateTime?)d.UpdatedAt),
            LastStep = db.UserSteps.Where(s => s.UserId == u.Id).Max(s => (DateTime?)s.At),
            LastOperation = db.Operations.Where(o => o.UserId == u.Id).Max(o => (DateTime?)o.CreatedAt),
            Plan = db.UserPlans.Where(p => p.UserId == u.Id && p.Status == "active")
                .Join(db.Plans, p => p.PlanId, pl => pl.Id, (p, pl) => pl.Slug).FirstOrDefault(),
            Mark = db.AccountMarks.Where(m => m.UserId == u.Id).Select(m => m.Kind).FirstOrDefault(),
            ConnectorToday = connector.Count(o => o.UserId == u.Id && o.CreatedAt >= midnight),
            Connector30d = connector.Count(o => o.UserId == u.Id && o.CreatedAt >= d30),
        }).ToListAsync(ct);
        return list.Select(u => new UserRow(u.Id, u.Email, u.Name, u.CreatedAt, u.Documents, Latest(u.LastDocument, u.LastStep, u.LastOperation), u.Plan, u.Deletion, u.Suspended, u.TwoStepEnabled,
            Test: _rule.IsTest(u.Email, u.Id, u.Mark), Mark: u.Mark, ConnectorToday: u.ConnectorToday, Connector30d: u.Connector30d)).ToList();
    }

    internal static DateTime? Latest(params DateTime?[] times) => times.Where(t => t.HasValue).Max();
}
