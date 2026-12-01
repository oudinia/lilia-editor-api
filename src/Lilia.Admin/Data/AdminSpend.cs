using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>One path's share of the spend: what it cost and how many model requests it made.</summary>
public sealed record SpendPath(string Path, decimal Usd, int Requests);

/// <summary>An account's spend on our key, and whether it is a real, test or staff account.</summary>
public sealed record SpendAccount(string UserId, string? Email, string Kind, decimal Usd, int Requests);

/// <summary>
/// What Lilia's own Anthropic key was charged over a period, from the database. <paramref name="EstimatedUsd"/> is the
/// part priced from tokens (rows written before a path stored its cost) or from credits (editor quick actions before
/// they wrote a row); the rest is the cost each request stored at list prices.
/// </summary>
public sealed record KeySpend(
    DateTime Since, decimal TotalUsd, decimal RealUsd, decimal TestUsd, decimal StaffUsd,
    IReadOnlyList<SpendPath> ByPath, IReadOnlyList<SpendAccount> Top, int Requests, decimal EstimatedUsd);

/// <summary>
/// "Anthropic spend (our key)" (the owner, 1 Dec 2026: "everything charged to our Anthropic API key must be measured,
/// from every path, and we must see the total"). Every model call the API makes writes an <c>ai_requests</c> row with its
/// cost at Anthropic's list prices (<c>cost_usd</c>); this sums them by path and by account.
///
/// <list type="bullet">
/// <item>A row without a cost (the AI Architect and the structure hints before 1 Dec 2026) is priced from its tokens at
/// the catalog's rates (<c>ai_models</c>: credits per 1,000 tokens × the credit's worth, which are the list prices),
/// cache writes at 1.25× and reads at 0.1× the input rate, as the API prices them.</item>
/// <item>The editor's quick actions wrote no row before 1 Dec 2026, only a credit debit without a request id: those
/// debits count at the credit's worth.</item>
/// <item>Not here: the test copy (same key, its own local database) and anything run by hand with the key (the maths
/// bake-off script). The Anthropic Console's total includes them.</item>
/// </list>
/// Real, test and staff follow <see cref="TestAccountRule"/>, staff first (staff accounts are also test accounts).
/// </summary>
public sealed class AdminSpend(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock, IConfiguration? configuration = null)
{
    /// <summary>A credit's worth, as the API prices them (<c>AiArchitectPricing.UsdPerCredit</c>).</summary>
    public const decimal UsdPerCredit = 0.006m;

    public const string AskChat = "Ask Lilia chat", Outlines = "Outlines (AI Architect)", Figures = "Figures",
        Maths = "Maths from a photo", QuickActions = "Editor quick actions", Hints = "Structure hints", Other = "Other";

    /// <summary>The paths in the order the console lists them.</summary>
    public static readonly string[] Paths = [AskChat, Outlines, Figures, Maths, QuickActions, Hints, Other];

    private readonly TestAccountRule _rule = new(configuration);

    /// <summary>Which path a request came from, by its skill and purpose (what each caller writes).</summary>
    public static string PathOf(string? skill, string purpose) => skill switch
    {
        "lilia-figure" => Figures,
        "lilia-equation" => Maths,
        { } s when s.StartsWith("editor:", StringComparison.Ordinal) => QuickActions,
        { Length: > 0 } => AskChat,
        _ => purpose switch
        {
            "expand_outline" => Outlines,
            "review_finding" => Hints,
            _ => Other,
        },
    };

    /// <summary>A request's cost from its tokens at a rate in USD per input and output token.</summary>
    public static decimal FromTokens(long prompt, long output, long cacheRead, long cacheWrite, decimal inPerToken, decimal outPerToken)
    {
        var uncached = Math.Max(0, prompt - cacheRead - cacheWrite);
        return (uncached + cacheWrite * 1.25m + cacheRead * 0.1m) * inPerToken + output * outPerToken;
    }

    /// <summary>The spend of the last <paramref name="days"/> days, everyone or one account.</summary>
    public Task<KeySpend> LastDaysAsync(int days = 30, string? userId = null, CancellationToken ct = default) =>
        SinceAsync(clock.GetUtcNow().UtcDateTime.AddDays(-days), userId, ct: ct);

