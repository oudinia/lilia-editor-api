using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Admin.Data;

/// <summary>
/// One editable number of a plan's caps. <paramref name="Nested"/>: it lives in <c>caps.creditPoints</c> (points per
/// action) rather than at the top of <c>caps</c>. <paramref name="NoneLabel"/>: what -1 means for this key ("No limit",
/// "Not on this plan"); null when -1 isn't allowed (a size, at least <paramref name="Min"/>). <paramref name="Quarters"/>: a
/// price in credits, in steps of 0.25 (the owner, 8 Dec 2026, "option B"); every other field is a whole number.
/// </summary>
public sealed record CreditField(string Key, string Label, string Group, bool Nested, string? NoneLabel, int Min = -1, bool Quarters = false);

/// <summary>A plan's column: its values by key, null where the key is missing (the API's built-in default).</summary>
public sealed record CreditPlan(string Slug, string Name, IReadOnlyDictionary<string, decimal?> Values);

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

        // Credits per action, in steps of 0.25 (8 Dec 2026): figure and table priced apart (they were "figureOrTable").
        new("paragraph", "Paragraph", "Points per action", true, NotOnPlan, Quarters: true),
        new("heading", "Heading", "Points per action", true, NotOnPlan, Quarters: true),
        new("otherBlock", "Any other block", "Points per action", true, NotOnPlan, Quarters: true),
        new("equation", "Equation", "Points per action", true, NotOnPlan, Quarters: true),
        new("table", "Table", "Points per action", true, NotOnPlan, Quarters: true),
        new("figure", "Figure", "Points per action", true, NotOnPlan, Quarters: true),
        new("otherEdit", "Other change (removal, reorder, settings, comment, reference)", "Points per action", true, NotOnPlan, Quarters: true),
        new("check", "Compile or check", "Points per action", true, NotOnPlan, Quarters: true),
        new("export.pdf", "PDF export", "Points per action", true, NotOnPlan, Quarters: true),
        // The connector's accessible (tagged) PDF (11 Dec 2026): empty, it costs the plan's PDF export price.
        new("export.pdf.accessible", "Accessible PDF export (empty: the PDF export's price)", "Points per action", true, NotOnPlan, Quarters: true),
        new("export.docx", "Word export", "Points per action", true, NotOnPlan, Quarters: true),
        new("export.tex", "LaTeX export", "Points per action", true, NotOnPlan, Quarters: true),
        new("export.zip", "Zip export", "Points per action", true, NotOnPlan, Quarters: true),
        new("export.html", "HTML export", "Points per action", true, NotOnPlan, Quarters: true),
        new("export.md", "Markdown export", "Points per action", true, NotOnPlan, Quarters: true),
        new("import.perUnit", "LaTeX or Word import: points per unit", "Points per action", true, NotOnPlan, Quarters: true),
        new("import.unitBlocks", "LaTeX or Word import: blocks per unit", "Points per action", true, null, Min: 1),
        new("import.ocr", "PDF or image import (OCR)", "Points per action", true, NotOnPlan, Quarters: true),
        // The connector's EPUB check, validate_epub (12 Dec 2026; test copy only for now): empty, it costs the plan's check price.
        new("epub.validate", "EPUB check (empty: the compile or check price)", "Points per action", true, NotOnPlan, Quarters: true),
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
    public async Task<string?> SaveAsync(string slug, IReadOnlyDictionary<string, decimal?> changes, string admin, CancellationToken ct = default)
    {
        if (changes.Count == 0) return "Nothing to save.";
        foreach (var (key, value) in changes)
        {
            if (!ByKey.TryGetValue(key, out var f)) return $"Unknown field {key}.";
            if (value is { } v && Invalid(f, v) is { } why) return why;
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

    /// <summary>
    /// What is wrong with a value, or null when it may be saved. A price: 0 or more in steps of 0.25, or exactly -1 ("Not on
    /// this plan"); -0.5 and 0.3 are refused. Any other field: a whole number, at least its minimum.
    /// </summary>
    internal static string? Invalid(CreditField f, decimal v)
    {
        if (f.Quarters)
            return v == -1 || v >= 0 && v <= 1_000_000 && v * 4 == decimal.Truncate(v * 4) ? null
                : $"{f.Label}: 0 or more, in steps of 0.25 (0.25, 0.5, 0.75, 1…), or -1 for \"{f.NoneLabel}\".";
        if (v < f.Min || v > int.MaxValue || v != decimal.Truncate(v))
            return f.NoneLabel is null ? $"{f.Label}: a whole number, {f.Min} or more." : $"{f.Label}: a whole number, 0 or more (or -1 for \"{f.NoneLabel}\").";
        return null;
    }

    /// <summary>A value as the page shows it and the inputs hold it: "0.75", "10", "-1".</summary>
    public static string Show(decimal? value) => value?.ToString("0.####", CultureInfo.InvariantCulture) ?? "";

    private static decimal? Read(JsonObject caps, CreditField f)
    {
        var parent = f.Nested ? caps[PointsKey] as JsonObject : caps;
        if (parent?[f.Key] is not JsonValue v || v.GetValueKind() != JsonValueKind.Number
            || !decimal.TryParse(v.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
            return null;
        // A whole-number field holding a fraction shows as missing (default), as the API ignores it.
        return f.Quarters || n == decimal.Truncate(n) ? n : null;
    }

    private static void Write(JsonObject caps, CreditField f, decimal? value)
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
        // Whole numbers stay integers in the jsonb (10, not 10.0); prices keep only the decimals they need (0.75, 0.5).
        else if (value.Value == decimal.Truncate(value.Value)) parent[f.Key] = (long)value.Value;
        else parent[f.Key] = decimal.Parse(Show(value), CultureInfo.InvariantCulture);
    }
}
