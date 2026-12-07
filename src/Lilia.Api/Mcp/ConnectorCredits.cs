using System.Text.Json;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol.Protocol;

namespace Lilia.Api.Mcp;

/// <summary>
/// What a connector action costs in monthly credits (the owner, 7 Dec 2026, launch-bot #312): the same mechanism as
/// the daily actions, counted per calendar month (UTC), with points by kind of action. Free has 10 credits a month,
/// Pro 75 (the plan's <c>mcpCreditsPerMonth</c>). Rule from #312: when costs need tuning, change the points here,
/// never the monthly numbers.
///
/// <list type="table">
/// <item>Reads, help and whoami: 0 (looking costs nothing, so 10 credits aren't spent on reading a document).</item>
/// <item>A paragraph, heading or any other block written or edited: 1. An equation: 3. A figure or table: 3.</item>
/// <item>A tool that writes several blocks (create_document with a draft, paste_content, apply_lml, rewrite_document,
/// add_section): the sum over the blocks it wrote, at least 1.</item>
/// <item>An import: 1 per 50 blocks imported, at least 2.</item>
/// <item>A Word export: 2. A check (compile), or a PDF, LaTeX or zip export: 1.</item>
/// <item>Anything else that changes a document (a removal, a reorder, settings, a comment, a reference): 1.</item>
/// </list>
/// </summary>
public static class ConnectorCredits
{
    /// <summary>The plan cap: credits a calendar month; -1 or missing is no monthly limit.</summary>
    public const string CapKey = "mcpCreditsPerMonth";

    public const int Block = 1;
    public const int Equation = 3;
    public const int FigureOrTable = 3;
    public const int ImportMinimum = 2;
    public const int ImportBlocksPerCredit = 50;
    public const int WordExport = 2;
    public const int Compile = 1;

    /// <summary>Reads: cost nothing.</summary>
    private static readonly HashSet<string> Reads = new(StringComparer.Ordinal)
    {
        "search_help", "get_help", "whoami", "list_documents", "get_outline", "get_block", "search_document",
        "get_document_settings", "get_lilia_latex", "get_latex", "import_status", "bulk_import_status", "list_versions",
        "list_comments", "get_document",
    };

    /// <summary>Tools whose cost depends on the blocks they wrote: charged first at <see cref="Before"/>, settled after.</summary>
    private static readonly HashSet<string> ByBlocks = new(StringComparer.Ordinal)
    {
        "add_block", "edit_block", "paste_content", "apply_lml", "rewrite_document", "add_section",
    };

    /// <summary>Imports: settled by the size of what was imported.</summary>
    private static readonly HashSet<string> Imports = new(StringComparer.Ordinal) { "import_document" };

    /// <summary>The points of one block of this type.</summary>
    public static int ForBlock(string? type) => type switch
    {
        BlockTypes.Equation => Equation,
        BlockTypes.Figure or BlockTypes.Table => FigureOrTable,
        _ => Block,
    };

    /// <summary>The points of an import of this many blocks.</summary>
    public static int ForImport(int blocks) => Math.Max(ImportMinimum, (blocks + ImportBlocksPerCredit - 1) / ImportBlocksPerCredit);

    /// <summary>
    /// What the call costs before it runs: the exact cost when the arguments say it, else the least it can cost (a write
    /// of several blocks is settled after it ran, by <see cref="SettleAsync"/>). 0 for a read.
    /// </summary>
    public static int Before(string tool, IReadOnlyDictionary<string, JsonElement>? args)
    {
        if (Reads.Contains(tool)) return 0;
        switch (tool)
        {
            case "add_block":
                return ForBlock(Text(args, "type"));
            case "export_document":
                return string.Equals(Text(args, "format"), "docx", StringComparison.OrdinalIgnoreCase) ? WordExport : Compile;
            case "check_document":
                return Compile;
            case "import_document":
            case "start_import":
            case "start_bulk_import":
                return ImportMinimum;
            default:
                return Block;
        }
    }

    /// <summary>Whether the call's cost is known only after it ran.</summary>
    public static bool Settles(string tool, IReadOnlyDictionary<string, JsonElement>? args) =>
        ByBlocks.Contains(tool) || Imports.Contains(tool)
        || tool == "create_document" && (HasText(args, "content") || HasText(args, "lml"));

    /// <summary>
    /// What the call cost, from what it wrote: the blocks of its document created or changed since it started (a write),
    /// or every block of the imported document (an import). Null when it can't be told (no document in the reply): the
    /// charge made before then stands.
    /// </summary>
    public static async Task<int?> SettleAsync(LiliaDbContext db, string tool, IReadOnlyDictionary<string, JsonElement>? args,
        CallToolResult result, DateTime startedAt, CancellationToken ct)
    {
        var documentId = DocumentId(args) ?? DocumentIdOf(result);
        if (documentId is not { } doc) return null;
        if (Imports.Contains(tool))
        {
            var count = await db.Blocks.AsNoTracking().CountAsync(b => b.DocumentId == doc, ct);
            return ForImport(count);
        }
        // A tiny margin: the database clock and this one are the same server, but a write stamped in the same tick counts.
        var since = startedAt.AddMilliseconds(-5);
        IQueryable<Block> written = db.Blocks.AsNoTracking().Where(b => b.DocumentId == doc && (b.CreatedAt >= since || b.UpdatedAt >= since));
        if (tool == "edit_block" && Guid.TryParse(Text(args, "blockId"), out var blockId))
            written = written.Where(b => b.Id == blockId);
        var types = await written.Select(b => b.Type).ToListAsync(ct);
        return types.Count == 0 ? null : Math.Max(1, types.Sum(ForBlock));
    }

    /// <summary>The points table, as whoami and the help show it.</summary>
    public static object Table => new
    {
        reads = 0,
        paragraphOrHeading = Block,
        equation = Equation,
        figureOrTable = FigureOrTable,
        import = $"1 per {ImportBlocksPerCredit} blocks imported, at least {ImportMinimum}",
        wordExport = WordExport,
        compileOrPdfLatexZipExport = Compile,
        otherChanges = Block,
        note = "A write of several blocks costs the sum of its blocks. Reads, help and whoami are free.",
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