    public async Task<KeySpend> SinceAsync(DateTime since, string? userId = null, int top = 5, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var requests = db.AiRequests.AsNoTracking().Where(r => r.CreatedAt >= since);
        if (userId is not null) requests = requests.Where(r => r.UserId == userId);
        var groups = await requests
            .GroupBy(r => new { r.UserId, r.Skill, r.Purpose, r.Model, Priced = r.CostUsd != null })
            .Select(g => new
            {
                g.Key.UserId, g.Key.Skill, g.Key.Purpose, g.Key.Model, g.Key.Priced, Requests = g.Count(),
                Usd = g.Sum(r => r.CostUsd ?? 0m),
                Prompt = g.Sum(r => (long)r.PromptTokens), Output = g.Sum(r => (long)r.CompletionTokens),
                CacheRead = g.Sum(r => (long)r.CacheReadTokens), CacheWrite = g.Sum(r => (long)r.CacheWriteTokens),
            }).ToListAsync(ct);

        // The catalog's rates, for rows without a cost; an unknown model at the default model's.
        var catalog = await db.AiModels.AsNoTracking()
            .Select(m => new { m.Id, m.CreditInPerKTok, m.CreditOutPerKTok, m.IsDefault }).ToListAsync(ct);
        var fallback = catalog.FirstOrDefault(m => m.IsDefault);
        (decimal In, decimal Out) Rate(string model)
        {
            var m = catalog.FirstOrDefault(c => c.Id == model) ?? fallback;
            // No catalog at all: Sonnet's list price, $2 / $10 per million tokens.
            return m is null ? (0.000002m, 0.00001m) : (m.CreditInPerKTok * UsdPerCredit / 1000m, m.CreditOutPerKTok * UsdPerCredit / 1000m);
        }

        var lines = groups.Select(g =>
        {
            var (inRate, outRate) = Rate(g.Model);
            var usd = g.Priced ? g.Usd : FromTokens(g.Prompt, g.Output, g.CacheRead, g.CacheWrite, inRate, outRate);
            return (g.UserId, Path: PathOf(g.Skill, g.Purpose), Usd: usd, g.Requests, Estimated: g.Priced ? 0m : usd);
        }).ToList();

        // Quick actions before they wrote a row: their debits, without a request id, at the credit's worth.
        var ledger = db.AiCreditLedger.AsNoTracking()
            .Where(l => l.CreatedAt >= since && l.AiRequestId == null && (l.Reason == "spend" || l.Reason == "pack") && l.Delta < 0);
        if (userId is not null) ledger = ledger.Where(l => l.UserId == userId);
        foreach (var l in await ledger.GroupBy(l => l.UserId).Select(g => new { UserId = g.Key, Credits = -g.Sum(l => l.Delta), Count = g.Count() }).ToListAsync(ct))
        {
            var usd = l.Credits * UsdPerCredit;
            lines.Add((l.UserId, QuickActions, usd, l.Count, usd));
        }

        var staff = _rule.StaffIds.ToHashSet(StringComparer.Ordinal);
        var testIds = await _rule.TestIdsAsync(db, ct);
        string KindOf(string id) => staff.Contains(id) ? "staff" : testIds.Contains(id) ? "test" : "real";

        var byAccount = lines.GroupBy(l => l.UserId)
            .Select(g => new { UserId = g.Key, Usd = g.Sum(l => l.Usd), Requests = g.Sum(l => l.Requests) })
            .OrderByDescending(a => a.Usd).ToList();
        var topIds = byAccount.Take(top).Select(a => a.UserId).ToList();
        var emails = await db.Users.AsNoTracking().Where(u => topIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.Email, ct);

        decimal Sum(string kind) => byAccount.Where(a => KindOf(a.UserId) == kind).Sum(a => a.Usd);
        return new KeySpend(
            since,
            TotalUsd: lines.Sum(l => l.Usd),
            RealUsd: Sum("real"), TestUsd: Sum("test"), StaffUsd: Sum("staff"),
            ByPath: Paths.Select(p => new SpendPath(p, lines.Where(l => l.Path == p).Sum(l => l.Usd), lines.Where(l => l.Path == p).Sum(l => l.Requests)))
                .Where(p => p.Requests > 0).ToList(),
            Top: byAccount.Take(top).Select(a => new SpendAccount(a.UserId, emails.GetValueOrDefault(a.UserId), KindOf(a.UserId), a.Usd, a.Requests)).ToList(),
            Requests: lines.Sum(l => l.Requests),
            EstimatedUsd: lines.Sum(l => l.Estimated));
    }

    /// <summary>Dollars as the console shows them: cents, and four places under a cent so a small spend isn't $0.00.</summary>
    public static string Usd(decimal d) =>
        d.ToString(d is > 0 and < 0.01m ? "$0.0000" : "$0.00", System.Globalization.CultureInfo.InvariantCulture);
}
