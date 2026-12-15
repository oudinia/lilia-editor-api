using System.Globalization;
using System.Text.Json;
using Lilia.Api.Mcp;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Lilia.Api.Services;

/// <summary>
/// One wallet (the owner, 15 Dec 2026: "one wallet"): the plan's monthly credits, spent by the connector and by the
/// editor's exports alike. Before, a PDF cost 10 credits through Claude and nothing from the editor's Export button; now
/// both spend the same counter, at the same prices (the plan's <c>creditPoints</c>), from the same packs, with the same
/// refunds when the work fails, the same staff exemption and the same switches (<c>Entitlements:Enforce</c>,
/// <c>Connector:MonthlyCredits</c>: "monthly credits" is the one wallet; off, every side works as before).
///
/// <para>Extracted from <see cref="ConnectorAllowance"/>, which keeps what is the connector's own (the daily guard,
/// the settle of block writes, the reply lines) and spends through here. The counter lives in the distributed cache
/// (Redis in production) per account and UTC calendar month, in quarter-credit units
/// (<see cref="ConnectorCredits.UnitsPerCredit"/>); packs are in <c>operation_credits</c> (<see cref="OperationPacks"/>),
/// spent by whole credits, the rest kept as change.</para>
///
/// <para>The editor's side (<see cref="ChargeExportAsync"/>): a download costs the plan's price for its format; a
/// format at -1 is refused as part of Pro; the same document version in the same format within
/// <see cref="ReuseWindow"/> is not charged twice. The live preview never reaches here.</para>
/// </summary>
public sealed class CreditWallet(
    IEntitlementService entitlements,
    IDistributedCache cache,
    IOptions<EntitlementOptions> options,
    IConfiguration config,
    OperationPacks packs,
    IMemoryCache? memory = null)
{
    /// <summary>The switch: monthly credits, one wallet for the connector and the editor's exports.</summary>
    public const string Setting = "Connector:MonthlyCredits";

    /// <summary>Whether the wallet is on (<see cref="Setting"/>). Off: the connector counts daily actions and the editor's exports are free (Word as its monthly cap says).</summary>
    public bool On => config.GetValue(Setting, false);

    // ── The month ───────────────────────────────────────────────────────────────────────────────────────────────────

    internal static DateTime MonthStart(DateTime now) => new(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
    internal static DateTime NextMonth(DateTime now) => MonthStart(now).AddMonths(1);

    /// <summary>The month's count in units (quarter credits) of the credits counted ten to one, since 9 Dec 2026.</summary>
    internal static string MonthKey(string userId, DateTime now) => $"mcp-credits-x10:{userId}:{now:yyyy-MM}";

    /// <summary>The month's count in units of the credits before 9 Dec 2026 (×10 now): read once to seed <see cref="MonthKey"/>.</summary>
    internal static string QuarterMonthKey(string userId, DateTime now) => $"mcp-credits-q:{userId}:{now:yyyy-MM}";

    /// <summary>Credits are counted ten to one since 9 Dec 2026 (the owner: "just a ×10 for points"): what was counted before is ×10.</summary>
    internal const int TimesTen = 10;

    /// <summary>The month's count in whole credits, before 8 Dec 2026: read once to seed <see cref="MonthKey"/>.</summary>
    internal static string LegacyMonthKey(string userId, DateTime now) => $"mcp-credits:{userId}:{now:yyyy-MM}";

    /// <summary>The units an account has paid from packs and not used yet (packs are spent by whole credits).</summary>
    internal static string PackChangeKey(string userId) => $"mcp-pack-change-x10:{userId}";

    /// <summary>The change before 9 Dec 2026, in the old units: read once to seed <see cref="PackChangeKey"/> (×10).</summary>
    internal static string LegacyPackChangeKey(string userId) => $"mcp-pack-change:{userId}";

    internal Task SetMonthAsync(string key, int used, DateTime now) =>
        cache.SetStringAsync(key, Math.Max(0, used).ToString(CultureInfo.InvariantCulture),
            new DistributedCacheEntryOptions { AbsoluteExpiration = NextMonth(now).AddDays(7) }, CancellationToken.None);

    /// <summary>
    /// The month's units used. The first time in a month that only an older key exists (December 2026), the new key
    /// starts from it, so what was spent carries over at its value: the quarter-credit key ×10 (9 Dec 2026, credits
    /// counted ten to one), or the whole-credit key ×4 ×10 (8 Dec 2026, prices went to quarters).
    /// </summary>
    internal async Task<int> UsedThisMonthAsync(string userId, DateTime now, CancellationToken ct = default)
    {
        if (await cache.GetStringAsync(MonthKey(userId, now), ct) is { } units)
            return int.TryParse(units, out var n) ? n : 0;
        int seeded;
        if (int.TryParse(await cache.GetStringAsync(QuarterMonthKey(userId, now), ct), out var quarters) && quarters > 0)
            seeded = quarters * TimesTen;
        else if (int.TryParse(await cache.GetStringAsync(LegacyMonthKey(userId, now), ct), out var credits) && credits > 0)
            seeded = credits * ConnectorCredits.UnitsPerCredit * TimesTen;
        else
            return 0;
        await SetMonthAsync(MonthKey(userId, now), seeded, now);
        return seeded;
    }

    // ── Packs ───────────────────────────────────────────────────────────────────────────────────────────────────────

    internal async Task<int> PackChangeAsync(string userId, CancellationToken ct = default)
    {
        if (int.TryParse(await cache.GetStringAsync(PackChangeKey(userId), ct), out var n)) return Math.Max(0, n);
        // The change kept before 9 Dec 2026, worth ten times as many units now: moved once.
        if (!int.TryParse(await cache.GetStringAsync(LegacyPackChangeKey(userId), ct), out var old) || old <= 0) return 0;
        await SetPackChangeAsync(userId, old * TimesTen);
        await cache.RemoveAsync(LegacyPackChangeKey(userId), ct);
        return old * TimesTen;
    }

    // No expiry: the change was paid for, like the packs it came from (which never expire).
    private Task SetPackChangeAsync(string userId, int units) =>
        cache.SetStringAsync(PackChangeKey(userId), Math.Max(0, units).ToString(CultureInfo.InvariantCulture),
            new DistributedCacheEntryOptions(), CancellationToken.None);

    /// <summary>
    /// Pays <paramref name="units"/> from packs (8 Dec 2026): the change first, then whole pack credits (ceil of the rest
    /// / 4) as one spend, the leftover units kept as change. Nothing is spent when the two together are short. The spend's
    /// id when a pack credit was spent.
    /// </summary>
    internal async Task<(bool Paid, Guid? Spend)> SpendPackUnitsAsync(string userId, string tool, int units, CancellationToken ct = default)
    {
        if (units <= 0) return (true, null);
        var change = await PackChangeAsync(userId, ct);
        if (change >= units)
        {
            await SetPackChangeAsync(userId, change - units);
            return (true, null);
        }
        var rest = units - change;
        var credits = (rest + ConnectorCredits.UnitsPerCredit - 1) / ConnectorCredits.UnitsPerCredit;
        var spend = await packs.TrySpendAsync(userId, tool, credits, ct);
        if (spend is null) return (false, null);
        await SetPackChangeAsync(userId, credits * ConnectorCredits.UnitsPerCredit - rest);
        return (true, spend);
    }

    /// <summary>
    /// Pays up to <paramref name="units"/> from packs after the work is done (a settle): the change, then as many whole
    /// pack credits as the rest needs and the balance has. The units paid.
    /// </summary>
    internal async Task<int> SettlePackUnitsAsync(string userId, int units, CancellationToken ct)
    {
        if (units <= 0) return 0;
        var change = await PackChangeAsync(userId, ct);
        if (change >= units)
        {
            await SetPackChangeAsync(userId, change - units);
            return units;
        }
        var rest = units - change;
        var credits = (rest + ConnectorCredits.UnitsPerCredit - 1) / ConnectorCredits.UnitsPerCredit;
        var spent = await packs.SpendAsync(userId, "settle", credits, ct) * ConnectorCredits.UnitsPerCredit;
        var paid = Math.Min(rest, spent);
        await SetPackChangeAsync(userId, spent - paid);
        return change + paid;
    }

    /// <summary>Puts units paid from packs back into the change (a failed call, or one that cost less than counted).</summary>
    internal async Task ReturnPackUnitsAsync(string userId, int units)
    {
        if (units <= 0) return;
        await SetPackChangeAsync(userId, await PackChangeAsync(userId) + units);
    }

    /// <summary>The packs' balance with the change, in units (the cached balance: cheap, for the counters).</summary>
    internal async Task<int> PackUnitsAsync(string userId, bool cached, CancellationToken ct = default) =>
        Math.Max(0, cached ? await packs.CachedBalanceAsync(userId, ct) : await packs.BalanceAsync(userId, ct)) * ConnectorCredits.UnitsPerCredit
        + await PackChangeAsync(userId, ct);

    // ── The plan ────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>The plan's PDF exports a day that stay free once the month's credits are used (#312, the owner 7 Dec 2026).</summary>
    public const string FreePdfCapKey = "freePdfExportsPerDay";
    /// <summary>The value when a plan doesn't set one (any plan with monthly credits: Pro is never worse off than Free).</summary>
    public const int FreePdfDefault = 3;

    /// <summary>The connector's daily actions cap (an abuse guard, the connector's own; read here with the plan).</summary>
    internal const string DailyCapKey = "mcpActionsPerDay";

    /// <summary>A plan with a monthly limit: its slug, the month's cap in units, its prices, the connector's daily guard and the free PDFs a day.</summary>
    public sealed record Plan(string Slug, int Cap, ConnectorCredits.Rules Rules, int DailyCap, int FreePdfPerDay);

    /// <summary>
    /// The plan's monthly credits and credit rules, or null when no monthly limit applies (the plan limits off, staff,
    /// a missing key or -1). The rules are the plan's caps over the defaults (<see cref="ConnectorCredits.For"/>).
    /// </summary>
    public async Task<Plan?> PlanAsync(string userId, CancellationToken ct = default)
    {
        var plan = await ReadPlanAsync(userId, ct);
        // The month's cap for the credits counter (-1: no limit), so a reply that didn't count (help, a refusal) needs no query.
        memory?.Set(CapMemoryKey(userId), plan?.Cap ?? -1, TimeSpan.FromMinutes(1));
        return plan;
    }

    internal static string CapMemoryKey(string userId) => $"connector-cap:{userId}";

    /// <summary>The cap <see cref="PlanAsync"/> read within the last minute, if any.</summary>
    internal bool TryRememberedCap(string userId, out int cap)
    {
        cap = -1;
        return memory is not null && memory.TryGetValue(CapMemoryKey(userId), out cap);
    }

    private async Task<Plan?> ReadPlanAsync(string userId, CancellationToken ct)
    {
        if (!options.Value.Enforce || options.Value.StaffUserIds.Contains(userId, StringComparer.Ordinal)) return null;
        var plan = await entitlements.GetActivePlanAsync(userId, ct);
        if (plan is null || plan.Caps.ValueKind != JsonValueKind.Object || !plan.Caps.TryGetProperty(ConnectorCredits.CapKey, out var v)
            || v.ValueKind != JsonValueKind.Number || v.GetInt32() < 0)
            return null;
        var daily = plan.Caps.TryGetProperty(DailyCapKey, out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : -1;
        var freePdf = plan.Caps.TryGetProperty(FreePdfCapKey, out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out var fp)
            ? fp : FreePdfDefault;
        // The cap is whole credits in the caps; units inside (8 Dec 2026).
        return new Plan(plan.Slug, v.GetInt32() * ConnectorCredits.UnitsPerCredit, ConnectorCredits.For(plan.Slug, plan.Caps), daily, freePdf);
    }

    /// <summary>
    /// Where the author's monthly credits stand; null when no monthly limit applies. All in units (quarter credits);
    /// <c>Packs</c> is the packs' balance with the change.
    /// </summary>
    public sealed record Month(int Cap, int Used, int Left, DateTime ResetsAt, int Packs);

    public async Task<Month?> MonthAsync(string userId, CancellationToken ct = default)
    {
        if (await PlanAsync(userId, ct) is not { } plan) return null;
        var now = DateTime.UtcNow;
        var used = await UsedThisMonthAsync(userId, now, ct);
        return new Month(plan.Cap, used, Math.Max(0, plan.Cap - used), NextMonth(now), await PackUnitsAsync(userId, cached: false, ct));
    }

    // ── Spending ────────────────────────────────────────────────────────────────────────────────────────────────────

    /// <summary>
    /// What a spend did: paid or not; the month's key it counted under (to give back), what is left of the month after it,
    /// what packs paid (the spend's id, the units), and a PDF run free past the credits (its day key, how many are left today).
    /// </summary>
    public sealed record Spent(bool Paid, string? CountedKey, int Left, Guid? PackSpend, int PackUnits, string? FreePdfKey = null, int FreePdfLeft = 0)
    {
        public bool FreePdf => FreePdfKey is not null;
    }

    /// <summary>
    /// Spends <paramref name="points"/> units: what is left of the month first, packs pay the rest (8 Dec 2026, Oussama's
    /// upgrade test: with 0.5 left a PDF at 1 was paid wholly from the pack, the 0.5 never used); past both, a PDF export
    /// still runs free a few times a day (the owner, 7 Dec 2026, #312: nobody is left without their PDF; the plan's
    /// <c>freePdfExportsPerDay</c>, 3 by default). Not paid: nothing was spent.
    /// </summary>
    internal async Task<Spent> SpendAsync(string userId, Plan plan, string? action, int points, string tool, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var key = MonthKey(userId, now);
        var used = await UsedThisMonthAsync(userId, now, ct);
        var left = Math.Max(0, plan.Cap - used);
        if (points <= left)
        {
            if (points > 0) await SetMonthAsync(key, used + points, now);
            return new Spent(true, key, left - points, null, 0);
        }
        var (paid, spend) = await SpendPackUnitsAsync(userId, tool, points - left, ct);
        if (paid)
        {
            if (left > 0) await SetMonthAsync(key, used + left, now);
            return new Spent(true, left > 0 ? key : null, 0, spend, points - left);
        }
        if (ConnectorCredits.IsPdfExport(action) && plan.FreePdfPerDay > 0)
        {
            var pdfKey = FreePdfDayKey(userId, now);
            var pdfs = int.TryParse(await cache.GetStringAsync(pdfKey, ct), out var fp) ? fp : 0;
            if (pdfs < plan.FreePdfPerDay)
            {
                await CountDayAsync(pdfKey, pdfs, now);
                return new Spent(true, null, left, null, 0, pdfKey, plan.FreePdfPerDay - pdfs - 1);
            }
        }
        return new Spent(false, null, left, null, 0);
    }

    /// <summary>
    /// Gives back what a failed action was counted: the free PDF of the day, what packs paid (to the change: packs are
    /// never refunded by fractions), and the month's part.
    /// </summary>
    internal async Task GiveBackAsync(string? userId, string? countedKey, int points, int packUnits, string? freePdfKey)
    {
        if (freePdfKey is { } pdf) await GiveBackDayAsync(pdf);
        if (packUnits > 0 && userId is not null) await ReturnPackUnitsAsync(userId, packUnits);
        // A call split between the month and packs (8 Dec 2026) gives the month only its part.
        var monthPart = points - packUnits;
        if (countedKey is not { } key || monthPart <= 0) return;
        var used = int.TryParse(await cache.GetStringAsync(key, CancellationToken.None), out var n) ? n : 0;
        await SetMonthAsync(key, used - monthPart, DateTime.UtcNow);
    }

    internal static string FreePdfDayKey(string userId, DateTime now) => $"mcp-free-pdf:{userId}:{now:yyyy-MM-dd}";

    /// <summary>A per-day count (until an hour past midnight UTC).</summary>
    internal Task CountDayAsync(string key, int used, DateTime now, int by = 1) =>
        cache.SetStringAsync(key, (used + by).ToString(CultureInfo.InvariantCulture),
            new DistributedCacheEntryOptions { AbsoluteExpiration = now.Date.AddDays(1).AddHours(1) }, CancellationToken.None);

    /// <summary>Takes one back from a per-day count; never below zero.</summary>
    internal async Task GiveBackDayAsync(string countedKey)
    {
        var used = int.TryParse(await cache.GetStringAsync(countedKey, CancellationToken.None), out var n) ? n : 0;
        if (used > 0) await CountDayAsync(countedKey, used, DateTime.UtcNow, -1);
    }

    // ── The editor's exports (15 Dec 2026, one wallet) ─────────────────────────────────────────────────────────────

    /// <summary>
    /// The window in which the same export (the same person, document version and format) is not charged again: a
    /// download that failed on the phone, a second copy for a co-author. The document's version is its content hash
    /// (<see cref="DocumentVersions"/>), so any edit makes a new export that is charged.
    /// </summary>
    public static readonly TimeSpan ReuseWindow = TimeSpan.FromHours(24);

    internal static string ReuseCacheKey(string userId, string reuseKey) => $"wallet-paid:{userId}:{reuseKey}";

    /// <summary>The reuse key of an export: the document (or Typst document), its version, and the priced action.</summary>
    public static string ReuseKey(Guid documentId, string version, string action) => $"{documentId:N}:{version}:{action}";

    /// <summary>Whether this export was paid within <see cref="ReuseWindow"/>.</summary>
    public async Task<bool> PaidRecentlyAsync(string userId, string reuseKey, CancellationToken ct = default) =>
        await cache.GetStringAsync(ReuseCacheKey(userId, reuseKey), ct) is not null;

    /// <summary>
    /// What an editor export costs and what it did to the wallet. <see cref="Applies"/> false: the wallet is off, or no
    /// monthly limit applies (staff, the plan limits off, a plan without a monthly cap), so nothing was charged.
    /// <see cref="Refusal"/>: not run (<c>notOnPlan</c> or <c>empty</c>) with <see cref="Message"/> to show. Units throughout.
    /// </summary>
    public sealed record ExportCharge(
        bool Applies,
        string Action,
        int Price,
        int Charged,
        int Left,
        int Cap,
        int Packs,
        DateTime RenewsAt,
        bool Reused = false,
        string? Refusal = null,
        string? Message = null,
        string? ReuseKey = null,
        Spent? Spent = null,
        bool Unlimited = false)
    {
        public static ExportCharge Off(string action) => new(false, action, 0, 0, 0, -1, 0, NextMonth(DateTime.UtcNow));
        public static ExportCharge NoLimit(string action) => new(false, action, 0, 0, 0, -1, 0, NextMonth(DateTime.UtcNow), Unlimited: true);
        public bool Refused => Refusal is not null;
    }

    /// <summary>Refusal kinds.</summary>
    public const string NotOnPlan = "notOnPlan", Empty = "empty";

    /// <summary>
    /// Charges an editor export (<paramref name="action"/>: a <c>creditPoints</c> key such as <c>export.pdf</c>) to the
    /// wallet, before it runs. A format at -1 is refused as part of Pro, as the connector refuses it; the same export
    /// within <see cref="ReuseWindow"/> (<paramref name="reuseKey"/>) costs nothing; else the price from the month, then
    /// packs, then (a PDF) the day's free PDFs; else refused with the cost, what is left and when it renews. The
    /// connector's daily guard does not apply here (it guards against an assistant's loops, not a person's downloads).
    /// </summary>
    public async Task<ExportCharge> ChargeExportAsync(string userId, string action, string? reuseKey, CancellationToken ct = default)
    {
        if (!On) return ExportCharge.Off(action);
        if (await PlanAsync(userId, ct) is not { } plan) return ExportCharge.NoLimit(action);
        var now = DateTime.UtcNow;
        var renews = NextMonth(now);
        var price = plan.Rules.Points.TryGetValue(action, out var p) ? p : 0;
        if (price == ConnectorCredits.NotOnPlan)
        {
            var month = await StandingAsync(userId, plan, ct);
            return new ExportCharge(true, action, price, 0, month.Left, plan.Cap, month.Packs, renews,
                Refusal: NotOnPlan, Message: NotOnPlanMessage(action));
        }
        if (reuseKey is not null && price > 0 && await PaidRecentlyAsync(userId, reuseKey, ct))
        {
            var month = await StandingAsync(userId, plan, ct);
            return new ExportCharge(true, action, price, 0, month.Left, plan.Cap, month.Packs, renews, Reused: true, ReuseKey: reuseKey);
        }
        var spent = await SpendAsync(userId, plan, action, price, action, ct);
        var packUnits = await PackUnitsAsync(userId, cached: false, ct);
        if (!spent.Paid)
            return new ExportCharge(true, action, price, 0, spent.Left, plan.Cap, packUnits, renews,
                Refusal: Empty, Message: EmptyMessage(action, price, spent.Left, plan.Cap, packUnits, renews, plan.FreePdfPerDay));
        return new ExportCharge(true, action, price, spent.FreePdf ? 0 : price, spent.Left, plan.Cap, packUnits, renews,
            ReuseKey: reuseKey, Spent: spent);
    }

    /// <summary>The export was given: it is not charged again within <see cref="ReuseWindow"/>.</summary>
    public async Task ConfirmExportAsync(string userId, ExportCharge charge, CancellationToken ct = default)
    {
        if (!charge.Applies || charge.Refused || charge.ReuseKey is not { } reuse) return;
        await cache.SetStringAsync(ReuseCacheKey(userId, reuse), "1",
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = ReuseWindow }, ct);
    }

    /// <summary>The export failed (or is still being prepared): what it was charged goes back where it came from.</summary>
    public async Task RefundExportAsync(string userId, ExportCharge charge)
    {
        if (charge.Spent is not { } s) return;
        await GiveBackAsync(userId, s.CountedKey, charge.Price, s.PackUnits, s.FreePdfKey);
    }

    private async Task<(int Left, int Packs)> StandingAsync(string userId, Plan plan, CancellationToken ct)
    {
        var used = await UsedThisMonthAsync(userId, DateTime.UtcNow, ct);
        return (Math.Max(0, plan.Cap - used), await PackUnitsAsync(userId, cached: false, ct));
    }

    /// <summary>What the editor says for a format that is not on the plan: which one, that Pro has it.</summary>
    internal static string NotOnPlanMessage(string action)
    {
        var what = ConnectorCredits.Actions.TryGetValue(action, out var name) ? name : "This export";
        what = char.ToUpperInvariant(what[0]) + what[1..];
        return $"{what} is part of Lilia Pro, not the free plan. The PDF export works on every plan.";
    }

    /// <summary>
    /// What the editor says when the wallet is empty: the cost, what is left, when the month renews, and that packs add
    /// credits (the editor may name them; the connector keeps its own wording, without an offer).
    /// </summary>
    internal static string EmptyMessage(string action, int price, int left, int cap, int packUnits, DateTime renews, int freePdfPerDay)
    {
        var what = ConnectorCredits.Actions.TryGetValue(action, out var name) ? name : "This export";
        what = char.ToUpperInvariant(what[0]) + what[1..];
        var stand = left == 0
            ? $"this month's {ConnectorCredits.Format(cap)} credits are used"
            : $"only {ConnectorCredits.Format(left)} of this month's {ConnectorCredits.Format(cap)} credits {(left == ConnectorCredits.UnitsPerCredit ? "is" : "are")} left";
        var pdf = ConnectorCredits.IsPdfExport(action) && freePdfPerDay > 0
            ? $" Today's {freePdfPerDay} free PDF exports are used too; new ones at midnight UTC."
            : "";
        return $"{what} costs {ConnectorCredits.CreditsText(price)}, and {stand}.{pdf} They renew on {renews.ToString("d MMMM", CultureInfo.InvariantCulture)} (UTC). Credit packs add more.";
    }
}
