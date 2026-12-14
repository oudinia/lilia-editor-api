using System.Globalization;
using System.Text.Json;
using Lilia.Api.Services;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Lilia.Api.Mcp;

/// <summary>
/// The connector's daily allowance (the owner, 5 Nov 2026: "Free 50/day, Pro unlimited"; 25 a day since the
/// connector-first launch decision of 10 Nov). An assistant
/// using Lilia costs no AI (the person's own Claude or ChatGPT thinks), but every call runs here, and a
/// check or an export compiles. So Free gets enough actions a day to try Lilia from an assistant, and
/// Pro has no daily limit. The number is the plan's <c>mcpActionsPerDay</c> cap (-1: no limit), so the
/// plans dialog shows the same figure.
///
/// <para>Counted per account and UTC day in the distributed cache (Redis in production, so a restart
/// keeps the count). The help tools don't count: they're cheap, and they're where an author over the
/// limit is sent. Applied with the other plan limits (<c>Entitlements:Enforce</c>); staff are exempt.
/// A refused call is a tool error the assistant reads out, not an HTTP error that looks like a broken
/// connector.</para>
/// </summary>
public sealed class ConnectorAllowance(
    IEntitlementService entitlements,
    IDistributedCache cache,
    IOptions<EntitlementOptions> options,
    IConfiguration config,
    OperationPacks packs,
    IMemoryCache? memory = null)
{
    public const string CapKey = "mcpActionsPerDay";
    /// <summary>
    /// Past Free's allowance, with operations bought (packs): reads and edits stay free up to this many actions a day,
    /// Pro's safety cap, so a balance can't become unlimited use.
    /// </summary>
    public const int PackSafetyCap = 500;
    // whoami too (22 Nov 2026, launch-bot #269): it is where an author at the limit learns when it renews.
    private static readonly HashSet<string> Free = ["search_help", "get_help", "whoami"];

    /// <summary>With this many of the day's actions left, or fewer, a reply says how many (the owner, 30 Nov 2026).</summary>
    public const int UsageNoteFrom = 5;

    /// <summary>
    /// Whether a call may run: a refusal to tell the author, and the pack operation it spent, if any. A call that was
    /// counted carries the day's key, to give the action back if it fails; one counted within the plan's own allowance
    /// also says what is left of it after this call. In monthly mode <c>Left</c>, <c>Cap</c> and <c>Points</c> are units
    /// (quarter credits, <see cref="ConnectorCredits.UnitsPerCredit"/>; 8 Dec 2026).
    /// </summary>
    public sealed record Decision(string? Refusal, Guid? Spend, string? CountedKey = null, int? Left = null, int? Cap = null,
        int Points = 0, bool Monthly = false, DateTime? RenewsAt = null, bool Settles = false)
    {
        public static readonly Decision Run = new(null, null);

        /// <summary>Runs, and the author's plan has no monthly credit limit (the credits counter says so; 8 Dec 2026).</summary>
        public static readonly Decision Unlimited = new(null, null) { NoMonthlyLimit = true };

        public bool NoMonthlyLimit { get; init; }

        /// <summary>The daily guard's key this call was counted under (monthly mode), to give it back if the call fails.</summary>
        public string? DayKey { get; init; }

        /// <summary>
        /// Monthly mode: the units this call paid from packs (the change first, then whole pack credits; 8 Dec 2026). A
        /// failed call puts them back into the change; packs are never refunded by fractions.
        /// </summary>
        public int PackUnits { get; init; }

        /// <summary>
        /// A PDF export run free once the month's credits are used (the owner, 7 Dec 2026, #312): the key it was counted
        /// under, to give it back if the export fails, and how many such exports are left today.
        /// </summary>
        public string? FreePdfKey { get; init; }
        public int FreePdfLeft { get; init; }
        public int FreePdfCap { get; init; }

        /// <summary>
        /// The usage line for the reply, only when it matters (30 Nov 2026, launch-bot #302): 5 or fewer of the day's
        /// actions left. Null on every other call and on a plan without a daily limit. Information, never an offer.
        /// </summary>
        public string? UsageNote => Monthly
            ? FreePdfKey is not null
                ? FreePdfNote(Left ?? 0, Cap ?? 0, FreePdfCap, FreePdfLeft)
                : MonthlyNote(Points, Left, Cap, PackUnits, RenewsAt)
            : Left is { } left && Cap is { } cap && left <= UsageNoteFrom
            ? left > 0 ? $"{left} of {cap} actions left today" : $"0 of {cap} actions left today; new ones at midnight UTC"
            : null;
    }

    /// <summary>
    /// The note of a PDF export run free (in units: <paramref name="left"/> of <paramref name="cap"/>). "Are used" only when
    /// none are left: with 0.25 left and a PDF at 1 it said they were used (8 Dec 2026), so then it says what is left.
    /// </summary>
    internal static string FreePdfNote(int left, int cap, int freePdfCap, int freePdfLeft) => left > 0
        ? $"This PDF export was free: the {ConnectorCredits.Format(left)} connector credits left this month don't cover it, and the plan includes {freePdfCap} free PDF exports a day once they don't ({freePdfLeft} left today; new ones at midnight UTC)."
        : $"This PDF export was free: the month's {ConnectorCredits.Format(cap)} connector credits are used, and the plan includes {freePdfCap} free PDF exports a day once they are ({freePdfLeft} left today; new ones at midnight UTC).";

    /// <summary>Counts one action; null when it may run, else what to tell the author.</summary>
    public async Task<string?> UseAsync(string userId, string tool, CancellationToken ct) =>
        (await DecideAsync(userId, tool, ct)).Refusal;

    /// <summary>
    /// Monthly credits (the owner, 7 Dec 2026, launch-bot #312) instead of daily actions: <c>Connector:MonthlyCredits</c>,
    /// a setting so the switch happens at a set time without a deploy. Off: the daily actions as before.
    /// </summary>
    public bool Monthly => config.GetValue("Connector:MonthlyCredits", false);

    /// <summary>Counts one call, by its kind and arguments: monthly credits when <see cref="Monthly"/>, else one daily action.</summary>
    public Task<Decision> DecideAsync(string userId, string tool, IReadOnlyDictionary<string, JsonElement>? args, CancellationToken ct) =>
        Monthly ? DecideMonthlyAsync(userId, tool, args, ct) : DecideAsync(userId, tool, ct);

    /// <summary>
    /// Counts one action. Within the plan's daily allowance it runs. Past Free's, operations bought in packs take over
    /// (the owner, 14 Nov 2026): a check, an export or an import spends one; reads and edits run free while there is a
    /// balance, up to <see cref="PackSafetyCap"/> actions a day. Pro's cap is a safety limit and packs don't lift it.
    /// </summary>
    public async Task<Decision> DecideAsync(string userId, string tool, CancellationToken ct)
    {
        if (!options.Value.Enforce || Free.Contains(tool) || options.Value.StaffUserIds.Contains(userId, StringComparer.Ordinal))
            return Decision.Run;
        var plan = await entitlements.GetActivePlanAsync(userId, ct);
        if (plan is null) return Decision.Run;
        // A plan without the key (or -1) has no daily limit; Free sets an allowance, Pro a safety cap.
        if (plan.Caps.ValueKind != JsonValueKind.Object || !plan.Caps.TryGetProperty(CapKey, out var v)
            || v.ValueKind != JsonValueKind.Number || v.GetInt32() < 0)
            return Decision.Run;
        var cap = v.GetInt32();

        var now = DateTime.UtcNow;
        var key = DayKey(userId, now);
        var used = int.TryParse(await cache.GetStringAsync(key, ct), out var n) ? n : 0;
        if (used < cap)
        {
            await CountAsync(key, used, now);
            return new Decision(null, null, key, cap - used - 1, cap);
        }
        if (plan.Slug != "free") return new Decision(Message(plan.Slug, cap, now), null);

        // Free, past the allowance: operations bought in packs.
        if (OperationPacks.PaidTools.Contains(tool))
        {
            // An action a day is ten pack credits since 9 Dec 2026 (OperationPacks.PerDailyAction).
            var spend = await packs.TrySpendAsync(userId, tool, OperationPacks.PerDailyAction, ct);
            if (spend is null) return new Decision(Message(plan.Slug, cap, now), null);
            await CountAsync(key, used, now);
            return new Decision(null, spend, key);
        }
        if (used < PackSafetyCap && await packs.BalanceAsync(userId, ct) >= OperationPacks.PerDailyAction)
        {
            await CountAsync(key, used, now);
            return new Decision(null, null, key);
        }
        return new Decision(used >= PackSafetyCap ? Message("packs", PackSafetyCap, now) : Message(plan.Slug, cap, now), null);
    }

    // ── Monthly credits (7 Dec 2026, launch-bot #312) ────────────────────────────────────────────────────────────────

    private static DateTime MonthStart(DateTime now) => new(now.Year, now.Month, 1, 0, 0, 0, DateTimeKind.Utc);
    private static DateTime NextMonth(DateTime now) => MonthStart(now).AddMonths(1);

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

    private Task SetMonthAsync(string key, int used, DateTime now) =>
        cache.SetStringAsync(key, Math.Max(0, used).ToString(CultureInfo.InvariantCulture),
            new DistributedCacheEntryOptions { AbsoluteExpiration = NextMonth(now).AddDays(7) }, CancellationToken.None);

    /// <summary>
    /// The month's units used. The first time in a month that only an older key exists (December 2026), the new key
    /// starts from it, so what was spent carries over at its value: the quarter-credit key ×10 (9 Dec 2026, credits
    /// counted ten to one), or the whole-credit key ×4 ×10 (8 Dec 2026, prices went to quarters).
    /// </summary>
    private async Task<int> UsedThisMonthAsync(string userId, DateTime now, CancellationToken ct = default)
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

    private async Task<int> PackChangeAsync(string userId, CancellationToken ct = default)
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
    private async Task<int> SettlePackUnitsAsync(string userId, int units, CancellationToken ct)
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
    private async Task ReturnPackUnitsAsync(string userId, int units)
    {
        if (units <= 0) return;
        await SetPackChangeAsync(userId, await PackChangeAsync(userId) + units);
    }

    /// <summary>
    /// The plan's monthly credits and credit rules, or null when no monthly limit applies (the plan limits off, staff,
    /// a missing key or -1). The rules are the plan's caps over the defaults (<see cref="ConnectorCredits.For"/>).
    /// </summary>
    private async Task<(string Slug, int Cap, ConnectorCredits.Rules Rules, int DailyCap, int FreePdfPerDay)?> MonthlyPlanAsync(string userId, CancellationToken ct)
    {
        var plan = await ReadMonthlyPlanAsync(userId, ct);
        // The month's cap for the credits counter (-1: no limit), so a reply that didn't count (help, a refusal) needs no query.
        memory?.Set(CapMemoryKey(userId), plan?.Cap ?? -1, TimeSpan.FromMinutes(1));
        return plan;
    }

    private static string CapMemoryKey(string userId) => $"connector-cap:{userId}";

    private async Task<(string Slug, int Cap, ConnectorCredits.Rules Rules, int DailyCap, int FreePdfPerDay)?> ReadMonthlyPlanAsync(string userId, CancellationToken ct)
    {
        if (!options.Value.Enforce || options.Value.StaffUserIds.Contains(userId, StringComparer.Ordinal)) return null;
        var plan = await entitlements.GetActivePlanAsync(userId, ct);
        if (plan is null || plan.Caps.ValueKind != JsonValueKind.Object || !plan.Caps.TryGetProperty(ConnectorCredits.CapKey, out var v)
            || v.ValueKind != JsonValueKind.Number || v.GetInt32() < 0)
            return null;
        var daily = plan.Caps.TryGetProperty(CapKey, out var d) && d.ValueKind == JsonValueKind.Number ? d.GetInt32() : -1;
        var freePdf = plan.Caps.TryGetProperty(FreePdfCapKey, out var f) && f.ValueKind == JsonValueKind.Number && f.TryGetInt32(out var fp)
            ? fp : FreePdfDefault;
        // The cap is whole credits in the caps; units inside (8 Dec 2026).
        return (plan.Slug, v.GetInt32() * ConnectorCredits.UnitsPerCredit, ConnectorCredits.For(plan.Slug, plan.Caps), daily, freePdf);
    }

    /// <summary>The plan's credit rules for this author, for the per-document caps; null when none apply.</summary>
    public async Task<ConnectorCredits.Rules?> RulesAsync(string userId, CancellationToken ct = default) =>
        Monthly && await MonthlyPlanAsync(userId, ct) is { } plan ? plan.Rules : null;

    /// <summary>
    /// Counts a call (the owner's second table, 7 Dec 2026, #312): first the daily guard (Free's 25 actions a day, kept
    /// against abuse; help and whoami free); then an action that is not on the plan is refused with which plan has it;
    /// then its points come from the month's allowance, past it from packs (any plan with a monthly limit), else it is
    /// refused with what it costs, what is left and when the month renews. Reads and text cost 0 points.
    /// </summary>
    public async Task<Decision> DecideMonthlyAsync(string userId, string tool, IReadOnlyDictionary<string, JsonElement>? args, CancellationToken ct)
    {
        if (Free.Contains(tool)) return Decision.Run;
        if (await MonthlyPlanAsync(userId, ct) is not { } plan) return Decision.Unlimited;
        var now = DateTime.UtcNow;

        var (action, points) = ConnectorCredits.Before(plan.Rules, tool, args);

        // The daily guard: an abuse limit, not a price. Reads count, and anything that costs points; a write that costs
        // nothing (text: a paragraph, a heading) doesn't (the owner, 7 Dec 2026, after R3: one block at a time met the
        // 25 a day before the 30-block cap).
        string? dayKey = null;
        var textWrite = action is not null && points == 0;
        if (plan.DailyCap >= 0 && !textWrite)
        {
            dayKey = DayKey(userId, now);
            var today = int.TryParse(await cache.GetStringAsync(dayKey, ct), out var t) ? t : 0;
            if (today >= plan.DailyCap) return new Decision(Message(plan.Slug == "free" ? "free" : plan.Slug, plan.DailyCap, now), null);
            await CountAsync(dayKey, today, now);
        }

        if (points == ConnectorCredits.NotOnPlan)
        {
            if (dayKey is not null) await GiveBackAsync(dayKey);
            return new Decision(NotOnPlanMessage(action!), null, Monthly: true);
        }
        var settles = ConnectorCredits.Settles(tool, args);
        var key = MonthKey(userId, now);
        var used = await UsedThisMonthAsync(userId, now, ct);
        var left = Math.Max(0, plan.Cap - used);
        if (points <= left)
        {
            if (points > 0) await SetMonthAsync(key, used + points, now);
            return new Decision(null, null, key, left - points, plan.Cap, points, true, NextMonth(now), settles) { DayKey = dayKey };
        }
        // What is left of the month goes first, packs pay the rest (8 Dec 2026, Oussama's upgrade test: with 0.5 left a PDF
        // at 1 was paid wholly from the pack, the 0.5 never used while the note said the month was used up).
        var (paid, spend) = await SpendPackUnitsAsync(userId, tool, points - left, ct);
        if (paid)
        {
            if (left > 0) await SetMonthAsync(key, used + left, now);
            return new Decision(null, spend, left > 0 ? key : null, 0, plan.Cap, points, true, NextMonth(now), settles)
                { DayKey = dayKey, PackUnits = points - left };
        }
        // Credits used up: a PDF export still runs, free, a few times a day (the owner, 7 Dec 2026, #312: nobody is left
        // without their PDF). The plan's freePdfExportsPerDay, editable in the admin; 3 by default.
        if (ConnectorCredits.IsPdfExport(action) && plan.FreePdfPerDay > 0)
        {
            var pdfKey = FreePdfDayKey(userId, now);
            var pdfs = int.TryParse(await cache.GetStringAsync(pdfKey, ct), out var fp) ? fp : 0;
            if (pdfs < plan.FreePdfPerDay)
            {
                await CountAsync(pdfKey, pdfs, now);
                return new Decision(null, null, null, left, plan.Cap, 0, true, NextMonth(now))
                    { DayKey = dayKey, FreePdfKey = pdfKey, FreePdfLeft = plan.FreePdfPerDay - pdfs - 1, FreePdfCap = plan.FreePdfPerDay };
            }
        }
        if (dayKey is not null) await GiveBackAsync(dayKey);
        var refusal = MonthlyMessage(plan.Slug, plan.Cap, left, points, now);
        // Past the free PDFs too: say so, and when they're back (Grok's R7, 7 Dec 2026).
        if (ConnectorCredits.IsPdfExport(action) && plan.FreePdfPerDay > 0)
            refusal = refusal.Replace(" Reads stay free.",
                $" Today's {plan.FreePdfPerDay} free PDF exports are used too; new ones at midnight UTC. Reads stay free.", StringComparison.Ordinal);
        return new Decision(refusal, null, Points: points, Monthly: true);
    }

    /// <summary>What an action that is not on the author's plan says: which action, that Pro has it, the plans page.</summary>
    internal static string NotOnPlanMessage(string action)
    {
        var what = ConnectorCredits.Actions.TryGetValue(action, out var name) ? name : "This action";
        what = char.ToUpperInvariant(what[0]) + what[1..];
        return $"{what} is part of Lilia Pro, not the free plan. Reading, writing and the actions on this plan still work. {LiliaMcpAccountTools.PricingSentence}";
    }

    /// <summary>What a write that would pass a per-document cap says: which cap, that Pro has none, the plans page.</summary>
    internal static string CapMessage(string capPassed) =>
        $"This would pass the free plan's limit of {capPassed}. Nothing was changed. Lilia Pro has no per-document limits. " +
        $"The document as it is still works. {LiliaMcpAccountTools.PricingSentence}";

    /// <summary>
    /// Settles a call whose cost is known only once it ran (several blocks written, an import): the difference from what
    /// was counted before, from the month's allowance, then packs; never below zero and never a refusal (the work is done).
    /// In units, like <paramref name="actual"/>.
    /// </summary>
    public async Task<int> SettleAsync(string userId, Decision decision, int actual, CancellationToken ct = default)
    {
        var extra = actual - decision.Points;
        if (extra == 0) return actual;
        var now = DateTime.UtcNow;
        var key = decision.CountedKey ?? MonthKey(userId, now);
        var used = await UsedThisMonthAsync(userId, now, ct);
        if (extra < 0)
        {
            // Counted too much before: give it back to where it came from, the packs' change first, then the month's count.
            var back = -extra;
            if (decision.PackUnits > 0)
            {
                var toPacks = Math.Min(back, decision.PackUnits);
                await ReturnPackUnitsAsync(userId, toPacks);
                back -= toPacks;
            }
            if (back > 0 && decision.CountedKey is not null) await SetMonthAsync(key, used - back, now);
            return actual;
        }
        var cap = decision.Cap ?? 0;
        var fromMonth = Math.Min(extra, Math.Max(0, cap - used));
        if (fromMonth > 0) await SetMonthAsync(key, used + fromMonth, now);
        var rest = extra - fromMonth;
        var fromPacks = await SettlePackUnitsAsync(userId, rest, ct);
        // What couldn't be paid stays unpaid: the month is used up, which the next call says.
        return decision.Points + fromMonth + fromPacks;
    }

    /// <summary>Gives back what a failed call was counted (monthly credits): what it paid from packs goes to the change.</summary>
    public async Task GiveBackMonthlyAsync(Decision decision, string? userId = null)
    {
        if (decision.DayKey is { } day) await GiveBackAsync(day);
        if (decision.FreePdfKey is { } pdf) await GiveBackAsync(pdf);
        if (decision.PackUnits > 0 && userId is not null) await ReturnPackUnitsAsync(userId, decision.PackUnits);
        // A call split between the month and packs (8 Dec 2026) gives the month only its part.
        var monthPart = decision.Points - decision.PackUnits;
        if (decision.CountedKey is not { } key || monthPart <= 0) return;
        var now = DateTime.UtcNow;
        var used = int.TryParse(await cache.GetStringAsync(key, CancellationToken.None), out var n) ? n : 0;
        await SetMonthAsync(key, used - monthPart, now);
    }

    /// <summary>
    /// Where the author's monthly credits stand, for whoami; null when no monthly limit applies. All in units (quarter
    /// credits); <c>Packs</c> is the packs' balance with the change.
    /// </summary>
    public sealed record Month(int Cap, int Used, int Left, DateTime ResetsAt, int Packs);

    public async Task<Month?> MonthAsync(string userId, CancellationToken ct = default)
    {
        if (await MonthlyPlanAsync(userId, ct) is not { } plan) return null;
        var now = DateTime.UtcNow;
        var used = await UsedThisMonthAsync(userId, now, ct);
        var packUnits = Math.Max(0, await packs.BalanceAsync(userId, ct)) * ConnectorCredits.UnitsPerCredit + await PackChangeAsync(userId, ct);
        return new Month(plan.Cap, used, Math.Max(0, plan.Cap - used), NextMonth(now), packUnits);
    }

    private static string Credits(int units) => ConnectorCredits.CreditsText(units);

    // ── The credits counter (the owner, 8 Dec 2026: "a counter saying credits left after each response") ─────────────

    /// <summary>What every counter line starts with; the server instructions name it.</summary>
    public const string CounterPrefix = "Lilia credits: ";

    /// <summary>The JSON field that carries the counter in a reply that is a JSON object.</summary>
    public const string CounterField = "liliaCredits";

    /// <summary>The counter: "Lilia credits: 8.75 of 10 left this month", with ", plus 12 pack credits" when there are some.</summary>
    internal static string Counter(int left, int cap, int packUnits) =>
        $"{CounterPrefix}{ConnectorCredits.Format(left)} of {ConnectorCredits.Format(cap)} left this month" +
        (packUnits <= 0 ? "" : $", plus {ConnectorCredits.Format(packUnits)} pack credit{(packUnits == ConnectorCredits.UnitsPerCredit ? "" : "s")}");

    /// <summary>
    /// The counter for a reply, reads and refusals included (8 Dec 2026); null when <see cref="Monthly"/> is off. Cheap on
    /// purpose, since it runs on every call: the plan comes from the call's own decision or the minute's cap in memory
    /// (<see cref="MonthlyPlanAsync"/> keeps it), a read reuses the month's figure its decision just read, and the packs'
    /// balance is <see cref="OperationPacks.CachedBalanceAsync"/>; what is left is one Redis read (the packs' change),
    /// two after a call that spent credits.
    /// </summary>
    public async Task<string?> CounterAsync(string userId, Decision decision, CancellationToken ct = default)
    {
        if (!Monthly) return null;
        int cap;
        if (decision.NoMonthlyLimit) cap = -1;
        else if (decision.Monthly && decision.Cap is { } c) cap = c;
        else if (memory is not null && memory.TryGetValue(CapMemoryKey(userId), out int remembered)) cap = remembered;
        else cap = (await MonthlyPlanAsync(userId, ct))?.Cap ?? -1;
        if (cap < 0) return CounterPrefix + "no monthly limit";

        // A call that cost nothing (a read, a text write) left the month as its decision read it.
        var left = decision is { Monthly: true, Left: { } l, Points: 0, PackUnits: 0, FreePdfKey: null }
            ? l
            : Math.Max(0, cap - await UsedThisMonthAsync(userId, DateTime.UtcNow, ct));
        var packUnits = Math.Max(0, await packs.CachedBalanceAsync(userId, ct)) * ConnectorCredits.UnitsPerCredit
            + await PackChangeAsync(userId, ct);
        return Counter(left, cap, packUnits);
    }

    /// <summary>
    /// The usage line on every counted call in monthly mode: what it cost and what is left (#312: show the cost). Units in,
    /// credits out ("8.75 of 10").
    /// </summary>
    internal static string MonthlyNote(int points, int? left, int? cap, int packUnits, DateTime? renews) =>
        packUnits > 0 && packUnits < points
            ? $"This action cost {Credits(points)}: {ConnectorCredits.Format(points - packUnits)} from this month's connector credits, which are now used, and {ConnectorCredits.Format(packUnits)} from the author's packs (the month's {ConnectorCredits.Format(cap ?? 0)} renew on {renews:d MMMM} UTC)."
        : packUnits > 0
            ? $"This action cost {Credits(points)}, paid from the author's packs; the month's {ConnectorCredits.Format(cap ?? 0)} connector credits are used (they renew on {renews:d MMMM} UTC)."
            : $"This action cost {Credits(points)}; {ConnectorCredits.Format(left ?? 0)} of {ConnectorCredits.Format(cap ?? 0)} connector credits left this month (they renew on {renews:d MMMM} UTC).";

    /// <summary>What a refused call tells the author in monthly mode: the cost, what is left, when it renews. No offer (OpenAI app rules).</summary>
    private static string MonthlyMessage(string planSlug, int cap, int left, int points, DateTime now)
    {
        var renews = NextMonth(now).ToString("d MMMM", CultureInfo.InvariantCulture);
        var stand = left == 0
            ? $"this month's {ConnectorCredits.Format(cap)} connector credits are used"
            : $"only {ConnectorCredits.Format(left)} of this month's {ConnectorCredits.Format(cap)} connector credits {(left == ConnectorCredits.UnitsPerCredit ? "is" : "are")} left";
        var what = $"This action costs {Credits(points)}, and {stand}. They renew on {renews} (UTC). Reads stay free.";
        if (planSlug != "free")
            return $"{what} For more, write to Lilia's support. Everything in the Lilia editor itself still works.";
        return $"{what} Everything in the Lilia editor itself still works. {LiliaMcpAccountTools.PricingSentence}";
    }

    private Task CountAsync(string key, int used, DateTime now, int by = 1) =>
        cache.SetStringAsync(key, (used + by).ToString(CultureInfo.InvariantCulture),
            new DistributedCacheEntryOptions { AbsoluteExpiration = now.Date.AddDays(1).AddHours(1) }, CancellationToken.None);

    /// <summary>
    /// Gives back the action a call was counted for, when the call failed (30 Nov 2026, launch-bot #302: a mistyped
    /// document id cost one of Free's 25). Never below zero. The per-minute rate limit still applies to failing calls.
    /// </summary>
    public async Task GiveBackAsync(string countedKey)
    {
        var used = int.TryParse(await cache.GetStringAsync(countedKey, CancellationToken.None), out var n) ? n : 0;
        if (used > 0) await CountAsync(countedKey, used, DateTime.UtcNow, -1);
    }

    /// <summary>The month's credits used so far, for the usage line after a settle.</summary>
    internal Task<int> UsedThisMonthForNoteAsync(string userId) => UsedThisMonthAsync(userId, DateTime.UtcNow);

    private static string DayKey(string userId, DateTime now) => $"mcp-actions:{userId}:{now:yyyy-MM-dd}";
    private static string FreePdfDayKey(string userId, DateTime now) => $"mcp-free-pdf:{userId}:{now:yyyy-MM-dd}";

    /// <summary>The plan's PDF exports a day that stay free once the month's credits are used (#312, the owner 7 Dec 2026).</summary>
    public const string FreePdfCapKey = "freePdfExportsPerDay";
    /// <summary>The value when a plan doesn't set one (any plan with monthly credits: Pro is never worse off than Free).</summary>
    public const int FreePdfDefault = 3;

    // ── PDF and scan import: credits per page (the owner, 20 Nov 2026) ────────────────────────────────────────────────

    /// <summary>
    /// What one page read by Mathpix costs, in the connector's credits (operations): <c>Mathpix:CreditsPerPage</c>. A scanned
    /// image is one page. 0 by default since 23 Nov 2026 (the owner, on Grok's bulk retest: 16 pages took 160 of Pro's 500
    /// daily actions, so a notebook of 150 pages couldn't pass in a day): a PDF page counts once, against the plan's monthly
    /// PDF pages, not again as daily actions. Set it above 0 to charge pages as actions again.
    /// </summary>
    public int CreditsPerPage => Math.Max(0, config.GetValue("Mathpix:CreditsPerPage", 0));

    /// <summary>The credits used today from the daily allowance (every connector action, and the pages imported).</summary>
    public async Task<int> UsedTodayAsync(string userId, CancellationToken ct = default) =>
        int.TryParse(await cache.GetStringAsync(DayKey(userId, DateTime.UtcNow), ct), out var n) ? n : 0;

    /// <summary>
    /// Where the author's credits stand for a PDF or scan import: null when nothing limits them (the plan limits off,
    /// staff, a plan with no daily allowance); else the plan, the credits left today and, on Free, the packs' balance.
    /// The same rules as <see cref="DecideAsync"/>: the daily allowance first, then packs on Free; Pro's 500 a day is a
    /// safety cap that packs don't lift.
    /// </summary>
    private async Task<(string Slug, int Cap, int Used, int LeftToday, int Packs)?> StandingAsync(string userId, CancellationToken ct)
    {
        if (!options.Value.Enforce || options.Value.StaffUserIds.Contains(userId, StringComparer.Ordinal)) return null;
        var plan = await entitlements.GetActivePlanAsync(userId, ct);
        if (plan is null || plan.Caps.ValueKind != JsonValueKind.Object || !plan.Caps.TryGetProperty(CapKey, out var v)
            || v.ValueKind != JsonValueKind.Number || v.GetInt32() < 0)
            return null;
        var cap = v.GetInt32();
        var used = await UsedTodayAsync(userId, ct);
        // In daily credits: ten pack credits each since 9 Dec 2026 (OperationPacks.PerDailyAction).
        var packBalance = plan.Slug == "free" ? Math.Max(0, await packs.BalanceAsync(userId, ct)) / OperationPacks.PerDailyAction : 0;
        return (plan.Slug, cap, used, Math.Max(0, cap - used), packBalance);
    }

    /// <summary>Today's connector allowance, for <c>whoami</c>: the cap, the actions used and left, when it renews and, on Free, the packs' balance.</summary>
    /// <param name="SafetyLimit">The cap is a safety limit (Pro's 500 a day), not an allowance; packs don't lift it.</param>
    public sealed record Today(int Cap, int Used, int Left, DateTime ResetsAt, int? Packs, bool SafetyLimit);

    /// <summary>
    /// Where the author stands today (22 Nov 2026, launch-bot #269: <c>whoami</c>), from the same reading the refusals use;
    /// null when no daily limit applies (the plan limits off, staff, a plan with no daily cap).
    /// </summary>
    public async Task<Today?> TodayAsync(string userId, CancellationToken ct = default) =>
        await StandingAsync(userId, ct) is { } s
            ? new Today(s.Cap, s.Used, s.LeftToday, DateTime.UtcNow.Date.AddDays(1), s.Slug == "free" ? s.Packs : null, s.Slug != "free")
            : null;

    /// <summary>
    /// Refuses, before anything reaches Mathpix, a PDF or scan whose pages cost more credits than the author has: what is
    /// left of today's allowance, plus their packs on Free. Throws a <see cref="QuotaExceededException"/> ("pdfCredits")
    /// that says the pages, the credits and what is left. A refused import costs nothing.
    /// </summary>
    public async Task EnsureCreditsForPagesAsync(string userId, int pages, bool image, CancellationToken ct = default)
    {
        var credits = Math.Max(1, pages) * CreditsPerPage;
        if (credits == 0 || await StandingAsync(userId, ct) is not { } s) return;
        var available = s.LeftToday + s.Packs;
        if (credits <= available) return;
        var now = DateTime.UtcNow;
        var what = image ? "This scanned page" : $"This {pages}-page PDF";
        var have = s.Packs > 0
            ? $"you have {available} ({s.LeftToday} left today and {s.Packs} from your packs)"
            : $"you have {available} left today";
        var next = s.Slug == "free"
            ? $"Try a shorter PDF, buy a pack ({McpOAuth.PublicOrigin(config)}/settings/billing), or upgrade ({McpOAuth.PublicOrigin(config)}/?plans=1)."
            : "Try a shorter PDF, or import it after midnight UTC, when the day's credits renew.";
        throw new QuotaExceededException("pdfCredits", s.Cap, s.Used, now.Date.AddDays(1),
            $"{what} uses {credits} credits ({CreditsPerPage} a page); {have}. {next}");
    }

    /// <summary>
    /// Charges the pages Mathpix read: <see cref="CreditsPerPage"/> each, from today's allowance first, then (on Free) from
    /// packs, as tool calls are counted. Never refuses: Mathpix has already billed them, so a page read beyond what was
    /// left (Mathpix counted more pages than the file showed) still goes on the day's count.
    /// </summary>
    /// <param name="capToAvailable">
    /// For a PDF whose pages couldn't be counted before Mathpix (the review of API #670, 20 Nov 2026): the charge stops at
    /// the credits the author has (today's left, plus packs on Free), never below zero, since the pre-check could only
    /// ask for one page's worth.
    /// </param>
    public async Task ChargePagesAsync(string userId, int pages, CancellationToken ct = default, bool capToAvailable = false)
    {
        var credits = Math.Max(0, pages) * CreditsPerPage;
        if (credits == 0 || await StandingAsync(userId, ct) is not { } s) return;
        if (capToAvailable) credits = Math.Min(credits, s.LeftToday + s.Packs);
        if (credits == 0) return;
        var now = DateTime.UtcNow;
        var fromPacks = Math.Min(s.Packs, Math.Max(0, credits - s.LeftToday));
        if (fromPacks > 0)
            fromPacks = await packs.SpendAsync(userId, "import.pdf", fromPacks * OperationPacks.PerDailyAction, ct) / OperationPacks.PerDailyAction;
        await CountAsync(DayKey(userId, now), s.Used, now, credits - fromPacks);
    }

    /// <summary>
    /// What a refused call tells the author: the limit, when it renews and, on Free, a plain link to Lilia's plans page
    /// (<see cref="LiliaMcpAccountTools.PricingUrl"/>) for information. No offer and no link to a page where something is
    /// bought (30 Nov 2026, launch-bot #302): OpenAI's app rules say an app "must not display subscription plans,
    /// initiate new subscriptions, or promote upgrades", may "link to an informational page describing available plans"
    /// and may not "link directly to a checkout or other transactional page". So "Pro allows far more" and the packs
    /// offer with its /settings/billing link are gone. Pro's safety limits never linked the plans.
    /// </summary>
    private static string Message(string planSlug, int cap, DateTime now)
    {
        var hours = Math.Max(1, (int)Math.Ceiling((now.Date.AddDays(1) - now).TotalHours));
        var renews = now.Date.AddDays(1).ToString("d MMMM", CultureInfo.InvariantCulture);
        var back = $"They're back in about {hours} hour{(hours == 1 ? "" : "s")} (midnight UTC, {renews}).";
        if (planSlug == "packs")
            return $"Lilia allows {cap} connector actions a day, a safety limit, and today's are used. {back} " +
                   "Tell the author this; their operations stay on their account, and everything in the Lilia editor itself still works.";
        // Pro's cap is a safety limit (the owner, 10 Nov 2026: 500 a day), not an allowance: no plans link here.
        if (planSlug != "free")
            return $"Lilia allows {cap} connector actions a day on this plan, a safety limit, and today's are used. {back} " +
                   "If the author needs more, they can write to Lilia's support. Tell the author this; everything in the Lilia editor itself still works.";
        return $"Lilia's free plan includes {cap} connector actions a day, and today's are used. {back} " +
               $"Tell the author this; everything in the Lilia editor itself still works. {LiliaMcpAccountTools.PricingSentence}";
    }

    /// <summary>The call-tool filter that applies it to every connector call.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (request, ct) =>
    {
        var user = request.User;
        var userId = user?.FindFirst("sub")?.Value ?? user?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        var allowance = request.Services?.GetService<ConnectorAllowance>();
        var startedAt = DateTime.UtcNow;
        var decision = userId is not null && allowance is not null && request.Params is { } p
            ? await allowance.DecideAsync(userId, p.Name, p.Arguments as IReadOnlyDictionary<string, JsonElement>, ct)
            : Decision.Run;
        if (decision.Refusal is { } refusal)
        {
            // The activity line says "limit", not "error" (14 Dec 2026).
            Lilia.Api.Features.Steps.Contracts.ActivityOutcome.Mark("limit");
            var refused = new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = refusal }] };
            await AddCounterAsync(request.Services, allowance, userId, decision, refused, ct);
            return refused;
        }
        CallToolResult result;
        try
        {
            result = await next(request, ct);
        }
        catch
        {
            // Monthly mode pays packs by units: the units go back to the change, the whole pack credit is not refunded.
            if (decision.Spend is { } thrown && !decision.Monthly) await RefundAsync(request.Services, thrown);
            if (decision.Monthly) await allowance!.GiveBackMonthlyAsync(decision, userId);
            else if (decision.CountedKey is { } key) await allowance!.GiveBackAsync(key);
            throw;
        }
        var failed = Failed(result);
        // Still preparing (export_document's accessible PDF, 11 Dec 2026): nothing was given yet, so nothing is charged; the
        // call that gives the link pays. Not an error either: the assistant calls again.
        var pending = !failed && Pending(result);
        var notCharged = failed || pending;
        // A call that failed doesn't use the day's allowance (30 Nov 2026), and the pack operation it spent is given back.
        if (notCharged && decision.Spend is { } spent && !decision.Monthly) await RefundAsync(request.Services, spent);
        if (notCharged && decision.Monthly) await allowance!.GiveBackMonthlyAsync(decision, userId);
        else if (notCharged && decision.CountedKey is { } counted) await allowance!.GiveBackAsync(counted);
        // Monthly credits: a write of several blocks, or an import, costs what it wrote (7 Dec 2026, #312).
        if (!notCharged && decision.Monthly && decision.Settles && userId is not null && request.Params is { } done
            && request.Services?.GetService<Lilia.Infrastructure.Data.LiliaDbContext>() is { } db)
        {
            try
            {
                if (await allowance!.RulesAsync(userId, ct) is { } rules
                    && await ConnectorCredits.SettleAsync(db, rules, done.Name, done.Arguments as IReadOnlyDictionary<string, JsonElement>, result, startedAt, ct) is { } actual
                    && actual != decision.Points)
                {
                    var charged = await allowance.SettleAsync(userId, decision, actual, ct);
                    var left = decision.Cap is { } cap ? Math.Max(0, cap - await allowance.UsedThisMonthForNoteAsync(userId)) : decision.Left;
                    decision = decision with { Points = charged, Left = left };
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The work is done; a settling error must not fail it. The charge made before stands.
                request.Services?.GetService<ILogger<ConnectorAllowance>>()?.LogWarning(ex, "[Credits] Settling {Tool} failed", done.Name);
            }
        }
        // The usage line: in monthly mode on every counted call (its cost and what is left); daily, on the last actions only.
        // Never on a failed call (it wasn't counted).
        if (!notCharged && decision.UsageNote is { } usage) AddUsage(result, usage);
        // The credits counter, last, on every reply (8 Dec 2026): the assistant ends its answer with it.
        await AddCounterAsync(request.Services, allowance, userId, decision, result, ct);
        // Every connector action is an operation, weighted by its kind (11 Nov 2026); a refused or failed one isn't.
        if (userId is not null && !notCharged && !Failed(result) && request.Params is { } call
            && OperationLog.ConnectorCode(call.Name, WithBody(call)) is { } code
            && request.Services?.GetService<OperationLog>() is { } operations)
            await operations.RecordAsync(userId, DocumentIdOf(call), code, "connector");
        // A reply that says "error" is a failed call: say so to the client too (MCP Inspector showed such calls as OK,
        // 26 Nov 2026, api#700). The assistant still reads the message, which says what to do.
        if (result.IsError != true && Failed(result)) result.IsError = true;
        return result;
    };

    /// <summary>
    /// Adds <c>"usage": "3 of 25 actions left today"</c> to a reply: as the last field of its JSON object (spliced in, so
    /// the rest is exactly as the tool wrote it), or as a line of its own after a reply that isn't one.
    /// </summary>
    internal static void AddUsage(CallToolResult result, string usage) => AddLine(result, "usage", usage, $"Usage: {usage}");

    /// <summary>Adds the credits counter to a reply; a counter that can't be read never fails the call.</summary>
    private static async Task AddCounterAsync(IServiceProvider? services, ConnectorAllowance? allowance, string? userId,
        Decision decision, CallToolResult result, CancellationToken ct)
    {
        if (allowance is null || userId is null) return;
        try
        {
            if (await allowance.CounterAsync(userId, decision, ct) is { } counter) AddLine(result, CounterField, counter, counter);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            services?.GetService<ILogger<ConnectorAllowance>>()?.LogWarning(ex, "[Credits] The counter couldn't be read");
        }
    }

    /// <summary>A field at the end of a JSON object reply, or a line of its own after a reply that isn't one.</summary>
    private static void AddLine(CallToolResult result, string field, string value, string line)
    {
        var quoted = JsonSerializer.Serialize(value);
        if (result.Content is { Count: > 0 } && result.Content[0] is TextContentBlock { Text: { } text } block
            && text.TrimEnd() is { Length: >= 2 } json && json[0] == '{' && json[^1] == '}')
        {
            var body = json[..^1].TrimEnd();
            block.Text = $"{body}{(body.EndsWith('{') ? "" : ",")}\"{field}\":{quoted}}}";
            return;
        }
        result.Content = [.. result.Content ?? [], new TextContentBlock { Text = line }];
    }

    private static async Task RefundAsync(IServiceProvider? services, Guid spend)
    {
        if (services?.GetService<OperationPacks>() is { } packs) await packs.RefundAsync(spend);
    }

    /// <summary>
    /// A tool error, or a reply whose JSON says "error" (a document the author can't open), at the top or as an edit
    /// tool's own result (a block id that isn't in the document): not counted.
    /// </summary>
    internal static bool Failed(CallToolResult result)
    {
        if (result.IsError == true) return true;
        if (result.Content is not { Count: > 0 } || result.Content[0] is not TextContentBlock { Text: { } text }) return false;
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return false;
            return json.RootElement.TryGetProperty("error", out _)
                || json.RootElement.TryGetProperty("result", out var inner) && inner.ValueKind == JsonValueKind.Object
                   && inner.TryGetProperty("error", out _);
        }
        catch (JsonException) { return false; }
    }

    /// <summary>
    /// A reply whose JSON says <c>"status": "preparing"</c> (export_document's accessible PDF still compiling, 11 Dec 2026)
    /// or <c>"busy"</c> (validate_epub's check slot taken, 12 Dec 2026): the work isn't done, so the call isn't counted;
    /// the one that does it is.
    /// </summary>
    internal static bool Pending(CallToolResult result)
    {
        if (result.Content is not { Count: > 0 } || result.Content[0] is not TextContentBlock { Text: { } text }) return false;
        try
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.ValueKind == JsonValueKind.Object
                && json.RootElement.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                && status.GetString() is "preparing" or "busy";
        }
        catch (JsonException) { return false; }
    }

    // create_document with a first draft: in LaTeX (content) or, advanced, LML (lml).
    private static bool WithBody(CallToolRequestParams call) => HasText(call, "content") || HasText(call, "lml");

    private static bool HasText(CallToolRequestParams call, string name) =>
        call.Arguments?.TryGetValue(name, out var v) == true && v.ValueKind == System.Text.Json.JsonValueKind.String
        && !string.IsNullOrWhiteSpace(v.GetString());

    private static Guid? DocumentIdOf(CallToolRequestParams call) =>
        call.Arguments?.TryGetValue("documentId", out var id) == true && id.ValueKind == System.Text.Json.JsonValueKind.String
        && Guid.TryParse(id.GetString(), out var g) ? g : null;
}
