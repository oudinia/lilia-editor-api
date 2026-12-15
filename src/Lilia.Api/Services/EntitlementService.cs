using System.Text.Json;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Lilia.Api.Services;

/// <summary>
/// Plan / quota / credit enforcement. Fast-path: a single query resolves
/// the active plan + caps, counts for quota checks are aggregates
/// against existing tables (documents, jobs, ai_requests, ai_credit_ledger).
/// No new usage table.
///
/// Users without a UserPlan row are implicitly on the "free" plan — the
/// service returns the free plan's caps rather than failing.
/// </summary>
public class EntitlementService : IEntitlementService
{
    private readonly LiliaDbContext _context;
    private readonly ILogger<EntitlementService> _logger;
    private readonly IAiCatalogService _aiCatalog;
    private readonly EntitlementOptions _options;
    private readonly bool _aiEnforced;
    private readonly decimal _siteBudgetUsd;
    private readonly decimal _freeBudgetUsd;
    private readonly bool _aiComingSoon;
    /// <summary>
    /// The plans <c>AI:ComingSoon</c> applies to (22 Nov 2026, the owner: Ask Lilia on for Pro, Free still "coming soon").
    /// Null or an empty list means every plan: clearing the list does not turn a plan on. A user with no plan counts
    /// as one of them. Which plans wait is server configuration, not this service (27 Nov 2026: Free's allowance is 75
    /// and Free comes off that list there, without emptying it).
    /// </summary>
    private readonly HashSet<string>? _aiComingSoonPlans;

    /// <summary>
    /// The connector-first launch (the owner, 10 Nov 2026): Ask Lilia is shown as "coming soon" and Lilia pays for no
    /// AI; authors write with their own AI through the connector. <c>AI:ComingSoon</c> refuses every metered AI call
    /// here, where each one asks for its credits, so no route is missed. Staff keep it, to try it before it returns.
    /// </summary>
    internal const string ComingSoonMessage =
        "Ask Lilia is coming soon. Meanwhile, connect Claude to Lilia: it writes and checks your documents with your own AI.";

    public EntitlementService(LiliaDbContext context, ILogger<EntitlementService> logger, IAiCatalogService aiCatalog,
        Lilia.Api.Directories.ITeamDirectory teams, IOptions<EntitlementOptions>? options = null, IConfiguration? configuration = null)
    {
        _teams = teams;
        // The same switch AskLiliaService and AiArchitectService read before refusing a request.
        _aiEnforced = configuration?.GetValue("AI:EnforceCredits", false) ?? false;
        _siteBudgetUsd = configuration?.GetValue("AI:MonthlyBudgetUsd", 0m) ?? 0m;
        _freeBudgetUsd = configuration?.GetValue("AI:FreeMonthlyBudgetUsd", 0m) ?? 0m;
        _aiComingSoon = configuration?.GetValue("AI:ComingSoon", false) ?? false;
        var soonPlans = configuration?.GetSection("AI:ComingSoonPlans").Get<string[]>();
        _aiComingSoonPlans = soonPlans is { Length: > 0 } ? new HashSet<string>(soonPlans, StringComparer.OrdinalIgnoreCase) : null;
        _pdfSitePages = configuration?.GetValue("Import:PdfSitePagesPerMonth", 2000) ?? 2000;
        _wallet = configuration?.GetValue(CreditWallet.Setting, false) ?? false;
        _context = context;
        _logger = logger;
        _aiCatalog = aiCatalog;
        _options = options?.Value ?? new EntitlementOptions();
    }

    public bool Enforced => _options.Enforce;

    private readonly int _pdfSitePages;

    /// <summary>
    /// A plan whose <c>pdfPagesPerMonth</c> is 0 (none since Free got 10 on 20 Nov 2026), in words naming that limit: PDFs and scanned images (one
    /// page each) share it, and the connector and the editor show this message as it is (PDF and scan import, 20 Nov 2026).
    /// </summary>
    internal static string PdfNotInPlanMessage(string? planName) =>
        $"PDF and scan import is part of Pro: your {(string.IsNullOrWhiteSpace(planName) ? "current" : planName)} plan includes 0 PDF pages a month, "
        + "and each PDF page or scanned image is read by a paid service. Upgrade to import PDFs and scans, or import the LaTeX, Word or Markdown version.";

