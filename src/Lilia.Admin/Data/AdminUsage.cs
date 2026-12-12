using System.Globalization;
using System.Text.Json;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>
/// A metered allowance, as the Usage page names it: its key, its label, the plan cap that sets it, and where the used
/// count comes from and how close it is to what the API counts when it refuses.
/// </summary>
public sealed record UsageMeter(string Key, string Label, string Short, string CapKey, string Unit, string Source, bool Exact);

/// <summary>
/// One account's use of one allowance. <see cref="Allowance"/> null: no limit (staff, a plan at -1 or without the key
/// where the API reads none as no limit); 0: the plan has none of it (the API refuses the first). <see cref="Note"/>: a
/// short line under the numbers (today's connector actions, a carry-over).
/// </summary>
public sealed record UsageMeterUse(string Key, decimal Used, decimal? Allowance, string? Note = null)
{
    public bool NoLimit => Allowance is null;
    public bool NotOnPlan => Allowance == 0;

    /// <summary>Used as a % of the allowance (may pass 100: a turn that went over, documents made before limits); null without one.</summary>
    public double? Percent => Allowance is > 0 ? (double)(Used / Allowance.Value * 100m) : null;
}

/// <summary>One account on the Usage page: its plan, every meter, plain counts and its last real action. Ids and counts only.</summary>
public sealed record UsageAccount(
    string UserId, string Who, bool Test, bool Staff, string Plan, string PlanName, IReadOnlyList<UsageMeterUse> Meters,
    int Compiles, int Exports, int AskPack, int ConnectorPack, DateTime? LastReal, string? LastWhat, bool ActiveMonth, bool ActiveWeek,
    DateTime CreatedAt)
{
    /// <summary>The highest % used over the meters that have an allowance: the default sort.</summary>
    public double? TopPercent => Meters.Select(m => m.Percent).Where(p => p is not null).Max();

    public UsageMeterUse Meter(string key) => Meters.First(m => m.Key == key);
}

/// <summary>
/// A period's headline: accounts with real use, accounts that only signed up in it (no real use), accounts whose only
/// sign of life was their app loading the connector (<see cref="PulseKinds.LoadOnly"/>), and the others seen in it
/// (signed in, opened a document) without real use.
/// </summary>
public sealed record UsageWindow(string Name, DateTime From, int Active, int SignedUpOnly, int LoadedOnly, int VisitedOnly, int SignedUp);

/// <summary>
/// One allowance on one plan: of the plan's accounts active this month, how many used 0%, 1–24%, 25–49%, 50–74%, 75–99%
/// and 100% or more of it, the median and 90th-percentile % used, and the refusals recorded this month (null when this
/// allowance's refusals aren't recorded). <see cref="Accounts"/> counts those with an allowance; <see cref="NoLimit"/> and
/// <see cref="NotOnPlan"/> the others.
/// </summary>
public sealed record UsageBands(
    string Meter, string Plan, string PlanName, decimal? Allowance, int Accounts, IReadOnlyList<int> Bands, double? Median, double? P90,
    int NoLimit, int NotOnPlan, int? RefusedAccounts, int? Refusals);

public sealed record UsagePlan(string Slug, string Name);

public sealed record UsageView(
    DateTime Now, DateTime MonthStart, UsageWindow Month, UsageWindow Week, IReadOnlyList<UsageBands> Bands,
    IReadOnlyList<UsageAccount> Accounts, IReadOnlyList<UsagePlan> Plans, bool? MonthlyCredits, int TestAccounts, int RealAccounts);

