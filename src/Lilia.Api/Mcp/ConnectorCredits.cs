using System.Globalization;
using System.Text.Json;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace Lilia.Api.Mcp;

/// <summary>
/// Monthly connector credits (the owner, 7 Dec 2026, launch-bot #312, second table at 06:57): Free is a trial, not a
/// plan to stay on. Points meter what costs Lilia something (compiles, exports, imports, OCR) and what makes a document
/// heavy (equations, figures, tables); reading and writing text cost nothing. Every value is the plan's, in its
/// <c>caps</c>, editable from the admin's Credits page without a deploy; the defaults below apply to a key a plan doesn't
/// set.
///
/// <list type="bullet">
/// <item><c>mcpCreditsPerMonth</c>: points a calendar month (UTC). Free 100, Pro 500, Pro Plus 800, -1 no limit (9 Dec 2026,
/// the owner: "5× and 8×"; before, Free 10, Pro 75, Pro Plus none).</item>
/// <item><c>maxBlocksPerDocument</c>, <c>maxEquationsPerDocument</c>, <c>maxFiguresTablesPerDocument</c>: per-document caps
/// (Free 30, 5, 3; -1 none). A connector write that would pass them is refused and says which; an import over them is
/// kept whole and cap-locked (read-only with a watermark until blocks are removed: DocumentCapLock, 8 Dec 2026).</item>
/// <item><c>creditPoints</c>: points per action, -1 when the action is not on the plan (Pro only).</item>
/// </list>
///
/// <para>Ten to one (the owner, 9 Dec 2026, "just a ×10 for points"): every price and allowance ×10, so a credit buys what
/// it did: an equation 7.5, a table 5, a figure 2.5, a compile, check or PDF 10, a Word export 20 (migration
/// <c>CreditsTimesTen</c>). Quarter credits (the owner, 8 Dec 2026, "option B"): an equation cost 0.75, a table 0.5, a figure 0.25, a compile
/// or check 1. Inside, every price and count is in units of a quarter credit (<see cref="UnitsPerCredit"/>), so the sums
/// stay whole numbers; <c>creditPoints</c> in the plan's caps holds credits (0.25, 0.5, 0.75, 1, 2…, or -1), and
/// <c>mcpCreditsPerMonth</c> stays whole credits. Text shows credits (<see cref="Format"/>).</para>
/// </summary>
public static class ConnectorCredits
{
    /// <summary>The plan cap: credits a calendar month; -1 or missing is no monthly limit.</summary>
    public const string CapKey = "mcpCreditsPerMonth";
    public const string PointsKey = "creditPoints";
    public const string MaxBlocksKey = "maxBlocksPerDocument";
    public const string MaxEquationsKey = "maxEquationsPerDocument";
    public const string MaxFiguresTablesKey = "maxFiguresTablesPerDocument";

    /// <summary>A value of -1: the action is not on this plan (in the caps and, as a marker, in the units).</summary>
    public const int NotOnPlan = -1;

    /// <summary>Units in one credit: prices and counts are kept in quarter credits (8 Dec 2026).</summary>
    public const int UnitsPerCredit = 4;

    /// <summary>
    /// The accessible (tagged) PDF's price (export_document with accessible, the owner's go of 11 Dec 2026). A plan that
    /// doesn't set it pays the PDF export's price (its own <c>export.pdf</c>), so no stored value changes.
    /// </summary>
    public const string AccessiblePdfKey = "export.pdf.accessible";

    /// <summary>
    /// The connector's EPUB check (validate_epub, 12 Dec 2026, the EPUB validator; on the test copy only while
    /// <c>Features:EpubValidate</c> is off in production). A plan that doesn't set it pays its compile-or-check price
    /// (<c>check</c>): it is a check that creates nothing, as check_document is. No stored value changes.
    /// </summary>
    public const string EpubValidateKey = "epub.validate";

    /// <summary>A count of blocks, not a price: kept as it is, never in units.</summary>
    public const string UnitBlocksKey = "import.unitBlocks";

