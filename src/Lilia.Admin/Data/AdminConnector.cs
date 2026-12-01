using System.Text.Json;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>A kind of connector operation over the period: how many and the points they weighed.</summary>
public sealed record ConnectorKindUse(string Kind, int Actions, int Points);

/// <summary>An operation pack bought (or refunded or adjusted): when, how many operations, and the note.</summary>
public sealed record ConnectorPackRow(DateTime At, int Operations, string Reason, string? Note);

/// <summary>
/// One account's connector use. <paramref name="DailyCap"/> is null when the account has no daily limit (a plan at -1 or
/// without the cap, or staff).
/// </summary>
public sealed record ConnectorUse(
    int Today, int? DailyCap, string Plan, bool Staff, int Actions30d, int Points30d, IReadOnlyList<ConnectorKindUse> ByKind,
    DateTime? First, DateTime? Last, int PackBalance, IReadOnlyList<ConnectorPackRow> Packs);

/// <summary>
/// The account page's "Connector use" (the owner, 1 Dec 2026): today's actions against the plan's daily allowance, the last
/// 30 days by kind, first and last use, and operation packs. Counted from the operations log (<c>operations</c>,
/// <c>source = 'connector'</c>), which records every connector call that succeeded with its kind; help calls are left
/// out, as <c>ConnectorAllowance</c> leaves them out. The live counter the API enforces is in Redis and can differ a
/// little: it also counts <c>export_document</c> calls (the log records the download instead) and a PDF import's pages,
/// and leaves out <c>whoami</c>. Connector actions are Lilia's own allowance and never use Ask Lilia credits.
/// </summary>
public sealed class AdminConnector(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock, IConfiguration? configuration = null)
{
    public const string CapKey = "mcpActionsPerDay";

    /// <summary>The kinds always listed, even at 0, in this order; any other kind used is listed after them.</summary>
    public static readonly string[] Kinds = ["read", "check", "import", "export.pdf", "export.file", "edit.small", "document.write", "document.create"];

    private readonly TestAccountRule _rule = new(configuration);

    public async Task<ConnectorUse> UseAsync(string userId, CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var midnight = now.Date;
        var since = now.AddDays(-30);
        var ops = db.Operations.AsNoTracking().Where(o => o.UserId == userId && o.Source == "connector" && o.Kind != "help");

        var today = await ops.CountAsync(o => o.CreatedAt >= midnight, ct);
        var byKind = await ops.Where(o => o.CreatedAt >= since).GroupBy(o => o.Kind)
            .Select(g => new { Kind = g.Key, Actions = g.Count(), Points = g.Sum(o => o.Points) }).ToListAsync(ct);
        var first = await ops.MinAsync(o => (DateTime?)o.CreatedAt, ct);
        var last = await ops.MaxAsync(o => (DateTime?)o.CreatedAt, ct);

        var kinds = Kinds.Select(k => byKind.FirstOrDefault(b => b.Kind == k) is { } b ? new ConnectorKindUse(k, b.Actions, b.Points) : new ConnectorKindUse(k, 0, 0))
            .Concat(byKind.Where(b => !Kinds.Contains(b.Kind)).OrderBy(b => b.Kind).Select(b => new ConnectorKindUse(b.Kind, b.Actions, b.Points)))
            .ToList();

        var staff = _rule.StaffIds.Contains(userId, StringComparer.Ordinal);
        // The plan as the API finds it: the latest active one, else Free.
        var plan = await db.UserPlans.AsNoTracking().Where(p => p.UserId == userId && p.Status == "active")
            .OrderByDescending(p => p.StartedAt).Select(p => p.Plan).FirstOrDefaultAsync(ct)
            ?? await db.Plans.AsNoTracking().FirstOrDefaultAsync(p => p.Slug == "free", ct);
        var cap = staff ? null : ReadCap(plan?.Caps);

        var credits = db.OperationCredits.AsNoTracking().Where(c => c.UserId == userId);
        var balance = await credits.SumAsync(c => (int?)c.Delta, ct) ?? 0;
        var packs = await credits.Where(c => c.Reason != "spend").OrderByDescending(c => c.CreatedAt).Take(20)
            .Select(c => new ConnectorPackRow(c.CreatedAt, c.Delta, c.Reason, c.Note)).ToListAsync(ct);

        return new ConnectorUse(today, cap, plan?.Slug ?? "free", staff, kinds.Sum(k => k.Actions), kinds.Sum(k => k.Points), kinds,
            first, last, balance, packs);
    }

    /// <summary>The plan's daily allowance: null for no limit (-1, missing, or not a number).</summary>
    public static int? ReadCap(JsonDocument? caps) =>
        caps is not null && caps.RootElement.ValueKind == JsonValueKind.Object
            && caps.RootElement.TryGetProperty(CapKey, out var v) && v.ValueKind == JsonValueKind.Number && v.GetInt32() >= 0
            ? v.GetInt32() : null;
}
