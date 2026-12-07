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
/// <item><c>mcpCreditsPerMonth</c>: points a calendar month (UTC). Free 10, Pro 75, -1 no limit.</item>
/// <item><c>maxBlocksPerDocument</c>, <c>maxEquationsPerDocument</c>, <c>maxFiguresTablesPerDocument</c>: per-document caps
/// (Free 30, 5, 3; -1 none). An import or a write that would pass them is refused and says which.</item>
/// <item><c>creditPoints</c>: points per action, -1 when the action is not on the plan (Pro only).</item>
/// </list>
/// </summary>
public static class ConnectorCredits
{
    /// <summary>The plan cap: credits a calendar month; -1 or missing is no monthly limit.</summary>
    public const string CapKey = "mcpCreditsPerMonth";
    public const string PointsKey = "creditPoints";
    public const string MaxBlocksKey = "maxBlocksPerDocument";
    public const string MaxEquationsKey = "maxEquationsPerDocument";
    public const string MaxFiguresTablesKey = "maxFiguresTablesPerDocument";

    /// <summary>A value of -1: the action is not on this plan.</summary>
    public const int NotOnPlan = -1;

    /// <summary>Every action a plan prices, with its plain name.</summary>
    public static readonly IReadOnlyDictionary<string, string> Actions = new Dictionary<string, string>
    {
        ["paragraph"] = "a paragraph",
        ["heading"] = "a heading",
        ["otherBlock"] = "a list, quote, code or other block",
        ["equation"] = "an equation",
        ["figureOrTable"] = "a figure or table",
        ["otherEdit"] = "a removal, reorder, setting or comment",
        ["check"] = "a compile or check",
        ["export.pdf"] = "a PDF export",
        ["export.docx"] = "a Word export",
        ["export.tex"] = "a LaTeX export",
        ["export.zip"] = "a zip export",
        ["export.html"] = "an HTML export",
        ["export.md"] = "a Markdown export",
        ["import.perUnit"] = "a LaTeX or Word import",
        ["import.unitBlocks"] = "blocks per import unit",
        ["import.ocr"] = "a PDF or image import (OCR)",
    };

    // 7 Dec 2026 (the owner): a Free PDF export costs 1, so a trial can end with a PDF; a Markdown (plain text) export is free. Migration
    // 20261207120000_CreditPointsStored writes these tables into the free and pro plans, so the admin shows every value.
    private static readonly Dictionary<string, int> FreeDefaults = new()
    {
        ["paragraph"] = 0, ["heading"] = 0, ["otherBlock"] = 0, ["equation"] = 1, ["figureOrTable"] = 2, ["otherEdit"] = 0,
        ["check"] = 2, ["export.pdf"] = 1, ["export.docx"] = NotOnPlan, ["export.tex"] = NotOnPlan, ["export.zip"] = NotOnPlan,
        ["export.html"] = NotOnPlan, ["export.md"] = 0, ["import.perUnit"] = 2, ["import.unitBlocks"] = 25,
        ["import.ocr"] = NotOnPlan,
    };

    private static readonly Dictionary<string, int> PaidDefaults = new()
    {
        ["paragraph"] = 0, ["heading"] = 0, ["otherBlock"] = 0, ["equation"] = 1, ["figureOrTable"] = 2, ["otherEdit"] = 0,
        ["check"] = 1, ["export.pdf"] = 1, ["export.docx"] = 2, ["export.tex"] = 1, ["export.zip"] = 1,
        ["export.html"] = 1, ["export.md"] = 1, ["import.perUnit"] = 2, ["import.unitBlocks"] = 25, ["import.ocr"] = 5,
    };

    /// <summary>A plan's credit rules: its points per action and its per-document caps (-1: none).</summary>
    public sealed record Rules(string Slug, IReadOnlyDictionary<string, int> Points, int MaxBlocks, int MaxEquations, int MaxFiguresTables)
    {
        public int this[string action] => Points.TryGetValue(action, out var p) ? p : 0;
        public bool HasCaps => MaxBlocks >= 0 || MaxEquations >= 0 || MaxFiguresTables >= 0;
    }

