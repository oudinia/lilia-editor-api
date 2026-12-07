using System.Text.Json;
using System.Text.Json.Nodes;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>
/// One editable number of a plan's caps. <paramref name="Nested"/>: it lives in <c>caps.creditPoints</c> (points per
/// action) rather than at the top of <c>caps</c>. <paramref name="NoneLabel"/>: what -1 means for this key ("No limit",
/// "Not on this plan"); null when -1 isn't allowed (a size, at least <paramref name="Min"/>).
/// </summary>
public sealed record CreditField(string Key, string Label, string Group, bool Nested, string? NoneLabel, int Min = -1);

/// <summary>A plan's column: its values by key, null where the key is missing (the API's built-in default).</summary>
public sealed record CreditPlan(string Slug, string Name, IReadOnlyDictionary<string, int?> Values);

/// <summary>
/// Connector credit rules by plan (the owner, 7 Dec 2026, launch-bot #312): the numbers the API reads from each plan's
/// <c>caps</c> jsonb, editable without a deploy. A save writes only the keys that changed (load, change those keys,
/// save: every other cap key stays as it was) and is logged in admin_actions with the before and after.
/// The points per action live in <c>caps.creditPoints</c> under the keys below, dots included ("export.pdf").
/// </summary>
public sealed class AdminCredits(IDbContextFactory<LiliaDbContext> factory, TimeProvider clock)
{
    public const string PointsKey = "creditPoints";
    private const string NoLimit = "No limit";
    private const string NotOnPlan = "Not on this plan";

    public static readonly IReadOnlyList<CreditField> Fields =
    [
        new("mcpCreditsPerMonth", "Connector credits a month", "Plan limits", false, NoLimit),
        new("mcpActionsPerDay", "Connector actions a day (abuse guard)", "Plan limits", false, NoLimit),
        new("maxDocs", "Documents a plan can hold", "Plan limits", false, NoLimit),
        new("freePdfExportsPerDay", "Free PDF exports a day once the credits are used", "Plan limits", false, null, Min: 0),
        new("maxBlocksPerDocument", "Blocks per document", "Plan limits", false, NoLimit),
        new("maxEquationsPerDocument", "Equations per document", "Plan limits", false, NoLimit),
        new("maxFiguresTablesPerDocument", "Figures and tables per document", "Plan limits", false, NoLimit),

        // 7 Dec 2026 (the owner: "all should be adjustable through the admin tool"): the plan's other limits, read by the
        // editor and Ask Lilia whatever the connector switch says.
        new("aiCreditsPerMonth", "Ask Lilia credits a month", "Editor and Ask Lilia limits", false, NoLimit),
        new("maxImportsPerMonth", "Imports a month", "Editor and Ask Lilia limits", false, NoLimit),
        new("wordExportsPerMonth", "Word exports a month", "Editor and Ask Lilia limits", false, NoLimit),
        new("pdfPagesPerMonth", "PDF and scan pages imported a month", "Editor and Ask Lilia limits", false, NoLimit),
        new("maxTeamSeats", "Team seats", "Editor and Ask Lilia limits", false, NoLimit),

        new("paragraph", "Paragraph", "Points per action", true, NotOnPlan),
        new("heading", "Heading", "Points per action", true, NotOnPlan),
        new("otherBlock", "Any other block", "Points per action", true, NotOnPlan),
        new("equation", "Equation", "Points per action", true, NotOnPlan),
        new("figureOrTable", "Figure or table", "Points per action", true, NotOnPlan),
        new("otherEdit", "Other change (removal, reorder, settings, comment, reference)", "Points per action", true, NotOnPlan),
        new("check", "Compile or check", "Points per action", true, NotOnPlan),
        new("export.pdf", "PDF export", "Points per action", true, NotOnPlan),
        new("export.docx", "Word export", "Points per action", true, NotOnPlan),
        new("export.tex", "LaTeX export", "Points per action", true, NotOnPlan),
        new("export.zip", "Zip export", "Points per action", true, NotOnPlan),
        new("export.html", "HTML export", "Points per action", true, NotOnPlan),
        new("export.md", "Markdown export", "Points per action", true, NotOnPlan),
        new("import.perUnit", "LaTeX or Word import: points per unit", "Points per action", true, NotOnPlan),
        new("import.unitBlocks", "LaTeX or Word import: blocks per unit", "Points per action", true, null, Min: 1),
        new("import.ocr", "PDF or image import (OCR)", "Points per action", true, NotOnPlan),
    ];