/// <summary>
/// The Usage page (11 Dec 2026, the owner: "i need a page or credit used or a usage like claude's by percentage and points or
/// credits for each user… i still don't know how many actually use the software, and if allowance is too loose"). Three
/// answers: how many accounts really use Lilia (this calendar month and the last 7 days, UTC); for each metered allowance
/// and plan, how the active accounts spread over it (bands, median, 90th percentile, refusals); and each account's meters,
/// like Claude's usage screen, "used / allowance" with a bar.
///
/// <para>Real use is a saved version, a compile, an export, an import, an Ask Lilia request or a connector tool call. An app
/// loading the connector (its session start, the tool and prompt lists) is not (11 Dec 2026, <see cref="PulseKinds.LoadOnly"/>).
/// Each meter is counted as the API's own enforcement counts it (<c>EntitlementService</c>, <c>ConnectorAllowance</c>), from
/// the database; the connector's monthly credits and daily actions live only in Redis, so those two are rebuilt from the
/// durable records and say how close they are (<see cref="Meters"/>). Staff have no limits. One grouped query per table,
/// over the last 90 days at most. Ids and counts only: never a title or anything written; addresses masked.</para>
/// </summary>
public sealed class AdminUsage(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock, IConfiguration? configuration = null)
{
    public const string Ask = "ask", ConnectorMonth = "connector", ConnectorDay = "connector-day", Imports = "imports",
        Documents = "documents", WordExports = "word", PdfPages = "pdf";

    /// <summary>The bands, in order: 0%, 1–24%, 25–49%, 50–74%, 75–99%, 100% (the limit reached).</summary>
    public static readonly string[] BandNames = ["0%", "1–24%", "25–49%", "50–74%", "75–99%", "100%"];

    /// <summary>How far back the last real action is looked for.</summary>
    public const int LookBackDays = 90;

    /// <summary>Most accounts listed; the rest are counted in the bands and headline all the same.</summary>
    public const int MaxRows = 1000;

    /// <summary>Connector tools the daily allowance never counts (<c>ConnectorAllowance.Free</c>).</summary>
    private static readonly HashSet<string> FreeTools = new(StringComparer.Ordinal) { "search_help", "get_help", "whoami" };

    public static readonly IReadOnlyList<UsageMeter> Meters =
    [
        new(Ask, "Ask Lilia credits this month", "Ask Lilia", "aiCreditsPerMonth", "credits",
            "ai_credit_ledger: this month's spend rows, against aiCreditsPerMonth plus what the last 3 months carried over, as EntitlementService counts them. Bought packs are shown apart: they are used once the allowance is.", true),
        new(ConnectorMonth, "Connector credits this month", "Connector credits", "mcpCreditsPerMonth", "credits",
            "Estimated: the API counts these in Redis only. Rebuilt from operations (source connector) at the plan's prices: compiles and checks, exports by format, imports at one unit. Blocks written through the connector (equations, tables, figures) and an import's extra units aren't in that record, so this is a floor; PDF exports made free after the credits ran out count as paid.", false),
        new(ConnectorDay, "Connector actions, busiest day this month", "Connector / day", "mcpActionsPerDay", "actions",
            "Rebuilt from user_steps (connector.call, ok) per UTC day, without help and whoami, as the API counts them in Redis; the note gives today. Close, not exact: with monthly credits on, a text write costs no action but counts here, and a reply that says \"error\" counts here though the API gives it back.", false),
        new(Imports, "Imports this month", "Imports", "maxImportsPerMonth", "imports",
            "jobs: this month's IMPORT jobs that didn't fail or get cancelled, as EntitlementService counts them.", true),
        new(Documents, "Documents held", "Documents", "maxDocs", "documents",
            "documents: owned, not in the Trash, not playground, template, help or blog-example copies, as EntitlementService counts them.", true),
        new(WordExports, "Word exports this month", "Word exports", "wordExportsPerMonth", "exports",
            "operations: this month's exports in docx, as EntitlementService counts them.", true),
        new(PdfPages, "PDF and scan pages imported this month", "PDF pages", "pdfPagesPerMonth", "pages",
            "operations: this month's import.pdf pages, as EntitlementService counts them (the site's own monthly pages aside).", true),
    ];

    private readonly TestAccountRule _rule = new(configuration);
    private readonly IConfiguration? _configuration = configuration;

    /// <summary>
    /// Whether the connector's monthly credits are switched on, as this console is told (<c>Connector:MonthlyCredits</c>, the
    /// API's setting); null when the console isn't told.
    /// </summary>
    public bool? MonthlyCredits => bool.TryParse(_configuration?["Connector:MonthlyCredits"], out var on) ? on : null;

    private sealed record PlanRow(Guid Id, string Slug, string Name, JsonDocument Caps, bool IsActive);
    private sealed record UserPlanRow(string UserId, Guid PlanId, string Status, DateTime StartedAt, DateTime? EndsAt, DateTime UpdatedAt);
    private sealed record Counted(int Month, int Week, DateTime Last);