    /// <summary>The rules from a plan's caps, over the defaults (Free's for the free plan, the paid ones for the others).</summary>
    public static Rules For(string slug, JsonElement caps)
    {
        var free = slug == "free";
        var points = new Dictionary<string, int>(free ? FreeDefaults : PaidDefaults);
        if (caps.ValueKind == JsonValueKind.Object && caps.TryGetProperty(PointsKey, out var set) && set.ValueKind == JsonValueKind.Object)
            foreach (var p in set.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out var v) && v >= NotOnPlan)
                    points[p.Name] = v;
        if (points["import.unitBlocks"] < 1) points["import.unitBlocks"] = 25;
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
        BlockTypes.Figure or BlockTypes.Table => "figureOrTable",
        _ => "otherBlock",
    };

    /// <summary>Whether a block of this type counts toward the equations cap, the figures-and-tables cap, or neither.</summary>
    private static bool IsEquation(string type) => type == BlockTypes.Equation;
    private static bool IsFigureOrTable(string type) => type is BlockTypes.Figure or BlockTypes.Table;

    /// <summary>
    /// The action a call is priced as before it runs, and its points (the least it can cost when it is settled after):
    /// null action for a read (free).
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
                return ("figureOrTable", rules["figureOrTable"]);
            case "add_section":
                return ("heading", rules["heading"]);
            case "export_document":
                var format = (Text(args, "format") ?? "pdf").Trim().ToLowerInvariant();
                var exportAction = format switch { "docx" or "word" => "export.docx", "tex" or "latex" => "export.tex", "zip" => "export.zip", "html" => "export.html", "md" or "markdown" => "export.md", _ => "export.pdf" };
                return (exportAction, rules[exportAction]);
            case "check_document":
                return ("check", rules["check"]);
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

    /// <summary>The points of these blocks: each at its type's price.</summary>
    public static int ForBlocks(Rules rules, IEnumerable<string> types) => types.Sum(t => Math.Max(0, rules[BlockAction(t)]));

    /// <summary>The points of a LaTeX or Word import: per unit of blocks, plus each equation, figure and table at its price.</summary>
    public static int ForImport(Rules rules, IReadOnlyCollection<string> types)
    {
        var unit = Math.Max(1, rules["import.unitBlocks"]);
        var units = Math.Max(1, (types.Count + unit - 1) / unit);
        return Math.Max(0, rules["import.perUnit"]) * units
            + types.Where(t => IsEquation(t) || IsFigureOrTable(t)).Sum(t => Math.Max(0, rules[BlockAction(t)]));
    }

    /// <summary>
    /// What the call cost, from what it wrote: the blocks of its document created or changed since it started (a write),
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
    /// none). The one rule behind <see cref="CapPassed"/> (the connector) and the editor's imports (7 Dec 2026, #312).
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
    /// What the editor's import says when the file passes a per-document cap (7 Dec 2026, #312): how many the file has,
    /// what the plan allows, that nothing was imported, that Pro has no such limit.
    /// </summary>
    public static string ImportCapMessage(Rules rules, PassedCap cap) =>
        $"This file has {cap.Count} {cap.What}; {(rules.Slug == "free" ? "the free plan" : "your plan")} allows {cap.Cap} per document. " +
        "Nothing was imported. Lilia Pro has no per-document limits.";

    /// <summary>
    /// The block types a document has now, for its caps: without empty paragraphs (a new document starts with one, which
    /// counted as the author's 31st block, 7 Dec 2026).
    /// </summary>
    public static async Task<List<string>> TypesAsync(LiliaDbContext db, Guid documentId, CancellationToken ct = default)
    {
        var blocks = await db.Blocks.AsNoTracking().Where(b => b.DocumentId == documentId).Select(b => new { b.Type, b.Content }).ToListAsync(ct);
        return blocks.Where(b => !(b.Type == BlockTypes.Paragraph && IsEmpty(b.Content))).Select(b => b.Type).ToList();
    }

    private static bool IsEmpty(JsonDocument content) =>
        content.RootElement.ValueKind != JsonValueKind.Object
        || !content.RootElement.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(t.GetString());

    /// <summary>The points table, as whoami shows it: each action's points, or "not on this plan".</summary>
    public static object Table(Rules rules) => new
    {
        points = Actions.Keys.Where(k => k != "import.unitBlocks")
            .ToDictionary(k => k, k => rules[k] == NotOnPlan ? (object)"not on this plan" : rules[k]),
        importUnitBlocks = rules["import.unitBlocks"],
        perDocument = new
        {
            maxBlocks = rules.MaxBlocks < 0 ? (int?)null : rules.MaxBlocks,
            maxEquations = rules.MaxEquations < 0 ? (int?)null : rules.MaxEquations,
            maxFiguresAndTables = rules.MaxFiguresTables < 0 ? (int?)null : rules.MaxFiguresTables,
        },
        note = $"Reads are free. A LaTeX or Word import costs {rules["import.perUnit"]} per {rules["import.unitBlocks"]} blocks, plus each equation, figure and table at its price.",
    };

    private static string? Text(IReadOnlyDictionary<string, JsonElement>? args, string name) =>
        args is not null && args.TryGetValue(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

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

/// <summary>
/// An import that would make a document past a per-document cap (7 Dec 2026, launch-bot #312): refused before the
/// document is kept. A <see cref="QuotaExceededException"/>, so the API answers 402 <c>PLAN_DOCUMENT_CAP</c> with
/// <see cref="Exception.Message"/>; <see cref="Passed"/> is the connector's own wording of the cap.
/// </summary>
public sealed class DocumentCapExceededException(ConnectorCredits.Rules rules, ConnectorCredits.PassedCap cap)
    : QuotaExceededException(cap.Key, cap.Cap, cap.Count, null, ConnectorCredits.ImportCapMessage(rules, cap))
{
    public string Passed { get; } = $"{cap.Cap} {cap.What} a document (this one would have {cap.Count})";
}