    public async Task EnsureCanImportPdfAsync(string userId, int pages, CancellationToken ct = default)
    {
        if (IsStaff(userId)) return;
        pages = Math.Max(1, pages);
        // Fails closed, unlike the other limits: a PDF costs Lilia money per page.
        var plan = await GetActivePlanAsync(userId, ct);
        var cap = plan is null ? 0 : ReadCap(plan.Caps, "pdfPagesPerMonth");
        if (cap == 0)
            throw new QuotaExceededException("pdfImport", 0, 0, null, PdfNotInPlanMessage(plan?.DisplayName));
        var used = await PdfPagesThisMonthAsync(userId, ct);
        // The refusal names the file's pages, what is left and the plan's monthly pages (the owner, 20 Nov 2026: "This PDF
        // has 3 pages; your plan has 2 PDF pages left this month (10 a month on Free)").
        if (cap > 0 && used + pages > cap)
            throw new QuotaExceededException("pdfPagesPerMonth", cap, used, NextMonthStart(),
                used >= cap
                    ? $"This month's {cap} PDF pages are used ({cap} a month on {PlanName(plan)}); they renew on {NextMonthStart():d MMMM}."
                    : $"This file has {Pages(pages)} (an image counts as one); your plan has {Pages(cap - used, "PDF ")} left this month ({cap} a month on {PlanName(plan)}). They renew on {NextMonthStart():d MMMM}.");
        if (_pdfSitePages > 0)
        {
            var start = MonthStart();
            var all = await _context.Operations.AsNoTracking()
                .Where(o => o.Kind == "import.pdf" && o.CreatedAt >= start).SumAsync(o => (int?)o.Units, ct) ?? 0;
            if (all + pages > _pdfSitePages)
            {
                _logger.LogWarning("[Entitlements] PDF import refused: the site's {Cap} pages this month are used ({Used})", _pdfSitePages, all);
                throw new QuotaExceededException("pdfSitePages", _pdfSitePages, all, NextMonthStart(),
                    $"PDF import is paused until {NextMonthStart():d MMMM}: this month's PDF reading is used up. Every other import works as usual.");
            }
        }
    }

    public async Task<int?> PdfPagesLeftThisMonthAsync(string userId, CancellationToken ct = default)
    {
        if (IsStaff(userId)) return null;
        var plan = await GetActivePlanAsync(userId, ct);
        var cap = plan is null ? 0 : ReadCap(plan.Caps, "pdfPagesPerMonth");
        if (cap < 0) return null;
        return Math.Max(0, cap - await PdfPagesThisMonthAsync(userId, ct));
    }

    private static string Pages(int n, string kind = "") => $"{n} {kind}{(n == 1 ? "page" : "pages")}";

    private static string PlanName(ActivePlanDto? plan) => string.IsNullOrWhiteSpace(plan?.DisplayName) ? "your plan" : plan!.DisplayName;

    public async Task<int> PdfPagesThisMonthAsync(string userId, CancellationToken ct = default)
    {
        var start = MonthStart();
        return await _context.Operations.AsNoTracking()
            .Where(o => o.UserId == userId && o.Kind == "import.pdf" && o.CreatedAt >= start).SumAsync(o => (int?)o.Units, ct) ?? 0;
    }

    /// <summary>Ask Lilia is "coming soon" for this plan: the switch is on, and it names no plans or names this one.</summary>
    private bool AiComingSoonFor(ActivePlanDto? plan) =>
        _aiComingSoon && (_aiComingSoonPlans is null || plan is null || _aiComingSoonPlans.Contains(plan.Slug));

        private bool IsStaff(string userId) => _options.StaffUserIds.Contains(userId, StringComparer.Ordinal);

    public async Task<ActivePlanDto?> GetActivePlanAsync(string userId, CancellationToken ct = default)
    {
        if (IsStaff(userId))
        {
            var beta = await _context.Plans.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == "beta" && p.IsActive, ct);
            if (beta is not null)
                return new ActivePlanDto(beta.Id, beta.Slug, beta.DisplayName, beta.Caps.RootElement, beta.Features.RootElement,
                    Status: "active", CurrentPeriodEnd: null, CancelAtPeriodEnd: false);
        }

        // A 12-month pass (12 Dec 2026) past its end is over at that minute, before the hourly sweep marks it. Only a pass
        // (ExternalRef cs_…): every other row ends when its own source says so, as before (review of #822).
        var now = DateTime.UtcNow;
        var userPlan = await _context.UserPlans
            .AsNoTracking()
            .Include(up => up.Plan)
            .Where(up => up.UserId == userId && up.Status == "active"
                && (up.EndsAt == null || up.EndsAt > now || up.ExternalRef == null || !up.ExternalRef.StartsWith("cs_")))
            .OrderByDescending(up => up.StartedAt)
            .FirstOrDefaultAsync(ct);