    /// <summary>The single price figures and tables had before 8 Dec 2026; a plan that still holds it prices the one it lacks.</summary>
    public const string LegacyFigureOrTableKey = "figureOrTable";

    /// <summary>Units as credits.</summary>
    public static decimal ToCredits(int units) => units / (decimal)UnitsPerCredit;

    /// <summary>Units as credits for text: "8.75", "10", "0.5" (invariant, no trailing zeros).</summary>
    public static string Format(int units) => ToCredits(units).ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>Units as credits in words: "1 credit", "0.25 credits", "2 credits".</summary>
    public static string CreditsText(int units) => units == UnitsPerCredit ? "1 credit" : $"{Format(units)} credits";

    /// <summary>
    /// A price from the plan's caps, in units: a number of credits that is a multiple of 0.25 and 0 or more, or exactly -1
    /// (not on this plan). Anything else is ignored (the default stands).
    /// </summary>
    public static bool TryUnits(JsonElement value, out int units)
    {
        units = 0;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out var credits)) return false;
        if (credits == NotOnPlan) { units = NotOnPlan; return true; }
        if (credits < 0 || credits > 1_000_000) return false;
        var u = credits * UnitsPerCredit;
        if (u != decimal.Truncate(u)) return false;
        units = (int)u;
        return true;
    }

    /// <summary>Every action a plan prices, with its plain name.</summary>
    public static readonly IReadOnlyDictionary<string, string> Actions = new Dictionary<string, string>
    {
        ["paragraph"] = "a paragraph",
        ["heading"] = "a heading",
        ["otherBlock"] = "a list, quote, code or other block",
        ["equation"] = "an equation",
        ["table"] = "a table",
        ["figure"] = "a figure",
        ["otherEdit"] = "a removal, reorder, setting or comment",
        ["check"] = "a compile or check",
        ["export.pdf"] = "a PDF export",
        [AccessiblePdfKey] = "an accessible PDF export",
        ["export.docx"] = "a Word export",
        ["export.tex"] = "a LaTeX export",
        ["export.zip"] = "a zip export",
        ["export.html"] = "an HTML export",
        ["export.md"] = "a Markdown export",
        ["import.perUnit"] = "a LaTeX or Word import",
        ["import.unitBlocks"] = "blocks per import unit",
        ["import.ocr"] = "a PDF or image import (OCR)",
        [EpubValidateKey] = "an EPUB check",
    };

    // 7 Dec 2026 (the owner): a Free PDF export costs 1, so a trial can end with a PDF; a Markdown (plain text) export is free. Migration
    // 20261207120000_CreditPointsStored writes these tables into the free and pro plans, so the admin shows every value.
    // 8 Dec 2026 (the owner, "option B"): in quarter credits (units); an equation 0.75 (3), a table 0.5 (2), a figure 0.25 (1),
    // a compile or check 1 (4) on both plans; everything else its old value ×4. Migration 20261208120000_QuarterCreditPrices
    // stores the new prices. import.unitBlocks is a count of blocks, not a price.
    private static readonly Dictionary<string, int> FreeDefaults = new()
    {
        ["paragraph"] = 0, ["heading"] = 0, ["otherBlock"] = 0, ["equation"] = 30, ["table"] = 20, ["figure"] = 10, ["otherEdit"] = 0,
        ["check"] = 40, ["export.pdf"] = 40, ["export.docx"] = NotOnPlan, ["export.tex"] = NotOnPlan, ["export.zip"] = NotOnPlan,
        ["export.html"] = NotOnPlan, ["export.md"] = 0, ["import.perUnit"] = 80, [UnitBlocksKey] = 25,
        ["import.ocr"] = NotOnPlan,
    };

    private static readonly Dictionary<string, int> PaidDefaults = new()
    {
        ["paragraph"] = 0, ["heading"] = 0, ["otherBlock"] = 0, ["equation"] = 30, ["table"] = 20, ["figure"] = 10, ["otherEdit"] = 0,
        ["check"] = 40, ["export.pdf"] = 40, ["export.docx"] = 80, ["export.tex"] = 40, ["export.zip"] = 40,
        ["export.html"] = 40, ["export.md"] = 40, ["import.perUnit"] = 80, [UnitBlocksKey] = 25, ["import.ocr"] = 200,
    };

    /// <summary>
    /// A plan's credit rules: its price per action in units (quarter credits; <see cref="NotOnPlan"/> when not on the plan;
    /// <see cref="UnitBlocksKey"/> a count of blocks) and its per-document caps (-1: none).
    /// </summary>
    public sealed record Rules(string Slug, IReadOnlyDictionary<string, int> Points, int MaxBlocks, int MaxEquations, int MaxFiguresTables)
    {
        /// <summary>The action's price in units (or the import unit's blocks for <see cref="UnitBlocksKey"/>).</summary>
        public int this[string action] => Points.TryGetValue(action, out var p) ? p : 0;
        public bool HasCaps => MaxBlocks >= 0 || MaxEquations >= 0 || MaxFiguresTables >= 0;
    }

    /// <summary>
    /// The rules from a plan's caps, over the defaults (Free's for the free plan, the paid ones for the others). Prices in
    /// <c>creditPoints</c> are credits (decimals in steps of 0.25, or -1); a plan that still holds the old
    /// <c>figureOrTable</c> uses it for whichever of <c>figure</c> and <c>table</c> it doesn't set.
    /// </summary>
    public static Rules For(string slug, JsonElement caps)
    {
        var free = slug == "free";
        var points = new Dictionary<string, int>(free ? FreeDefaults : PaidDefaults);
        if (caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty(PointsKey, out var set) && set.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in set.EnumerateObject())
            {
                if (p.Name == LegacyFigureOrTableKey) continue;
                if (p.Name == UnitBlocksKey)
                {
                    if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var blocks)) points[UnitBlocksKey] = blocks;
                }
                else if (TryUnits(p.Value, out var units))
                    points[p.Name] = units;
            }
            if (set.TryGetProperty(LegacyFigureOrTableKey, out var legacy) && TryUnits(legacy, out var both))
                foreach (var key in new[] { "figure", "table" })
                    if (!set.TryGetProperty(key, out var own) || !TryUnits(own, out _))
                        points[key] = both;
        }
        if (points[UnitBlocksKey] < 1) points[UnitBlocksKey] = 25;
        // The accessible PDF costs what the plan's PDF export costs, unless the plan prices it (11 Dec 2026).
        if (!points.ContainsKey(AccessiblePdfKey)) points[AccessiblePdfKey] = points["export.pdf"];
        // The EPUB check costs what the plan's compile or check costs, unless the plan prices it (12 Dec 2026).
        if (!points.ContainsKey(EpubValidateKey)) points[EpubValidateKey] = points["check"];
        int Cap(string key, int fallback) =>
            caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)
                ? n : fallback;
        return new Rules(slug, points, Cap(MaxBlocksKey, free ? 30 : -1), Cap(MaxEquationsKey, free ? 5 : -1), Cap(MaxFiguresTablesKey, free ? 3 : -1));
    }

    /// <summary>Reads: cost nothing.</summary>
    private static readonly HashSet<string> Reads = new(StringComparer.Ordinal)
    {
        "search_help", "get_help", "whoami", "list_documents", "get_outline", "get_block", "search_document",
        "get_document_settings", "get_lilia_latex", "get_latex", "import_status", "bulk_import_status", "list_versions",
        "list_comments", "get_document",
    };

    /// <summary>Tools whose cost is the blocks they wrote: charged first at <see cref="Before"/>, settled after.</summary>
    private static readonly HashSet<string> ByBlocks = new(StringComparer.Ordinal)
    {
        "edit_block", "paste_content", "apply_lml", "rewrite_document", "add_section",
    };

    /// <summary>The action a block of this type is priced as.</summary>
    public static string BlockAction(string? type) => type switch
    {
        BlockTypes.Paragraph => "paragraph",
        BlockTypes.Heading => "heading",
        BlockTypes.Equation => "equation",
        BlockTypes.Figure => "figure",
        BlockTypes.Table => "table",
        _ => "otherBlock",
    };

    /// <summary>Whether a block of this type counts toward the equations cap, the figures-and-tables cap, or neither.</summary>
    private static bool IsEquation(string type) => type == BlockTypes.Equation;
    private static bool IsFigureOrTable(string type) => type is BlockTypes.Figure or BlockTypes.Table;

    /// <summary>
    /// The action a call is priced as before it runs, and its points in units (the least it can cost when it is settled
    /// after): null action for a read (free).
    /// </summary>
    public static (string? Action, int Points) Before(Rules rules, string tool, IReadOnlyDictionary<string, JsonElement>? args)
    {
        if (Reads.Contains(tool)) return (null, 0);
        switch (tool)
        {
            case "add_block":
                var action = BlockAction(Text(args, "type")?.Trim().ToLowerInvariant() switch
                {
                    "figure" => BlockTypes.Figure, "table" => BlockTypes.Table, "equation" => BlockTypes.Equation,
                    "heading" => BlockTypes.Heading, "paragraph" => BlockTypes.Paragraph, var other => other,
                });
                return (action, rules[action]);
            case "add_figure_image":
                return ("figure", rules["figure"]);
            case "add_section":
                return ("heading", rules["heading"]);
            case "export_document":
                var format = (Text(args, "format") ?? "pdf").Trim().ToLowerInvariant();
                var exportAction = format switch { "docx" or "word" => "export.docx", "tex" or "latex" => "export.tex", "zip" => "export.zip", "html" => "export.html", "md" or "markdown" => "export.md", _ => "export.pdf" };
                if (Flag(args, "accessible"))
                {
                    // The accessible PDF (11 Dec 2026). With another format the tool refuses it plainly: priced 0 here, so a
                    // plan without that format ("part of Lilia Pro") or without credits never answers in its place.
                    if (exportAction != "export.pdf") return (AccessiblePdfKey, 0);
                    exportAction = AccessiblePdfKey;
                }
                return (exportAction, rules[exportAction]);
            case "check_document":
                return ("check", rules["check"]);
            case "validate_epub":
                return (EpubValidateKey, rules[EpubValidateKey]);
            case "import_document":
                if (IsOcrImport(args))
                    return ("import.ocr", rules["import.ocr"]);
                return ("import.perUnit", rules["import.perUnit"]);
            case "start_import":
            case "start_bulk_import":
                return ("import.perUnit", rules["import.perUnit"]);
            case "create_document":
                return (HasText(args, "content") || HasText(args, "lml") ? "paragraph" : "otherEdit", 0);
            case "edit_block":
            case "paste_content":
            case "apply_lml":
            case "rewrite_document":
                return ("paragraph", rules["paragraph"]);
            default:
                return ("otherEdit", rules["otherEdit"]);
        }
    }

    /// <summary>Whether the call's cost is known only after it ran.</summary>
    public static bool Settles(string tool, IReadOnlyDictionary<string, JsonElement>? args) =>
        ByBlocks.Contains(tool) || tool == "import_document" && !IsOcrImport(args)
        || tool == "create_document" && (HasText(args, "content") || HasText(args, "lml"));

    /// <summary>An import of a PDF or an image: read by OCR, priced as one.</summary>
    private static bool IsOcrImport(IReadOnlyDictionary<string, JsonElement>? args) =>
        (Text(args, "format") ?? Path.GetExtension(Text(args, "filename") ?? "").TrimStart('.')).ToLowerInvariant()
            is "pdf" or "image" or "jpg" or "jpeg" or "png";

    /// <summary>The points of these blocks, in units: each at its type's price.</summary>
    public static int ForBlocks(Rules rules, IEnumerable<string> types) => types.Sum(t => Math.Max(0, rules[BlockAction(t)]));

    /// <summary>The points of a LaTeX or Word import, in units: per unit of blocks, plus each equation, figure and table at its price.</summary>
    public static int ForImport(Rules rules, IReadOnlyCollection<string> types)
    {
        var unit = Math.Max(1, rules[UnitBlocksKey]);
        var units = Math.Max(1, (types.Count + unit - 1) / unit);
        return Math.Max(0, rules["import.perUnit"]) * units
            + types.Where(t => IsEquation(t) || IsFigureOrTable(t)).Sum(t => Math.Max(0, rules[BlockAction(t)]));
    }

    /// <summary>
    /// What the call cost in units, from what it wrote: the blocks of its document created or changed since it started (a write),
    /// or every block of the imported document (an import). Null when it can't be told: the charge made before stands.
    /// </summary>
    public static async Task<int?> SettleAsync(LiliaDbContext db, Rules rules, string tool, IReadOnlyDictionary<string, JsonElement>? args,
        CallToolResult result, DateTime startedAt, CancellationToken ct)
    {
        var documentId = DocumentId(args) ?? DocumentIdOf(result);
        if (documentId is not { } doc) return null;
        if (tool == "import_document")
            return ForImport(rules, await db.Blocks.AsNoTracking().Where(b => b.DocumentId == doc).Select(b => b.Type).ToListAsync(ct));
        var since = startedAt.AddMilliseconds(-5);
        IQueryable<Block> written = db.Blocks.AsNoTracking().Where(b => b.DocumentId == doc && (b.CreatedAt >= since || b.UpdatedAt >= since));
        if (tool == "edit_block" && Guid.TryParse(Text(args, "blockId"), out var blockId))
            written = written.Where(b => b.Id == blockId);
        var types = await written.Select(b => b.Type).ToListAsync(ct);
        return types.Count == 0 ? null : ForBlocks(rules, types);
    }

    /// <summary>
    /// Which per-document cap a document of these block types passes, in words, or null when it is within them all
    /// (or the plan has none).
    /// </summary>
    public static string? CapPassed(Rules rules, IReadOnlyCollection<string> all) =>
        CapExceeded(rules, all) is { } cap ? $"{cap.Cap} {cap.What} a document (this one would have {cap.Count})" : null;

    /// <summary>A per-document cap passed: its key in the plan's caps, what it counts in words, the cap and the count.</summary>
    public sealed record PassedCap(string Key, string What, int Cap, int Count);

    /// <summary>
    /// The per-document cap a document of these block types passes, or null when it is within them all (or the plan has
    /// none). The one rule behind <see cref="CapPassed"/> (the connector's writes) and the cap lock (DocumentCapLock, 8 Dec 2026, #312).
    /// </summary>
    public static PassedCap? CapExceeded(Rules rules, IReadOnlyCollection<string> all)
    {
        // The title, the table of contents and page breaks aren't content (the owner, 7 Dec 2026, after R3b): an author
        // gets 30 blocks of their own.
        var types = all.Where(t => t is not (BlockTypes.Title or BlockTypes.TableOfContents or BlockTypes.PageBreak or BlockTypes.ColumnBreak)).ToList();
        if (rules.MaxBlocks >= 0 && types.Count > rules.MaxBlocks)
            return new PassedCap(MaxBlocksKey, "blocks", rules.MaxBlocks, types.Count);
        var equations = types.Count(IsEquation);
        if (rules.MaxEquations >= 0 && equations > rules.MaxEquations)
            return new PassedCap(MaxEquationsKey, "equations", rules.MaxEquations, equations);
        var figures = types.Count(IsFigureOrTable);
        if (rules.MaxFiguresTables >= 0 && figures > rules.MaxFiguresTables)
            return new PassedCap(MaxFiguresTablesKey, "figures and tables", rules.MaxFiguresTables, figures);
        return null;
    }

    /// <summary>
    /// The block types a document has now, for its caps: without empty paragraphs (a new document starts with one, which
    /// counted as the author's 31st block, 7 Dec 2026).
    /// </summary>
    public static async Task<List<string>> TypesAsync(LiliaDbContext db, Guid documentId, CancellationToken ct = default)
    {
        var blocks = await db.Blocks.AsNoTracking().Where(b => b.DocumentId == documentId).Select(b => new { b.Type, b.Content }).ToListAsync(ct);
        return TypesOf(blocks.Select(b => (b.Type, b.Content)));
    }

    /// <summary>The block types that count for the caps, from blocks already loaded: <see cref="TypesAsync"/>'s rule.</summary>
    public static List<string> TypesOf(IEnumerable<(string Type, JsonDocument Content)> blocks) =>
        blocks.Where(b => !(b.Type == BlockTypes.Paragraph && IsEmpty(b.Content))).Select(b => b.Type).ToList();

    private static bool IsEmpty(JsonDocument content) =>
        content.RootElement.ValueKind != JsonValueKind.Object
        || !content.RootElement.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(t.GetString());

    /// <summary>
    /// The points table, as whoami shows it: each action's price in credits (0.25, 1…), or "not on this plan". The EPUB
    /// check only where its tool is on (<paramref name="epubValidate"/>, Features:EpubValidate).
    /// </summary>
    public static object Table(Rules rules, bool epubValidate = false) => new
    {
        points = Actions.Keys.Where(k => k != UnitBlocksKey && (epubValidate || k != EpubValidateKey))
            .ToDictionary(k => k, k => rules[k] == NotOnPlan ? (object)"not on this plan" : ToCredits(rules[k])),
        importUnitBlocks = rules[UnitBlocksKey],
        perDocument = new
        {
            maxBlocks = rules.MaxBlocks < 0 ? (int?)null : rules.MaxBlocks,
            maxEquations = rules.MaxEquations < 0 ? (int?)null : rules.MaxEquations,
            maxFiguresAndTables = rules.MaxFiguresTables < 0 ? (int?)null : rules.MaxFiguresTables,
        },
        note = $"Prices are in credits. Reads are free. A LaTeX or Word import costs {Format(Math.Max(0, rules["import.perUnit"]))} per {rules[UnitBlocksKey]} blocks, plus each equation, figure and table at its price.",
    };

    private static string? Text(IReadOnlyDictionary<string, JsonElement>? args, string name) =>
        args is not null && args.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A true argument: JSON true, or the string "true" an assistant may send.</summary>
    private static bool Flag(IReadOnlyDictionary<string, JsonElement>? args, string name) =>
        args is not null && args.TryGetValue(name, out var v)
        && (v.ValueKind == JsonValueKind.True || v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out var b) && b);

    /// <summary>Whether an action is a PDF export, the usual or the accessible one (both run free once the credits are used).</summary>
    public static bool IsPdfExport(string? action) => action is "export.pdf" or AccessiblePdfKey;

    private static bool HasText(IReadOnlyDictionary<string, JsonElement>? args, string name) => !string.IsNullOrWhiteSpace(Text(args, name));

    private static Guid? DocumentId(IReadOnlyDictionary<string, JsonElement>? args) =>
        Guid.TryParse(Text(args, "documentId"), out var g) ? g : null;

    /// <summary>The document a reply names: <c>documentId</c>, or <c>id</c> (create_document), at the top of its JSON.</summary>
    internal static Guid? DocumentIdOf(CallToolResult result)
    {
        if (result.Content is not { Count: > 0 } || result.Content[0] is not TextContentBlock { Text: { } text }) return null;
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var name in new[] { "documentId", "id" })
                if (json.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && Guid.TryParse(v.GetString(), out var g))
                    return g;
        }
        catch (JsonException) { }
        return null;
    }
}