    public async Task<UsageView> LoadAsync(bool includeTest = false, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var month = new DateTime(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var today = now.Date;
        // The last 7 days, today included, as whole UTC days.
        var week = today.AddDays(-6);
        var windowStart = week < month ? week : month;
        var lookBack = now.AddDays(-LookBackDays);
        var carryFrom = month.AddMonths(-AskLookBackMonths);

        var testIds = await _rule.TestIdsAsync(db, ct);
        var staff = _rule.StaffIds.ToHashSet(StringComparer.Ordinal);
        var users = await db.Users.AsNoTracking().Select(u => new { u.Id, u.Email, u.CreatedAt }).ToListAsync(ct);

        // ── Plans, as EntitlementService.GetActivePlanAsync finds them ─────────────────────────────────────────────
        var plans = await db.Plans.AsNoTracking().Select(p => new PlanRow(p.Id, p.Slug, p.DisplayName, p.Caps, p.IsActive)).ToListAsync(ct);
        var planById = plans.ToDictionary(p => p.Id);
        var free = plans.FirstOrDefault(p => p.Slug == "free" && p.IsActive);
        var beta = plans.FirstOrDefault(p => p.Slug == "beta" && p.IsActive);
        var userPlans = (await db.UserPlans.AsNoTracking()
                .Select(p => new UserPlanRow(p.UserId, p.PlanId, p.Status, p.StartedAt, p.EndsAt, p.UpdatedAt)).ToListAsync(ct))
            .ToLookup(p => p.UserId, StringComparer.Ordinal);

        PlanRow? PlanOf(string userId)
        {
            if (staff.Contains(userId) && beta is not null) return beta;
            var active = userPlans[userId].Where(p => p.Status == "active").OrderByDescending(p => p.StartedAt).FirstOrDefault();
            return active is not null && planById.TryGetValue(active.PlanId, out var plan) ? plan : free;
        }

        // ── Real use: one grouped pass per table over the last 90 days ───────────────────────────────────────────
        var versions = await db.DocumentVersions.AsNoTracking().Where(v => v.CreatedAt >= lookBack && v.CreatedBy != null)
            .GroupBy(v => v.CreatedBy!)
            .Select(g => new { g.Key, Month = g.Count(v => v.CreatedAt >= month), Week = g.Count(v => v.CreatedAt >= week), Last = g.Max(v => v.CreatedAt) })
            .ToDictionaryAsync(x => x.Key, x => new Counted(x.Month, x.Week, x.Last), ct);
        var compiles = await db.LaTeXCompilationEvents.AsNoTracking().Where(e => e.OccurredAt >= lookBack && e.UserId != null)
            .GroupBy(e => e.UserId!)
            .Select(g => new { g.Key, Month = g.Count(e => e.OccurredAt >= month), Week = g.Count(e => e.OccurredAt >= week), Last = g.Max(e => e.OccurredAt) })
            .ToDictionaryAsync(x => x.Key, x => new Counted(x.Month, x.Week, x.Last), ct);
        var asks = await db.AiRequests.AsNoTracking().Where(r => r.CreatedAt >= lookBack)
            .GroupBy(r => r.UserId)
            .Select(g => new { g.Key, Month = g.Count(r => r.CreatedAt >= month), Week = g.Count(r => r.CreatedAt >= week), Last = g.Max(r => r.CreatedAt) })
            .ToDictionaryAsync(x => x.Key, x => new Counted(x.Month, x.Week, x.Last), ct);
        // Imports: any attempt is real use; the meter counts the month's that didn't fail, as the API does.
        var importRows = await db.Jobs.AsNoTracking().Where(j => j.CreatedAt >= lookBack && j.JobType.ToUpper() == "IMPORT")
            .GroupBy(j => j.UserId)
            .Select(g => new
            {
                g.Key,
                Metered = g.Count(j => j.JobType == "IMPORT" && j.CreatedAt >= month && j.Status != JobStatus.Failed && j.Status != JobStatus.Cancelled),
                Month = g.Count(j => j.CreatedAt >= month), Week = g.Count(j => j.CreatedAt >= week), Last = g.Max(j => j.CreatedAt),
            })
            .ToListAsync(ct);
        var imports = importRows.ToDictionary(x => x.Key, x => new Counted(x.Month, x.Week, x.Last));
        var importsMetered = importRows.ToDictionary(x => x.Key, x => x.Metered);
        // Operations: exports (every source), connector actions, Word exports, PDF pages and the connector credit estimate.
        var ops = await db.Operations.AsNoTracking().Where(o => o.CreatedAt >= lookBack)
            .GroupBy(o => new { o.UserId, o.Kind, o.Format, o.Source })
            .Select(g => new
            {
                g.Key.UserId, g.Key.Kind, g.Key.Format, g.Key.Source,
                Month = g.Count(o => o.CreatedAt >= month), Week = g.Count(o => o.CreatedAt >= week), Last = g.Max(o => o.CreatedAt),
                UnitsMonth = g.Sum(o => o.CreatedAt >= month ? (o.Units ?? 0) : 0),
            })
            .ToListAsync(ct);
        static Dictionary<string, Counted> Fold<T>(IEnumerable<T> rows, Func<T, string> user, Func<T, int> m, Func<T, int> w, Func<T, DateTime> last) =>
            rows.GroupBy(user).ToDictionary(g => g.Key, g => new Counted(g.Sum(m), g.Sum(w), g.Max(last)));
        var exports = Fold(ops.Where(o => o.Kind.StartsWith("export.", StringComparison.Ordinal)), o => o.UserId, o => o.Month, o => o.Week, o => o.Last);
        var connectorOps = Fold(ops.Where(o => o.Source == "connector" && o.Kind != "help"), o => o.UserId, o => o.Month, o => o.Week, o => o.Last);

        // Steps since the start of the month or of the 7 days, whichever is first: connector calls, loads, visits, refusals.
        var steps = await db.UserSteps.AsNoTracking().Where(s => s.At >= windowStart)
            .GroupBy(s => new
            {
                s.UserId, s.Kind, s.Source, Day = s.At.Date,
                Status = s.Kind == "error" ? s.Status : null,
                Detail = s.Kind == "connector.call" || s.Kind == "error" ? s.Detail : null,
            })
            .Select(g => new { g.Key.UserId, g.Key.Kind, g.Key.Source, g.Key.Day, g.Key.Status, g.Key.Detail, N = g.Count(), Last = g.Max(s => s.At) })
            .ToListAsync(ct);
        var calls = steps.Where(s => s.Kind == "connector.call").ToList();
        var callsSeen = calls.GroupBy(s => s.UserId).ToDictionary(g => g.Key,
            g => new Counted(g.Where(s => s.Day >= month).Sum(s => s.N), g.Where(s => s.Day >= week).Sum(s => s.N), g.Max(s => s.Last)));

        (string What, IReadOnlyDictionary<string, Counted> By)[] real =
        [
            ("Saved a version", versions), ("Compiled", compiles), ("Exported", exports), ("Imported", imports),
            ("Asked Lilia", asks), ("Used the connector", connectorOps), ("Used the connector", callsSeen),
        ];
        bool ActiveIn(string id, Func<Counted, int> n) => real.Any(r => r.By.TryGetValue(id, out var c) && n(c) > 0);
        (DateTime At, string What)? LastReal(string id)
        {
            (DateTime At, string What)? last = null;
            foreach (var (what, by) in real)
                if (by.TryGetValue(id, out var c) && (last is null || c.Last > last.Value.At)) last = (c.Last, what);
            return last;
        }

        var shown = users.Where(u => includeTest || !testIds.Contains(u.Id)).ToList();
        var activeMonth = shown.Where(u => ActiveIn(u.Id, c => c.Month)).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
        var activeWeek = shown.Where(u => ActiveIn(u.Id, c => c.Week)).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);

        UsageWindow Window(string name, DateTime from, HashSet<string> active)
        {
            var inWindow = steps.Where(s => s.Day >= from).ToList();
            var signedUp = shown.Where(u => u.CreatedAt >= from).Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
            var loaded = inWindow.Where(s => PulseKinds.LoadOnly(s.Kind, s.Source)).Select(s => s.UserId).ToHashSet(StringComparer.Ordinal);
            var seen = inWindow.Select(s => s.UserId).ToHashSet(StringComparer.Ordinal);
            var ids = shown.Select(u => u.Id).ToHashSet(StringComparer.Ordinal);
            var signedOnly = signedUp.Count(id => !active.Contains(id));
            var loadedOnly = loaded.Count(id => ids.Contains(id) && !active.Contains(id) && !signedUp.Contains(id));
            var visited = seen.Count(id => ids.Contains(id) && !active.Contains(id) && !signedUp.Contains(id) && !loaded.Contains(id));
            return new UsageWindow(name, from, active.Count, signedOnly, loadedOnly, visited, signedUp.Count);
        }

        // ── The meters' counts ────────────────────────────────────────────────────────────────────────────────
        var ledger = await db.AiCreditLedger.AsNoTracking().Where(l => l.Reason == "spend" && l.CreatedAt >= carryFrom)
            .Select(l => new { l.UserId, l.CreatedAt, l.Delta }).ToListAsync(ct);
        var ledgerByUser = ledger.ToLookup(l => l.UserId, StringComparer.Ordinal);
        var askPacks = await db.AskCreditPacks.AsNoTracking().Where(p => p.ExpiresAt > now).GroupBy(p => p.UserId)
            .Select(g => new { g.Key, Left = g.Sum(p => p.Credits - p.Used) }).ToDictionaryAsync(x => x.Key, x => x.Left, ct);
        var connectorPacks = await db.OperationCredits.AsNoTracking().GroupBy(c => c.UserId)
            .Select(g => new { g.Key, Balance = g.Sum(c => c.Delta) }).ToDictionaryAsync(x => x.Key, x => x.Balance, ct);
        var documents = await db.Documents.AsNoTracking()
            .Where(d => !d.IsPlayground && !d.IsTemplate && !d.IsHelpContent && d.ExampleSlug == null)
            .GroupBy(d => d.OwnerId).Select(g => new { g.Key, N = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.N, ct);
        var opsMonth = ops.Where(o => o.Month > 0).ToLookup(o => o.UserId, StringComparer.Ordinal);
        // The daily guard's count: a call that ran, not a help or whoami, per UTC day this month.
        var dailyCalls = calls.Where(s => s.Day >= month && Ok(s.Detail) is { } tool && !FreeTools.Contains(tool))
            .GroupBy(s => s.UserId).ToDictionary(g => g.Key, g => g.GroupBy(s => s.Day).ToDictionary(d => d.Key, d => d.Sum(s => s.N)));
        // Refusals recorded this month: a 402 (or Ask Lilia's 403 lock) on a step of that kind.
        var refusals = steps.Where(s => s.Kind == "error" && s.Day >= month && RefusedMeter(s.Status, s.Detail) is not null)
            .Select(s => (s.UserId, Meter: RefusedMeter(s.Status, s.Detail)!, s.N)).ToList();

        var accounts = new List<UsageAccount>();
        foreach (var u in shown)
        {
            var isStaff = staff.Contains(u.Id);
            var plan = PlanOf(u.Id);
            var caps = plan?.Caps.RootElement ?? default;
            // No plan at all: the API fails open, as with staff.
            var unlimited = isStaff || plan is null;
            decimal? Cap(string key, int missing)
            {
                if (unlimited) return null;
                var n = ReadCap(caps, key, missing);
                return n < 0 ? null : n;
            }

            var spends = ledgerByUser[u.Id];
            var askUsed = spends.Where(l => l.CreatedAt >= month).Sum(l => -l.Delta);
            var askCap = Cap("aiCreditsPerMonth", 0);
            var carry = 0;
            if (askCap > 0)
            {
                carry = AskCarry((int)askCap.Value, month, u.CreatedAt, userPlans[u.Id].Select(p => (p.Status, p.StartedAt, p.EndsAt, p.UpdatedAt)).ToList(),
                    spends.Select(l => (l.CreatedAt, l.Delta)).ToList());
                askCap += carry;
            }

            var mine = opsMonth[u.Id].ToList();
            var connectorCap = Cap("mcpCreditsPerMonth", -1);
            var units = connectorCap is null ? 0 : ConnectorUnits(plan!.Slug, caps, mine.Where(o => o.Source == "connector")
                .Select(o => (o.Kind, o.Format, o.Month)));
            var days = dailyCalls.GetValueOrDefault(u.Id);
            var peak = days is null || days.Count == 0 ? 0 : days.Values.Max();
            var todayCalls = days?.GetValueOrDefault(today) ?? 0;
            var dayCap = Cap("mcpActionsPerDay", -1);
            var atCap = dayCap is > 0 && days is not null ? days.Values.Count(n => n >= dayCap) : 0;

            var meters = new List<UsageMeterUse>
            {
                new(Ask, askUsed, askCap, carry > 0 ? $"incl. {carry} carried over" : null),
                new(ConnectorMonth, units / (decimal)UnitsPerCredit, connectorCap),
                new(ConnectorDay, peak, dayCap, $"today {todayCalls}" + (atCap > 0 ? $", {atCap} {(atCap == 1 ? "day" : "days")} at the limit" : "")),
                new(Imports, importsMetered.GetValueOrDefault(u.Id), Cap("maxImportsPerMonth", 0)),
                new(Documents, documents.GetValueOrDefault(u.Id), Cap("maxDocs", 0)),
                new(WordExports, mine.Where(o => o.Format == "docx" && o.Kind.StartsWith("export.", StringComparison.Ordinal)).Sum(o => o.Month), Cap("wordExportsPerMonth", -1)),
                new(PdfPages, mine.Where(o => o.Kind == "import.pdf").Sum(o => o.UnitsMonth), Cap("pdfPagesPerMonth", 0)),
            };
            var last = LastReal(u.Id);
            accounts.Add(new UsageAccount(u.Id, AdminEmails.Mask(u.Email), testIds.Contains(u.Id), isStaff,
                isStaff ? "staff" : plan?.Slug ?? "none", isStaff ? "Staff" : plan?.Name ?? "No plan", meters,
                compiles.GetValueOrDefault(u.Id)?.Month ?? 0, exports.GetValueOrDefault(u.Id)?.Month ?? 0,
                Math.Max(0, askPacks.GetValueOrDefault(u.Id)), Math.Max(0, connectorPacks.GetValueOrDefault(u.Id)),
                last?.At, last?.What, activeMonth.Contains(u.Id), activeWeek.Contains(u.Id), u.CreatedAt));
        }

        // ── Bands: per allowance and plan, over the accounts active this month ─────────────────────────────────
        var planOfAccount = accounts.ToDictionary(a => a.UserId, a => a.Plan, StringComparer.Ordinal);
        var bands = new List<UsageBands>();
        var active = accounts.Where(a => a.ActiveMonth).ToList();
        foreach (var meter in Meters)
        {
            foreach (var group in active.GroupBy(a => (a.Plan, a.PlanName)).OrderBy(g => PlanOrder(g.Key.Plan)).ThenBy(g => g.Key.Plan))
            {
                var uses = group.Select(a => a.Meter(meter.Key)).ToList();
                var pct = uses.Select(m => m.Percent).OfType<double>().OrderBy(p => p).ToList();
                var counts = new int[BandNames.Length];
                foreach (var p in pct) counts[BandOf(p)]++;
                int? refusedAccounts = null, refusalCount = null;
                if (Recorded(meter.Key))
                {
                    var mineRefused = refusals.Where(r => r.Meter == meter.Key && planOfAccount.GetValueOrDefault(r.UserId) == group.Key.Plan).ToList();
                    refusedAccounts = mineRefused.Select(r => r.UserId).Distinct().Count();
                    refusalCount = mineRefused.Sum(r => r.N);
                }
                var allowances = uses.Where(m => m.Allowance is > 0).Select(m => m.Allowance).Distinct().ToList();
                bands.Add(new UsageBands(meter.Key, group.Key.Plan, group.Key.PlanName, allowances.Count == 1 ? allowances[0] : null, pct.Count, counts,
                    Percentile(pct, 0.5), Percentile(pct, 0.9), uses.Count(m => m.NoLimit), uses.Count(m => m.NotOnPlan), refusedAccounts, refusalCount));
            }
        }

        var listed = accounts
            .OrderByDescending(a => a.TopPercent ?? -1).ThenByDescending(a => a.LastReal ?? DateTime.MinValue).ThenBy(a => a.UserId, StringComparer.Ordinal)
            .ToList();
        var planList = accounts.Select(a => (a.Plan, a.PlanName)).Distinct().OrderBy(p => PlanOrder(p.Plan)).ThenBy(p => p.Plan)
            .Select(p => new UsagePlan(p.Plan, p.PlanName)).ToList();
        return new UsageView(now, month, Window("This month", month, activeMonth), Window("Last 7 days", week, activeWeek), bands, listed, planList,
            MonthlyCredits, testIds.Count, users.Count - testIds.Count);
    }

    // ── Rules shared with the API, kept here because the console doesn't reference it ─────────────────────────────

    /// <summary>A plan cap as <c>EntitlementService.ReadCap</c> reads it: a whole number, else <paramref name="missing"/>.</summary>
    internal static int ReadCap(JsonElement caps, string key, int missing) =>
        caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
            ? n : missing;

    /// <summary>Months of Ask Lilia credits replayed for the carry-over (<c>AskRollover.LookBackMonths</c>).</summary>
    internal const int AskLookBackMonths = 3;

    /// <summary>
    /// The Ask Lilia credits last months carried into this one: <c>EntitlementService.AskCarryAsync</c> and
    /// <c>AskRollover.Carry</c>. Only months since the current plan started (or the last one ended), none before the
    /// account was made; each month carries what it left, never more than one allowance.
    /// </summary>
    internal static int AskCarry(int allowance, DateTime monthStart, DateTime joined,
        IReadOnlyList<(string Status, DateTime StartedAt, DateTime? EndsAt, DateTime UpdatedAt)> plans, IReadOnlyList<(DateTime At, int Delta)> spends)
    {
        if (allowance <= 0) return 0;
        var from = monthStart.AddMonths(-AskLookBackMonths);
        var active = plans.Where(p => p.Status == "active").OrderByDescending(p => p.StartedAt).FirstOrDefault();
        DateTime? since = active != default ? active.StartedAt : plans.Count > 0 ? plans.Max(p => p.EndsAt ?? p.UpdatedAt) : null;
        if (since is null || joined > since) since = joined;
        if (since is { } s && s > from) from = s;
        if (from >= monthStart) return 0;
        var first = new DateTime(from.Year, from.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var months = (monthStart.Year - first.Year) * 12 + monthStart.Month - first.Month;
        var spent = new int[months];
        foreach (var (at, delta) in spends.Where(x => x.At >= from && x.At < monthStart))
            spent[(at.Year - first.Year) * 12 + at.Month - first.Month] += -delta;
        var carry = 0;
        foreach (var m in spent) carry = Math.Clamp(allowance + carry - Math.Max(0, m), 0, allowance);
        return carry;
    }

    /// <summary>Connector credits are counted in quarter credits (<c>ConnectorCredits.UnitsPerCredit</c>).</summary>
    internal const int UnitsPerCredit = 4;

    // ConnectorCredits' built-in prices in units, for a key a plan's caps.creditPoints doesn't set (the migrations store
    // the full tables in free and pro, so these are rarely read).
    private static readonly Dictionary<string, int> FreePrices = new(StringComparer.Ordinal)
    {
        ["check"] = 40, ["export.pdf"] = 40, ["export.docx"] = -1, ["export.tex"] = -1, ["export.zip"] = -1, ["export.html"] = -1,
        ["export.md"] = 0, ["import.perUnit"] = 80, ["import.ocr"] = -1,
    };
    private static readonly Dictionary<string, int> PaidPrices = new(StringComparer.Ordinal)
    {
        ["check"] = 40, ["export.pdf"] = 40, ["export.docx"] = 80, ["export.tex"] = 40, ["export.zip"] = 40, ["export.html"] = 40,
        ["export.md"] = 40, ["import.perUnit"] = 80, ["import.ocr"] = 200,
    };

    /// <summary>A priced action's cost in units on this plan: caps.creditPoints (credits) over the defaults; -1 not on the plan.</summary>
    internal static int Price(string slug, JsonElement caps, string action)
    {
        if (caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty("creditPoints", out var set) && set.ValueKind == JsonValueKind.Object
            && set.TryGetProperty(action, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var credits))
        {
            if (credits == -1) return -1;
            var u = credits * UnitsPerCredit;
            if (credits >= 0 && u == decimal.Truncate(u)) return (int)u;
        }
        // The accessible PDF a plan doesn't price costs its PDF export (ConnectorCredits.AccessiblePdfKey, 11 Dec 2026).
        if (action == "export.pdf.accessible") return Price(slug, caps, "export.pdf");
        // The EPUB check a plan doesn't price costs its compile or check (ConnectorCredits.EpubValidateKey, 12 Dec 2026).
        if (action == "epub.validate") return Price(slug, caps, "check");
        return (slug == "free" ? FreePrices : PaidPrices).GetValueOrDefault(action);
    }

    /// <summary>The priced action an operation stands for (<c>OperationLog.ConnectorCode</c> backwards); null for one that is free or unknown.</summary>
    internal static string? PricedAction(string kind, string format) => kind switch
    {
        "check" => "check",
        "export.pdf" => "export.pdf",
        "export.accessible_pdf" => "export.pdf.accessible",
        "export.file" => format switch
        {
            "docx" => "export.docx", "tex" or "latex" => "export.tex", "zip" => "export.zip", "html" => "export.html",
            "md" or "markdown" => "export.md", _ => null,
        },
        "import" => "import.perUnit",
        _ => null,
    };

    /// <summary>The month's connector credits, in units, from its operations: each priced one at the plan's price.</summary>
    internal static int ConnectorUnits(string slug, JsonElement caps, IEnumerable<(string Kind, string Format, int Count)> operations) =>
        operations.Sum(o => PricedAction(o.Kind, o.Format) is { } action ? Math.Max(0, Price(slug, caps, action)) * o.Count : 0);

    /// <summary>The tool of a connector call that ran ("check_document: ok" → check_document); null for one that didn't.</summary>
    internal static string? Ok(string? detail) =>
        detail is not null && detail.EndsWith(": ok", StringComparison.Ordinal) ? detail[..^4] : null;

    /// <summary>
    /// The allowance a recorded error refused: a 402 on an import, a new document or an export (only Word exports are
    /// limited), or on Ask Lilia (with its 403 lock). The step's detail is the kind of request it failed (StepCaptureMiddleware).
    /// </summary>
    internal static string? RefusedMeter(int? status, string? detail) => (status, detail) switch
    {
        (402, "import") => Imports,
        (402, "document.create") => Documents,
        (402, "export") => WordExports,
        (402 or 403, "ask") => Ask,
        _ => null,
    };

    /// <summary>Whether refusals of this allowance are recorded: the connector's are tool errors, not told apart from others.</summary>
    public static bool Recorded(string meter) => meter is Ask or Imports or Documents or WordExports;

    /// <summary>The band of a % used: 0, 1–24, 25–49, 50–74, 75–99, 100 or more.</summary>
    public static int BandOf(double percent) => percent switch
    {
        <= 0 => 0,
        < 25 => 1,
        < 50 => 2,
        < 75 => 3,
        < 100 => 4,
        _ => 5,
    };

    /// <summary>The nearest-rank percentile of sorted values (AdminStats.Pct's rule); null with none.</summary>
    internal static double? Percentile(IReadOnlyList<double> sorted, double q) =>
        sorted.Count == 0 ? null : sorted[Math.Clamp((int)Math.Ceiling(q * sorted.Count) - 1, 0, sorted.Count - 1)];

    private static int PlanOrder(string slug) => slug switch
    {
        "free" => 0, "student" => 1, "pro" => 2, "pro_plus" => 3, "team" => 4, "beta" => 8, "staff" => 9, _ => 5,
    };

    /// <summary>"12 / 100", "3.25 / 100", "7 / no limit": a meter as the page shows it.</summary>
    public static string Show(UsageMeterUse m) =>
        $"{Number(m.Used)} / {(m.Allowance is { } a ? a == 0 ? "none on plan" : Number(a) : "no limit")}";

    public static string Number(decimal n) => n.ToString("#,0.##", CultureInfo.InvariantCulture).Replace(",", " ");

    public static string Percent(double? p) => p is { } v ? $"{(v > 0 && v < 1 ? "<1" : Math.Round(v).ToString(CultureInfo.InvariantCulture))}%" : "–";
}