        if (userPlan is null || userPlan.Plan is null)
        {
            // Fall back to the free plan. This lets call sites always
            // receive an ActivePlanDto without special-casing "no row".
            var free = await _context.Plans
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Slug == "free" && p.IsActive, ct);
            if (free is null) return null;
            return new ActivePlanDto(
                free.Id, free.Slug, free.DisplayName,
                free.Caps.RootElement, free.Features.RootElement,
                Status: "active", CurrentPeriodEnd: null, CancelAtPeriodEnd: false);
        }

        // The €49 promotion's year (12 Dec 2026): its own Ask Lilia credits a month in place of the plan's, until that
        // year ends; every reader of the caps (the quota, the meter, the charge) sees the same number.
        var caps = userPlan.Plan.Caps.RootElement;
        var promotion = userPlan.AiCreditsPerMonth is not null && (userPlan.AiCreditsUntil is null || userPlan.AiCreditsUntil > now);
        if (promotion) caps = WithCap(caps, "aiCreditsPerMonth", userPlan.AiCreditsPerMonth!.Value);
        return new ActivePlanDto(
            userPlan.Plan.Id, userPlan.Plan.Slug, userPlan.Plan.DisplayName,
            caps, userPlan.Plan.Features.RootElement,
            userPlan.Status, userPlan.CurrentPeriodEnd, userPlan.CancelAtPeriodEnd,
            EndsAt: userPlan.EndsAt, Pass: ProPasses.IsPass(userPlan), Promotion: promotion);
    }

    /// <summary>The caps with one key set to a number.</summary>
    private static JsonElement WithCap(JsonElement caps, string key, int value)
    {
        var node = caps.ValueKind == JsonValueKind.Object
            ? System.Text.Json.Nodes.JsonNode.Parse(caps.GetRawText()) as System.Text.Json.Nodes.JsonObject
            : null;
        node ??= new System.Text.Json.Nodes.JsonObject();
        node[key] = value;
        return JsonSerializer.SerializeToElement(node);
    }

    public async Task EnsureQuotaAsync(string userId, QuotaResource resource, int delta = 1, CancellationToken ct = default)
    {
        // Staff (the owner's account) hold Beta for its features but no limit at all: not documents,
        // and not Ask Lilia, whose Beta allowance would otherwise stop the owner's own use.
        if (IsStaff(userId)) return;
        var plan = await GetActivePlanAsync(userId, ct);
        if (resource == QuotaResource.AiCredits && AiComingSoonFor(plan))
            throw new QuotaExceededException("aiComingSoon", 0, 0, null, ComingSoonMessage);
        if (plan is null) return; // No plan data at all — fail open (logged elsewhere).

        var (capKey, used, resetsAt) = resource switch
        {
            QuotaResource.Documents         => ("maxDocs",           await CountDocsAsync(userId, ct),         (DateTime?)null),
            QuotaResource.ImportsPerMonth   => ("maxImportsPerMonth", await CountImportsThisMonthAsync(userId, ct), NextMonthStart()),
            QuotaResource.AiCredits         => ("aiCreditsPerMonth", await GetAiCreditsSpentThisMonthAsync(userId, ct), NextMonthStart()),
            QuotaResource.WordExportsPerMonth => (WordExportsCap, await CountWordExportsThisMonthAsync(userId, ct), NextMonthStart()),
            QuotaResource.TeamSeats         => ("maxTeamSeats",      await CountTeamSeatsAsync(userId, ct),    (DateTime?)null),
            _ => throw new ArgumentOutOfRangeException(nameof(resource)),
        };

        var cap = ReadCap(plan.Caps, capKey, capKey == WordExportsCap ? -1 : 0);
        if (resource == QuotaResource.AiCredits && cap > 0)
            cap += await AskCarryAsync(userId, cap, ct);
        // Bought credits (AskCreditPack, 29 Nov 2026) are used once the month's allowance is: with some left, Ask Lilia
        // stays open, and the free accounts' shared budget doesn't apply (this author paid for them).
        var bought = resource == QuotaResource.AiCredits ? await GetAskPackBalanceAsync(userId, ct) : 0;
        if (cap >= 0 && used + delta > cap && bought <= 0)           // -1 = unlimited
            throw new QuotaExceededException(capKey, cap, used, resetsAt, QuotaMessage(capKey, cap, resetsAt));
        if (resource == QuotaResource.AiCredits)
            await EnsureSiteAiBudgetAsync(bought > 0 ? "paid-by-pack" : plan.Slug, ct);
    }

    /// <summary>
    /// The site's monthly AI budget (4 Nov 2026). Lilia launches on a fixed prepaid amount of AI, paid
    /// before any subscription pays out, so this month's spend for everyone stops at
    /// <c>AI:MonthlyBudgetUsd</c>, and free accounts' share of it at <c>AI:FreeMonthlyBudgetUsd</c>: free use
    /// can't eat what paying authors need. 0 or unset is no cap. Spend is the ledger's credits at
    /// <see cref="AiArchitectPricing.UsdPerCredit"/>, which track the model prices. Staff never reach here.
    /// </summary>
    private async Task EnsureSiteAiBudgetAsync(string planSlug, CancellationToken ct)
    {
        if (_siteBudgetUsd <= 0 && _freeBudgetUsd <= 0) return;
        var monthStart = MonthStart();
        var spends = _context.AiCreditLedger.AsNoTracking().Where(l => l.Reason == "spend" && l.CreatedAt >= monthStart);

        if (_siteBudgetUsd > 0)
        {
            var all = -(await spends.SumAsync(l => (int?)l.Delta, ct) ?? 0);
            if (AiArchitectPricing.CreditsToUsd(all) >= _siteBudgetUsd)
                throw new QuotaExceededException("aiSiteBudget", AiArchitectPricing.UsdToCredits(_siteBudgetUsd), all, NextMonthStart(),
                    QuotaMessage("aiSiteBudget", 0, NextMonthStart()));
        }

        if (_freeBudgetUsd > 0 && planSlug == "free")
        {
            // Free is "no active paid plan": the same rule GetActivePlanAsync falls back on.
            var now = DateTime.UtcNow;
            var paid = _context.UserPlans.Where(p => p.Status == "active"
                    && (p.EndsAt == null || p.EndsAt > now || p.ExternalRef == null || !p.ExternalRef.StartsWith("cs_")) && p.Plan!.Slug != "free")
                .Select(p => p.UserId);
            var staff = _options.StaffUserIds;
            var free = -(await spends.Where(l => !paid.Contains(l.UserId) && !staff.Contains(l.UserId))
                .SumAsync(l => (int?)l.Delta, ct) ?? 0);
            if (AiArchitectPricing.CreditsToUsd(free) >= _freeBudgetUsd)
                throw new QuotaExceededException("aiFreePool", AiArchitectPricing.UsdToCredits(_freeBudgetUsd), free, NextMonthStart(),
                    QuotaMessage("aiFreePool", 0, NextMonthStart()));
        }
    }

    private static DateTime MonthStart() => new(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);

    public async Task EnsureCanCreateDocumentAsync(string userId, CancellationToken ct = default)
    {
        if (_options.Enforce) await EnsureQuotaAsync(userId, QuotaResource.Documents, 1, ct);
    }

    public async Task EnsureCanImportAsync(string userId, CancellationToken ct = default)
    {
        if (!_options.Enforce) return;
        await EnsureQuotaAsync(userId, QuotaResource.ImportsPerMonth, 1, ct);
        await EnsureQuotaAsync(userId, QuotaResource.Documents, 1, ct);
    }

    /// <summary>
    /// The plans' Word exports a month (the owner, 4 Dec 2026). A plan without the key has no limit: Word was never
    /// limited before, so a plan made later without it isn't suddenly refused.
    /// </summary>
    internal const string WordExportsCap = "wordExportsPerMonth";

    /// <summary>
    /// One wallet (the owner, 15 Dec 2026): with monthly credits on (<see cref="CreditWallet.Setting"/>) a Word export is
    /// paid from the plan's credits like every other export, at its price (Pro 20; not on Free), so the Word exports a
    /// month no longer refuse it. The cap stays in the plans' data, unused, for the day the switch is turned off.
    /// </summary>
    private readonly bool _wallet;

    public async Task EnsureCanExportWordAsync(string userId, CancellationToken ct = default)
    {
        if (_options.Enforce && !_wallet) await EnsureQuotaAsync(userId, QuotaResource.WordExportsPerMonth, 1, ct);
    }

    public async Task<bool> HasFiniteDocumentLimitAsync(string userId, CancellationToken ct = default)
    {
        var plan = await GetActivePlanAsync(userId, ct);
        return plan is not null && ReadCap(plan.Caps, "maxDocs") >= 0;
    }

    private static readonly IReadOnlySet<Guid> NoneLocked = new HashSet<Guid>();

    /// <summary>
    /// Over the limit after a downgrade (launch redesign 4d/4e, decided 14 Oct 2026): the owner keeps as many documents
    /// editable as the plan holds, the ones they chose or else the most recently edited; the others are read-only for
    /// everyone and never deleted. Only after a downgrade: an account that has always been on Free and owns more (made
    /// before limits) is left as it is.
    /// </summary>
    public async Task<IReadOnlySet<Guid>> PlanLockedDocumentsAsync(string ownerId, CancellationToken ct = default)
    {
        if (!_options.Enforce || IsStaff(ownerId)) return NoneLocked;
        var plan = await GetActivePlanAsync(ownerId, ct);
        if (plan is null) return NoneLocked;
        var cap = ReadCap(plan.Caps, "maxDocs");
        if (cap < 0) return NoneLocked;
        var owned = await _context.Documents.AsNoTracking()
            // Lilia for Typst (12 Dec 2026, PoC 1, test copy only): its documents neither count nor get locked here.
            .Where(d => d.OwnerId == ownerId && !d.IsPlayground && !d.IsTemplate && !d.IsHelpContent && d.ExampleSlug == null
                && d.App == DocumentApps.Latex)
            .OrderByDescending(d => d.UpdatedAt).Select(d => d.Id).ToListAsync(ct);
        if (owned.Count <= cap) return NoneLocked;
        // A plan that ended: cancelled, or a 12-month pass past its end (12 Dec 2026) not yet marked so.
        var now = DateTime.UtcNow;
        var downgraded = await _context.UserPlans.AnyAsync(
            p => p.UserId == ownerId && (p.Status != "active"
                || (p.EndsAt != null && p.EndsAt <= now && p.ExternalRef != null && p.ExternalRef.StartsWith("cs_"))) && p.Plan!.Slug != "free", ct);
        if (!downgraded) return NoneLocked;
        var chosen = await _context.UserPreferences.AsNoTracking()
            .Where(p => p.UserId == ownerId).Select(p => p.EditableDocumentIds).FirstOrDefaultAsync(ct);
        var keep = (chosen ?? []).Where(owned.Contains).Distinct().Take(cap).ToList();
        foreach (var id in owned)
        {
            if (keep.Count >= cap) break;
            if (!keep.Contains(id)) keep.Add(id);
        }
        return owned.Except(keep).ToHashSet();
    }

    /// <summary>How long a choice of editable documents stands before it can be changed (4e: once a day).</summary>
    internal static readonly TimeSpan ChooseEditableEvery = TimeSpan.FromDays(1);

    public async Task<ChooseEditableResult> ChooseEditableAsync(string ownerId, IReadOnlyList<Guid> documentIds, CancellationToken ct = default)
    {
        var locked = await PlanLockedDocumentsAsync(ownerId, ct);
        if (locked.Count == 0) return new ChooseEditableResult("not_over_limit", "All your documents can be edited on your plan.");
        var plan = await GetActivePlanAsync(ownerId, ct);
        var cap = plan is null ? 0 : ReadCap(plan.Caps, "maxDocs");
        var ids = documentIds.Distinct().ToList();
        if (ids.Count != cap)
            return new ChooseEditableResult("wrong_count", $"Choose exactly {cap} documents to keep editing.");
        var owned = await _context.Documents.AsNoTracking()
            .Where(d => d.OwnerId == ownerId && ids.Contains(d.Id)).Select(d => d.Id).CountAsync(ct);
        if (owned != ids.Count) return new ChooseEditableResult("not_yours", "Choose documents you own.");
        var prefs = await _context.UserPreferences.FirstOrDefaultAsync(p => p.UserId == ownerId, ct);
        var now = DateTime.UtcNow;
        if (prefs?.EditableChosenAt is { } at && at + ChooseEditableEvery > now)
            return new ChooseEditableResult("once_a_day", "You can change which documents you edit once a day.", at + ChooseEditableEvery);
        if (prefs is null)
        {
            prefs = new UserPreferences { UserId = ownerId };
            _context.UserPreferences.Add(prefs);
        }
        prefs.EditableDocumentIds = ids;
        prefs.EditableChosenAt = now;
        prefs.UpdatedAt = now;
        await _context.SaveChangesAsync(ct);
        return new ChooseEditableResult(null);
    }

    public async Task<PlanUsageDto?> GetUsageAsync(string userId, CancellationToken ct = default)
    {
        var plan = await GetActivePlanAsync(userId, ct);
        if (plan is null) return null;
        var askCap = IsStaff(userId) ? -1 : ReadCap(plan.Caps, "aiCreditsPerMonth");
        var askSpent = await GetAiCreditsSpentThisMonthAsync(userId, ct);
        if (askCap > 0) askCap += await AskCarryAsync(userId, askCap, ct);
        return new PlanUsageDto(
            Enforced: _options.Enforce,
            Plan: new PlanNameDto(plan.Slug, plan.DisplayName),
            Documents: new PlanMeterDto(await CountDocsAsync(userId, ct), ReadCap(plan.Caps, "maxDocs"), null),
            Imports: new PlanMeterDto(await CountImportsThisMonthAsync(userId, ct), ReadCap(plan.Caps, "maxImportsPerMonth"), NextMonthStart()),
            // Ask Lilia is an allowance, never a balance (design rule): only how far through it you are.
            Ask: new PlanAllowanceDto(
                askCap < 0 ? 0 : askCap == 0 ? 1 : Math.Min(1.0, (double)askSpent / askCap),
                Unlimited: askCap < 0,
                ResetsAt: NextMonthStart(),
                Enforced: _aiEnforced,
                ComingSoon: AiComingSoonFor(plan) && !IsStaff(userId),
                Bought: await GetAskPackBalanceAsync(userId, ct),
                BoughtExpiresAt: await AskPackExpiryAsync(userId, ct)),
            ReadOnly: await ReadOnlyAsync(userId, plan, ct),
            // Staff aren't limited (PdfPagesLeftThisMonthAsync), so their meter says unlimited too: on 21 Nov 2026 the owner's
            // account showed "0 of 100 PDF pages left" and "See plans" after the launch bot's bulk-import tests.
            PdfPages: new PlanMeterDto(await PdfPagesThisMonthAsync(userId, ct), IsStaff(userId) ? -1 : ReadCap(plan.Caps, "pdfPagesPerMonth"), NextMonthStart()),
            // Word exports (4 Dec 2026): staff have no limit, so their meter says unlimited, as for PDF pages.
            WordExports: new PlanMeterDto(await CountWordExportsThisMonthAsync(userId, ct),
                IsStaff(userId) ? -1 : ReadCap(plan.Caps, WordExportsCap, -1), NextMonthStart()),
            // Pro for 12 months (12 Dec 2026): when it ends; it doesn't renew by itself.
            Pass: plan.Pass && plan.EndsAt is { } end && !IsStaff(userId) ? new PlanPassDto(end, plan.Promotion) : null);
    }

    private async Task<PlanReadOnlyDto?> ReadOnlyAsync(string userId, ActivePlanDto plan, CancellationToken ct)
    {
        var locked = await PlanLockedDocumentsAsync(userId, ct);
        if (locked.Count == 0) return null;
        var chosenAt = await _context.UserPreferences.AsNoTracking()
            .Where(p => p.UserId == userId).Select(p => p.EditableChosenAt).FirstOrDefaultAsync(ct);
        var again = chosenAt is { } at && at + ChooseEditableEvery > DateTime.UtcNow ? at + ChooseEditableEvery : (DateTime?)null;
        return new PlanReadOnlyDto(locked.Count, ReadCap(plan.Caps, "maxDocs"), again);
    }

    private static string QuotaMessage(string capKey, int cap, DateTime? resetsAt) => capKey switch
    {
        // One wording for the editor and the connector (7 Dec 2026, launch-bot #312): "1 documents" read wrong once Free
        // held one, and "upgrade" is a promotion the ChatGPT app rules don't allow; the plans page link follows on the connector.
        "maxDocs" => $"Your plan holds {(cap == 1 ? "1 document" : $"{cap} documents")}. Move one to the Trash to start another; Lilia Pro has no document limit.",
        "maxImportsPerMonth" => $"Your plan includes {cap} imports a month; the next one is available on {resetsAt:d MMMM}.",
        WordExportsCap => $"Your plan includes {cap} Word exports a month; the next one is available on {resetsAt:d MMMM}. "
            + "PDF, LaTeX, HTML and Markdown exports have no limit, and Pro has no limit on Word.",
        "aiCreditsPerMonth" => $"This month's Ask Lilia allowance is used; it renews on {resetsAt:d MMMM}.",
        "aiSiteBudget" => $"Lilia's AI is resting until {resetsAt:d MMMM}: this month's AI is used up. Everything else works as usual.",
        "aiFreePool" => $"The free plan's AI is used up for this month; it's back on {resetsAt:d MMMM}. Pro includes Ask Lilia every month.",
        _ => $"Your plan's limit for {capKey} is reached.",
    };

    public async Task<bool> HasFeatureAsync(string userId, string featureKey, CancellationToken ct = default)
    {
        var plan = await GetActivePlanAsync(userId, ct);
        if (plan is null) return false;
        if (plan.Features.ValueKind != JsonValueKind.Array) return false;
        foreach (var f in plan.Features.EnumerateArray())
        {
            if (f.ValueKind == JsonValueKind.String && f.GetString() == featureKey) return true;
        }
        return false;
    }

    public async Task<int> GetAiCreditBalanceAsync(string userId, CancellationToken ct = default)
    {
        var sum = await _context.AiCreditLedger
            .AsNoTracking()
            .Where(l => l.UserId == userId)
            .SumAsync(l => (int?)l.Delta, ct);
        return sum ?? 0;
    }

    public async Task RecordAiSpendAsync(string userId, int tokensUsed, Guid aiRequestId, CancellationToken ct = default)
    {
        // 1 credit ≈ 1000 tokens. Ceiling so a 1-token call still spends 1.
        var credits = Math.Max(1, (tokensUsed + 999) / 1000);
        await ChargeAsync(userId, credits, $"{tokensUsed} tokens", aiRequestId, ct);
    }

    // ── Bought credits (AskCreditPack, 29 Nov 2026) ───────────────────

    public async Task<int> GetAskPackBalanceAsync(string userId, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        return await _context.AskCreditPacks.AsNoTracking().Where(p => p.UserId == userId && p.ExpiresAt > now)
            .SumAsync(p => (int?)(p.Credits - p.Used), ct) ?? 0;
    }

    /// <summary>When the bought credits that expire first do; null with none left.</summary>
    private async Task<DateTime?> AskPackExpiryAsync(string userId, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        return await _context.AskCreditPacks.AsNoTracking().Where(p => p.UserId == userId && p.ExpiresAt > now && p.Used < p.Credits)
            .OrderBy(p => p.ExpiresAt).Select(p => (DateTime?)p.ExpiresAt).FirstOrDefaultAsync(ct);
    }

    /// <summary>
    /// Writes a spend of <paramref name="credits"/>: against the month's allowance while it lasts ("spend"), then
    /// against bought credits ("pack": the pack that expires first, first), and past both as "spend" again (a turn
    /// that went over, as before packs existed). The month's meter and the site's budgets count "spend" rows only.
    /// </summary>
    private async Task ChargeAsync(string userId, int credits, string note, Guid? aiRequestId, CancellationToken ct)
    {
        if (credits <= 0) return;
        var fromPack = 0;
        if (!IsStaff(userId))
        {
            var now = DateTime.UtcNow;
            var packs = await _context.AskCreditPacks.Where(p => p.UserId == userId && p.ExpiresAt > now && p.Used < p.Credits)
                .OrderBy(p => p.ExpiresAt).ThenBy(p => p.CreatedAt).ToListAsync(ct);
            if (packs.Count > 0)
            {
                var plan = await GetActivePlanAsync(userId, ct);
                var cap = plan is null ? -1 : ReadCap(plan.Caps, "aiCreditsPerMonth");
                if (cap > 0) cap += await AskCarryAsync(userId, cap, ct);
                if (cap >= 0)
                {
                    var room = Math.Max(0, cap - await GetAiCreditsSpentThisMonthAsync(userId, ct));
                    var over = Math.Max(0, credits - room);
                    foreach (var pack in packs)
                    {
                        if (over == 0) break;
                        var take = Math.Min(over, pack.Credits - pack.Used);
                        pack.Used += take;
                        fromPack += take;
                        over -= take;
                    }
                }
            }
        }
        if (note.Length > 500) note = note[..500];
        if (credits - fromPack > 0)
            _context.AiCreditLedger.Add(new AiCreditLedger
            {
                Id = Guid.NewGuid(), UserId = userId, Delta = -(credits - fromPack), Reason = "spend",
                AiRequestId = aiRequestId, Note = note, CreatedAt = DateTime.UtcNow,
            });
        if (fromPack > 0)
            _context.AiCreditLedger.Add(new AiCreditLedger
            {
                Id = Guid.NewGuid(), UserId = userId, Delta = -fromPack, Reason = "pack",
                AiRequestId = aiRequestId, Note = note, CreatedAt = DateTime.UtcNow,
            });
        await _context.SaveChangesAsync(ct);
    }

    public Task<int> RecordAiSpendAsync(string userId, string modelId, int inputTokens, int outputTokens, Guid aiRequestId, CancellationToken ct = default) =>
        RecordAiSpendAsync(userId, modelId, new AiTokenUse(inputTokens, outputTokens), aiRequestId, ct);

    public async Task<int> RecordAiSpendAsync(string userId, string modelId, AiTokenUse use, Guid? aiRequestId, CancellationToken ct = default)
    {
        var credits = _aiCatalog.CreditsFor(modelId, use);
        var (inputTokens, outputTokens) = (use.Input, use.Output);
        // The cache part only when there is one, so earlier rows and uncached calls read as before.
        await ChargeAsync(userId, credits, use.CacheWrite + use.CacheRead > 0
            ? $"{modelId}: {inputTokens}+{outputTokens} tok (cache write {use.CacheWrite}, read {use.CacheRead})"
            : $"{modelId}: {inputTokens}+{outputTokens} tok", aiRequestId, ct);
        return credits;
    }

    public async Task RecordAiSurchargeAsync(string userId, int credits, string note, Guid aiRequestId, CancellationToken ct = default)
    {
        if (credits <= 0) return;
        await ChargeAsync(userId, credits, note ?? string.Empty, aiRequestId, ct);
    }

    /// <summary>Total credits consumed (sum of spend magnitudes) for a user.</summary>
    public async Task<int> GetAiCreditsConsumedAsync(string userId, CancellationToken ct = default)
    {
        var spent = await _context.AiCreditLedger
            .AsNoTracking()
            .Where(l => l.UserId == userId && l.Reason == "spend")
            .SumAsync(l => (int?)l.Delta, ct);
        return -(spent ?? 0);
    }

    // ── Helpers ──────────────────────────────────────────────────────

    private Task<int> CountDocsAsync(string userId, CancellationToken ct) =>
        // Documents you own. Not playground sandboxes, templates or help articles; documents in
        // the Trash are filtered out by the query filter, and documents shared with you aren't yours.
        // Nor a blog example's copy (29 Nov 2026): at most one per example, by the unique index on (owner, slug).
        _context.Documents.AsNoTracking().CountAsync(
            d => d.OwnerId == userId && !d.IsPlayground && !d.IsTemplate && !d.IsHelpContent && d.ExampleSlug == null
                && d.App == DocumentApps.Latex, ct); // Lilia for Typst (12 Dec 2026): not counted

    /// <summary>
    /// The Ask Lilia credits last months left for this one (<see cref="AskRollover"/>). Only months since the current
    /// plan started count, or since the last plan ended for an account back on Free (a cancelled plan's credits are lost),
    /// and none before the account was made.
    /// </summary>
    private async Task<int> AskCarryAsync(string userId, int allowance, CancellationToken ct)
    {
        var monthStart = MonthStart();
        var from = monthStart.AddMonths(-AskRollover.LookBackMonths);
        var plans = await _context.UserPlans.AsNoTracking().Where(p => p.UserId == userId)
            .Select(p => new { p.Status, p.StartedAt, p.EndsAt, p.UpdatedAt, p.ExternalRef }).ToListAsync(ct);
        var active = plans.Where(p => p.Status == "active"
                && (p.EndsAt == null || p.EndsAt > DateTime.UtcNow || p.ExternalRef?.StartsWith("cs_", StringComparison.Ordinal) != true))
            .OrderByDescending(p => p.StartedAt).FirstOrDefault();
        DateTime? since = active is not null ? active.StartedAt
            : plans.Count > 0 ? plans.Max(p => p.EndsAt ?? p.UpdatedAt) : null;
        // Nor before the account existed: a new account's empty past months left nothing unused.
        var joined = await _context.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => (DateTime?)u.CreatedAt).FirstOrDefaultAsync(ct);
        if (joined is { } j && (since is null || j > since)) since = j;
        if (since is { } s && s > from) from = s;
        if (from >= monthStart) return 0;

        var first = new DateTime(from.Year, from.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var months = (monthStart.Year - first.Year) * 12 + monthStart.Month - first.Month;
        var spent = new int[months];
        var spends = await _context.AiCreditLedger.AsNoTracking()
            .Where(l => l.UserId == userId && l.Reason == "spend" && l.CreatedAt >= from && l.CreatedAt < monthStart)
            .Select(l => new { l.CreatedAt, l.Delta }).ToListAsync(ct);
        foreach (var x in spends)
            spent[(x.CreatedAt.Year - first.Year) * 12 + x.CreatedAt.Month - first.Month] += -x.Delta;
        return AskRollover.Carry(allowance, spent);
    }

    private async Task<int> GetAiCreditsSpentThisMonthAsync(string userId, CancellationToken ct)
    {
        var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        var spent = await _context.AiCreditLedger.AsNoTracking()
            .Where(l => l.UserId == userId && l.Reason == "spend" && l.CreatedAt >= monthStart)
            .SumAsync(l => (int?)l.Delta, ct);
        return -(spent ?? 0);
    }

    private Task<int> CountImportsThisMonthAsync(string userId, CancellationToken ct)
    {
        var monthStart = new DateTime(DateTime.UtcNow.Year, DateTime.UtcNow.Month, 1, 0, 0, 0, DateTimeKind.Utc);
        return _context.Jobs.AsNoTracking()
            // A refused or failed import made nothing, so it doesn't use the month's imports (launch-bot, 23 Nov 2026: a
            // damaged zip refused three times counted three).
            .CountAsync(j => j.UserId == userId && j.JobType == "IMPORT" && j.CreatedAt >= monthStart
                && j.Status != JobStatus.Failed && j.Status != JobStatus.Cancelled, ct);
    }

    /// <summary>
    /// Word files this account took this calendar month (UTC): every .docx export is an operation with its format
    /// (<see cref="OperationLog"/>), from the export screens or the connector's link.
    /// </summary>
    private Task<int> CountWordExportsThisMonthAsync(string userId, CancellationToken ct)
    {
        var start = MonthStart();
        return _context.Operations.AsNoTracking()
            .CountAsync(o => o.UserId == userId && o.Format == "docx" && o.Kind.StartsWith("export.") && o.CreatedAt >= start, ct);
    }

    private readonly Lilia.Api.Directories.ITeamDirectory _teams;

    private Task<int> CountTeamSeatsAsync(string userId, CancellationToken ct) => _teams.SeatsOwnedByAsync(userId, ct);

    private static int ReadCap(JsonElement caps, string key, int missing = 0)
    {
        if (caps.ValueKind != JsonValueKind.Object) return missing;
        if (!caps.TryGetProperty(key, out var v)) return missing;
        return v.ValueKind == JsonValueKind.Number ? v.GetInt32() : missing;
    }

    private static DateTime NextMonthStart()
    {
        var now = DateTime.UtcNow;
        var month = now.Month == 12 ? 1 : now.Month + 1;
        var year = now.Month == 12 ? now.Year + 1 : now.Year;
        return new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc);
    }
}