    private static readonly Dictionary<string, CreditField> ByKey = Fields.ToDictionary(f => f.Key, StringComparer.Ordinal);

    /// <summary>Every active plan, cheapest first, with its value for each field (null when the key is missing).</summary>
    public async Task<IReadOnlyList<CreditPlan>> LoadAsync(CancellationToken ct = default)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var plans = await db.Plans.AsNoTracking().Where(p => p.IsActive).OrderBy(p => p.MonthlyPrice ?? 0).ThenBy(p => p.Slug).ToListAsync(ct);
        return plans.Select(p =>
        {
            var caps = JsonNode.Parse(p.Caps.RootElement.GetRawText()) as JsonObject ?? new JsonObject();
            var values = Fields.ToDictionary(f => f.Key, f => Read(caps, f), StringComparer.Ordinal);
            return new CreditPlan(p.Slug, p.DisplayName, values);
        }).ToList();
    }

    /// <summary>
    /// Writes these keys of one plan's caps; a null value removes the key (the API's default again). Returns null when
    /// saved, else what is wrong (nothing is written then). Keys whose value is already the one asked are left alone.
    /// </summary>
    public async Task<string?> SaveAsync(string slug, IReadOnlyDictionary<string, int?> changes, string admin, CancellationToken ct = default)
    {
        if (changes.Count == 0) return "Nothing to save.";
        foreach (var (key, value) in changes)
        {
            if (!ByKey.TryGetValue(key, out var f)) return $"Unknown field {key}.";
            if (value is { } v && v < f.Min)
                return f.NoneLabel is null ? $"{f.Label}: {f.Min} or more." : $"{f.Label}: a whole number, 0 or more (or -1 for \"{f.NoneLabel}\").";
        }

        await using var db = await factory.CreateDbContextAsync(ct);
        var plan = await db.Plans.AsTracking().FirstOrDefaultAsync(p => p.Slug == slug, ct);
        if (plan is null) return $"No plan {slug}.";
        var caps = JsonNode.Parse(plan.Caps.RootElement.GetRawText()) as JsonObject ?? new JsonObject();

        var changed = new List<object>();
        foreach (var (key, value) in changes)
        {
            var f = ByKey[key];
            var before = Read(caps, f);
            if (before == value) continue;
            Write(caps, f, value);
            changed.Add(new { key, from = before, to = value });
        }
        if (changed.Count == 0) return "Nothing changed.";

        plan.Caps = JsonDocument.Parse(caps.ToJsonString());
        plan.UpdatedAt = clock.GetUtcNow().UtcDateTime;
        db.AdminActions.Add(new AdminAction
        {
            Id = Guid.NewGuid(), AdminEmail = admin, Action = "plan_credits", Reason = $"credit rules of {slug}",
            Details = JsonSerializer.SerializeToDocument(new { plan = slug, changes = changed }),
            CreatedAt = clock.GetUtcNow().UtcDateTime,
        });
        await db.SaveChangesAsync(ct);
        return null;
    }

    private static int? Read(JsonObject caps, CreditField f)
    {
        var parent = f.Nested ? caps[PointsKey] as JsonObject : caps;
        // A whole number only; anything else (text, a fraction) shows as missing (default).
        return parent?[f.Key] is JsonValue v && v.GetValueKind() == JsonValueKind.Number && int.TryParse(v.ToJsonString(), out var n) ? n : null;
    }

    private static void Write(JsonObject caps, CreditField f, int? value)
    {
        JsonObject parent;
        if (f.Nested)
        {
            if (caps[PointsKey] is not JsonObject points)
            {
                if (value is null) return;
                caps[PointsKey] = points = new JsonObject();
            }
            parent = points;
        }
        else parent = caps;

        if (value is null) parent.Remove(f.Key);
        else parent[f.Key] = value.Value;
    }
}
