using System.Text.Json;
using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Lilia.Core.Blocks;

namespace Lilia.Api.Services;

public class BlockService : IBlockService
{
    private readonly LiliaDbContext _context;
    private readonly ILogger<BlockService> _logger;
    private readonly IPreviewCacheService _previewCacheService;
    private readonly IBlockTypeService _blockTypeService;
    /// <summary>
    /// The per-document caps on a new document (8 Dec 2026, "only new imports"): a write that would take it from within
    /// every cap to over one is refused before it is saved (402 PLAN_DOCUMENT_CAP). Every editor save, Ask Lilia's edits
    /// and the connector's writes come through here. Null outside the app (tests that build the service themselves).
    /// </summary>
    private readonly DocumentCapLock? _capLock;

    public BlockService(LiliaDbContext context, ILogger<BlockService> logger, IPreviewCacheService previewCacheService, IBlockTypeService blockTypeService,
        DocumentCapLock? capLock = null)
    {
        _capLock = capLock;
        _context = context;
        _logger = logger;
        _previewCacheService = previewCacheService;
        _blockTypeService = blockTypeService;
    }

    /// <summary>
    /// The macros a document defines for itself, needed to build an equation's
    /// AST — the parser cannot know that <c>\R</c> means <c>\mathbb{R}</c> here.
    /// </summary>
    /// <remarks>
    /// Only fetched when an equation is involved. Every other block type would
    /// pay a query for something it cannot use, and a batch update of two
    /// hundred paragraphs is the common case.
    /// </remarks>
    private async Task<IReadOnlyDictionary<string, Lilia.Core.Capabilities.MacroDefinition>?>
        GetDocumentMacrosAsync(Guid documentId, bool needed)
    {
        if (!needed) return null;

        var preamble = await _context.Documents
            .Where(d => d.Id == documentId)
            .Select(d => d.CustomPreamble)
            .FirstOrDefaultAsync();

        return string.IsNullOrWhiteSpace(preamble)
            ? null
            : Lilia.Core.Capabilities.PreambleMacroCollector.Collect(preamble);
    }

    /// <summary>Refuses the pending change past a cap (<see cref="DocumentCapLock.EnsureChangeWithinCapsAsync"/>).</summary>
    private Task EnsureWithinCapsAsync(Guid documentId, IReadOnlyDictionary<Guid, string>? retype = null,
        IEnumerable<(string Type, JsonDocument Content)>? added = null) =>
        _capLock?.EnsureChangeWithinCapsAsync(documentId, retype, added) ?? Task.CompletedTask;

    private static bool IsEquationType(string? type) =>
        string.Equals(type, "equation", StringComparison.OrdinalIgnoreCase);

    public async Task<List<BlockDto>> GetBlocksAsync(Guid documentId)
    {
        var blocks = await _context.Blocks
            .Where(b => b.DocumentId == documentId)
            .OrderBy(b => b.SortOrder)
            .ToListAsync();

        return blocks.Select(MapToDto).ToList();
    }

    public async Task<BlockDto?> GetBlockAsync(Guid documentId, Guid blockId)
    {
        var block = await _context.Blocks
            .FirstOrDefaultAsync(b => b.DocumentId == documentId && b.Id == blockId);

        return block == null ? null : MapToDto(block);
    }

    public async Task<BlockDto> CreateBlockAsync(Guid documentId, CreateBlockDto dto)
    {
        var document = await FreshDocumentAsync(documentId);
        if (document == null)
            throw new ArgumentException("Document not found");

        // Get max sort order for the document
        var maxSortOrder = await _context.Blocks
            .Where(b => b.DocumentId == documentId)
            .MaxAsync(b => (int?)b.SortOrder) ?? -1;

        // LILIA-146: when the caller specifies a sortOrder (typical
        // "insert at position N" path used by the inter-block inserter
        // on every surface), shift all rows at or above N by +1 to make
        // room. Without this, insertions land at the requested value
        // alongside any existing row(s) at the same sortOrder; tie-break
        // is by id/created_at and the visual ordering becomes
        // unpredictable. Prod has multiple rows at sort_order=0,1,…
        // because earlier insertion paths didn't shift either, so this
        // only prevents NEW collisions — reconciling existing collisions
        // is a separate pass (not in this slice).
        var resolvedSortOrder = dto.SortOrder ?? (maxSortOrder + 1);
        // Past a cap: refused before the room for it is made (8 Dec 2026).
        await EnsureWithinCapsAsync(documentId, added: [(dto.Type,
            dto.Content.HasValue ? JsonDocument.Parse(dto.Content.Value.GetRawText()) : JsonDocument.Parse("{}"))]);
        if (dto.SortOrder.HasValue)
        {
            await _context.Blocks
                .Where(b => b.DocumentId == documentId && b.SortOrder >= dto.SortOrder.Value)
                .ExecuteUpdateAsync(s => s.SetProperty(b => b.SortOrder, b => b.SortOrder + 1));
        }

        var block = new Block
        {
            Id = Guid.NewGuid(),
            DocumentId = documentId,
            Type = dto.Type,
            Content = dto.Content.HasValue
                ? BlockContentNormaliser.Normalise(
                    dto.Type, dto.Content.Value,
                    await GetDocumentMacrosAsync(documentId, IsEquationType(dto.Type)))
                : JsonDocument.Parse("{}"),
            SortOrder = resolvedSortOrder,
            ParentId = dto.ParentId,
            Depth = dto.Depth ?? 0,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        _context.Blocks.Add(block);

        // Update document timestamp and version (see BumpVersion).
        document.UpdatedAt = DateTime.UtcNow;
        BumpVersion(document);

        // A Title block's title doubles as the document name + LaTeX \title —
        // keep them in sync on create too (mirrors UpdateBlockAsync).
        if (block.Type == BlockTypes.Title)
            SyncDocumentTitleFromTitleBlock(document, block);

        await _context.SaveChangesAsync();

        // Invalidate preview cache
        await _previewCacheService.InvalidateCacheAsync(documentId);

        return MapToDto(block);
    }

    public async Task<BlockDto?> UpdateBlockAsync(Guid documentId, Guid blockId, UpdateBlockDto dto)
    {
        var block = await _context.Blocks
            .FirstOrDefaultAsync(b => b.DocumentId == documentId && b.Id == blockId);

        if (block == null) return null;

        if (dto.Type != null) block.Type = dto.Type;
        // block.Type is already the new type on the line above, so a block being
        // converted INTO an equation is normalised as one.
        if (dto.Content.HasValue)
        {
            block.Content = BlockContentNormaliser.Normalise(
                block.Type, dto.Content.Value,
                await GetDocumentMacrosAsync(block.DocumentId, IsEquationType(block.Type)));
        }
        if (dto.SortOrder.HasValue) block.SortOrder = dto.SortOrder.Value;
        if (dto.ParentId.HasValue) block.ParentId = dto.ParentId.Value;
        if (dto.Depth.HasValue) block.Depth = dto.Depth.Value;

        block.UpdatedAt = DateTime.UtcNow;

        // Update document timestamp
        var document = await FreshDocumentAsync(documentId);
        if (document != null)
        {
            document.UpdatedAt = DateTime.UtcNow;
            BumpVersion(document);
            // Single source of truth: a Title block's title doubles as the
            // document name (and the LaTeX \title). Keep them in sync.
            if (block.Type == BlockTypes.Title)
                SyncDocumentTitleFromTitleBlock(document, block);
        }

        await EnsureWithinCapsAsync(documentId);
        await _context.SaveChangesAsync();

        // Invalidate preview cache
        await _previewCacheService.InvalidateCacheAsync(documentId);

        return MapToDto(block);
    }

    public async Task<bool> DeleteBlockAsync(Guid documentId, Guid blockId)
    {
        var block = await _context.Blocks
            .FirstOrDefaultAsync(b => b.DocumentId == documentId && b.Id == blockId);

        if (block == null) return false;

        _context.Blocks.Remove(block);

        // Update document timestamp and version (see BumpVersion).
        var document = await FreshDocumentAsync(documentId);
        if (document != null) { document.UpdatedAt = DateTime.UtcNow; BumpVersion(document); }

        await _context.SaveChangesAsync();

        // Invalidate preview cache
        await _previewCacheService.InvalidateCacheAsync(documentId);

        return true;
    }

    public async Task<BatchUpdateResultDto> BatchUpdateBlocksAsync(Guid documentId, List<BatchUpdateBlockDto> blocks, int? expectedVersion = null)
    {
        _logger.LogInformation("BatchUpdateBlocksAsync: Starting for document {DocumentId} with {Count} blocks", documentId, blocks.Count);

        var incomingIds = blocks.Select(b => b.Id).ToHashSet();
        _logger.LogDebug("BatchUpdateBlocksAsync: Block IDs to process: {BlockIds}", string.Join(", ", incomingIds));

        // Fetch ALL existing blocks for this document so we can detect deletions
        var allExistingBlocks = await _context.Blocks
            .Where(b => b.DocumentId == documentId)
            .ToListAsync();

        var existingDict = allExistingBlocks.ToDictionary(b => b.Id);

        _logger.LogInformation("BatchUpdateBlocksAsync: Found {ExistingCount} existing blocks in database", allExistingBlocks.Count);

        var resultBlocks = new List<Block>();
        var createdCount = 0;
        var updatedCount = 0;

        // Once for the whole batch, not once per block. A document's macros do
        // not change while its blocks are being written, and the common batch
        // is a couple of hundred paragraphs that would each pay for a query
        // returning the same string.
        var batchTouchesEquations = blocks.Any(b =>
            IsEquationType(b.Type) ||
            (existingDict.TryGetValue(b.Id, out var existing) && IsEquationType(existing.Type)));
        var macros = await GetDocumentMacrosAsync(documentId, batchTouchesEquations);

        foreach (var update in blocks)
        {
            if (existingDict.TryGetValue(update.Id, out var block))
            {
                // Update existing block
                _logger.LogDebug("BatchUpdateBlocksAsync: Updating existing block {BlockId}", update.Id);
                if (update.Type != null) block.Type = update.Type;
                if (update.Content.HasValue) block.Content = BlockContentNormaliser.Normalise(block.Type, update.Content.Value, macros);
                if (update.SortOrder.HasValue) block.SortOrder = update.SortOrder.Value;
                if (update.ParentId.HasValue) block.ParentId = update.ParentId.Value;
                if (update.Depth.HasValue) block.Depth = update.Depth.Value;
                block.UpdatedAt = DateTime.UtcNow;
                resultBlocks.Add(block);
                updatedCount++;
            }
            else
            {
                // Create new block
                _logger.LogInformation("BatchUpdateBlocksAsync: Creating NEW block {BlockId} of type {Type}", update.Id, update.Type ?? "paragraph");
                var newBlock = new Block
                {
                    Id = update.Id,
                    DocumentId = documentId,
                    Type = update.Type ?? "paragraph",
                    Content = update.Content.HasValue
                        ? BlockContentNormaliser.Normalise(update.Type ?? "paragraph", update.Content.Value, macros)
                        : JsonDocument.Parse("{}"),
                    SortOrder = update.SortOrder ?? 0,
                    ParentId = update.ParentId ?? null,
                    Depth = update.Depth ?? 0,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                };
                _context.Blocks.Add(newBlock);
                resultBlocks.Add(newBlock);
                createdCount++;
            }
        }

        // Delete blocks that exist in DB but are NOT in the client's payload (user deleted them)
        var blocksToDelete = allExistingBlocks
            .Where(b => !incomingIds.Contains(b.Id))
            .ToList();

        if (blocksToDelete.Count > 0)
        {
            _logger.LogInformation("BatchUpdateBlocksAsync: Deleting {DeleteCount} orphaned blocks", blocksToDelete.Count);
            _context.Blocks.RemoveRange(blocksToDelete);
        }

        // Update document timestamp + apply the optimistic-concurrency
        // guard. Version is a concurrency token: bumping it makes the
        // document UPDATE conditional, and overriding the original value
        // with the client's expected version means a stale cross-device
        // write throws DbUpdateConcurrencyException — the whole batch
        // (blocks included) then rolls back.
        var document = await FreshDocumentAsync(documentId);
        if (document != null)
        {
            document.UpdatedAt = DateTime.UtcNow;
            document.LastAutoSavedAt = DateTime.UtcNow;
            document.Version += 1;
            if (expectedVersion.HasValue)
                _context.Entry(document).Property(d => d.Version).OriginalValue = expectedVersion.Value;

            // Title block is the single source of truth for the document name
            // (and LaTeX/Typst \title). Continuous sync goes through this
            // batch path — without this, top-bar title and Title-block title
            // drift after in-canvas Title edits.
            SyncDocumentTitleFromTitleBlock(document, resultBlocks);
        }

        _logger.LogInformation("BatchUpdateBlocksAsync: About to SaveChanges - Created: {Created}, Updated: {Updated}, Deleted: {Deleted}",
            createdCount, updatedCount, blocksToDelete.Count);

        // The editor's save past a cap of a new document: refused, nothing written (8 Dec 2026).
        await EnsureWithinCapsAsync(documentId);

        await _context.SaveChangesAsync();

        _logger.LogInformation("BatchUpdateBlocksAsync: SaveChanges completed successfully for document {DocumentId}", documentId);

        // Invalidate preview cache
        await _previewCacheService.InvalidateCacheAsync(documentId);

        // Hand back the bumped version so the client carries it into
        // the next sync.
        var newVersion = document?.Version ?? 0;
        return new BatchUpdateResultDto(
            resultBlocks.OrderBy(b => b.SortOrder).Select(MapToDto).ToList(),
            newVersion);
    }

    /// <summary>
    /// New blocks after <paramref name="afterBlockId"/> (null: at the end), every other block left as it is
    /// (launch-bot #148, 18 Nov 2026). A paste sent the whole document through <see cref="BatchUpdateBlocksAsync"/>
    /// with every block's sort order rewritten, so each paste on a 600-block document updated 600 rows. Now an
    /// insert at the end touches no existing row, one in a gap fits in it, and otherwise only the blocks after the
    /// insert are shifted. Existing sort orders with ties fall back to the old renumbering, so the order is never
    /// guessed. Same version guard, normalisation, title sync and cache invalidation as the batch.
    /// </summary>
    public async Task<BatchUpdateResultDto> InsertBlocksAsync(Guid documentId, Guid? afterBlockId, List<BatchUpdateBlockDto> newBlocks, int? expectedVersion = null)
    {
        var all = await _context.Blocks.Where(b => b.DocumentId == documentId).ToListAsync();
        var ordered = all.OrderBy(b => b.SortOrder).ToList();
        var at = ordered.Count;
        if (afterBlockId is { } after)
        {
            var i = ordered.FindIndex(b => b.Id == after);
            if (i < 0) throw new KeyNotFoundException($"No block {after} in document {documentId}");
            at = i + 1;
        }

        var now = DateTime.UtcNow;
        var count = newBlocks.Count;
        var ties = ordered.Zip(ordered.Skip(1)).Any(p => p.First.SortOrder == p.Second.SortOrder);
        int first;
        if (ties)
        {
            // The old way: everything renumbered 0…n around the insert.
            for (var k = 0; k < ordered.Count; k++)
            {
                var sort = k < at ? k : k + count;
                if (ordered[k].SortOrder != sort) { ordered[k].SortOrder = sort; ordered[k].UpdatedAt = now; }
            }
            first = at;
        }
        else
        {
            first = at == 0 ? Math.Max(0, ordered.Count == 0 ? 0 : ordered[0].SortOrder - count) : ordered[at - 1].SortOrder + 1;
            if (at < ordered.Count && ordered[at].SortOrder < first + count)
            {
                // No room before the next block: it and the ones after it move down by what is missing, in order.
                var shift = first + count - ordered[at].SortOrder;
                for (var k = at; k < ordered.Count; k++) { ordered[k].SortOrder += shift; ordered[k].UpdatedAt = now; }
            }
        }

        var macros = await GetDocumentMacrosAsync(documentId, newBlocks.Any(b => IsEquationType(b.Type)));
        var created = new List<Block>();
        for (var k = 0; k < count; k++)
        {
            var dto = newBlocks[k];
            var type = dto.Type ?? "paragraph";
            var block = new Block
            {
                Id = dto.Id,
                DocumentId = documentId,
                Type = type,
                Content = dto.Content.HasValue ? BlockContentNormaliser.Normalise(type, dto.Content.Value, macros) : JsonDocument.Parse("{}"),
                SortOrder = first + k,
                ParentId = dto.ParentId,
                Depth = dto.Depth ?? 0,
                CreatedAt = now,
                UpdatedAt = now,
            };
            _context.Blocks.Add(block);
            created.Add(block);
        }

        var resultBlocks = ordered.Take(at).Concat(created).Concat(ordered.Skip(at)).ToList();
        var document = await FreshDocumentAsync(documentId);
        if (document != null)
        {
            document.UpdatedAt = now;
            document.LastAutoSavedAt = now;
            document.Version += 1;
            if (expectedVersion.HasValue)
                _context.Entry(document).Property(d => d.Version).OriginalValue = expectedVersion.Value;
            SyncDocumentTitleFromTitleBlock(document, resultBlocks);
        }

        await EnsureWithinCapsAsync(documentId);
        await _context.SaveChangesAsync();
        await _previewCacheService.InvalidateCacheAsync(documentId);
        return new BatchUpdateResultDto(resultBlocks.Select(MapToDto).ToList(), document?.Version ?? 0);
    }

    public async Task<List<BlockDto>> ReorderBlocksAsync(Guid documentId, List<Guid> blockIds)
    {
        var blocks = await _context.Blocks
            .Where(b => b.DocumentId == documentId && blockIds.Contains(b.Id))
            .ToDictionaryAsync(b => b.Id);

        for (int i = 0; i < blockIds.Count; i++)
        {
            if (blocks.TryGetValue(blockIds[i], out var block))
            {
                block.SortOrder = i;
                block.UpdatedAt = DateTime.UtcNow;
            }
        }

        // Update document timestamp and version (see BumpVersion).
        var document = await FreshDocumentAsync(documentId);
        if (document != null) { document.UpdatedAt = DateTime.UtcNow; BumpVersion(document); }

        await _context.SaveChangesAsync();

        // Invalidate preview cache
        await _previewCacheService.InvalidateCacheAsync(documentId);

        return blocks.Values.OrderBy(b => b.SortOrder).Select(MapToDto).ToList();
    }

    // DB-driven per-block type convert. Extracts text from the old content
    // inline in SQL (handles paragraph/heading/equation/code/list items/
    // table cells/theorem/abstract/blockquote shapes) and rebuilds the new
    // content for the target type, preserving the text. Prevents the old
    // behaviour of replacing a table with a blank paragraph — a 1x2
    // "Name: John" table now becomes a paragraph with "Name — John".
    public async Task<BlockDto?> ConvertBlockAsync(Guid documentId, Guid blockId, string newType)
    {
        // Allow-list — matches REASSIGNABLE_TYPES in the frontend. Anything
        // else falls through to the default-content reset (no text carry).
        var textCarrierTypes = new HashSet<string> { "paragraph", "heading", "list", "code", "blockquote", "abstract", "theorem", "equation" };
        var resetsContent = !textCarrierTypes.Contains(newType);
        // A paragraph made an equation, figure or table counts toward that cap (8 Dec 2026).
        await EnsureWithinCapsAsync(documentId, retype: new Dictionary<Guid, string> { [blockId] = newType });

        if (resetsContent)
        {
            var defaultContent = _blockTypeService.GetDefaultContent(newType);
            await _context.Blocks
                .Where(b => b.DocumentId == documentId && b.Id == blockId)
                .ExecuteUpdateAsync(b => b
                    .SetProperty(x => x.Type, newType)
                    .SetProperty(x => x.Content, defaultContent)
                    .SetProperty(x => x.UpdatedAt, DateTime.UtcNow));
        }
        else
        {
            // One UPDATE: reads old content inline via jsonb operators,
            // flattens to a text scalar, rebuilds the new content shape
            // via jsonb_build_object based on the target type. Zero rows
            // transit .NET memory.
            const string sql = @"
WITH src AS (
  SELECT
    COALESCE(
      NULLIF(content->>'text', ''),
      NULLIF(content->>'title', ''),
      NULLIF(content->>'caption', ''),
      NULLIF(content->>'code', ''),
      NULLIF(content->>'latex', ''),
      NULLIF(content->>'name', ''),
      CASE WHEN jsonb_typeof(content->'items') = 'array'
        THEN (
          SELECT string_agg(item_text, E'\n')
          FROM jsonb_array_elements_text(content->'items') AS item_text
          WHERE item_text <> ''
        )
      END,
      CASE WHEN jsonb_typeof(content->'rows') = 'array'
        THEN (
          SELECT string_agg(cell_text, ' — ')
          FROM jsonb_array_elements(content->'rows') WITH ORDINALITY AS r(row_val, row_idx),
               jsonb_array_elements_text(r.row_val) AS cell_text
          WHERE cell_text <> ''
        )
      END,
      ''
    ) AS text
  FROM blocks
  WHERE document_id = @doc AND id = @id
)
UPDATE blocks b
SET type = @new_type,
    content = CASE @new_type
      WHEN 'paragraph'  THEN jsonb_build_object('text', (SELECT text FROM src))
      WHEN 'heading'    THEN jsonb_build_object('text', (SELECT text FROM src), 'level', 1)
      WHEN 'list'       THEN jsonb_build_object(
                                'items', CASE WHEN (SELECT text FROM src) = '' THEN '[]'::jsonb
                                              ELSE jsonb_build_array((SELECT text FROM src)) END,
                                'ordered', false)
      WHEN 'code'       THEN jsonb_build_object('code', (SELECT text FROM src), 'language', '')
      WHEN 'blockquote' THEN jsonb_build_object('text', (SELECT text FROM src))
      WHEN 'abstract'   THEN jsonb_build_object('text', (SELECT text FROM src))
      WHEN 'theorem'    THEN jsonb_build_object('text', (SELECT text FROM src), 'theoremType', 'theorem', 'title', '', 'label', '')
      WHEN 'equation'   THEN jsonb_build_object('latex', (SELECT text FROM src), 'equationMode', 'display')
      ELSE b.content
    END,
    updated_at = NOW()
WHERE b.document_id = @doc AND b.id = @id;";

            await _context.Database.ExecuteSqlRawAsync(sql,
                new Npgsql.NpgsqlParameter("doc", documentId),
                new Npgsql.NpgsqlParameter("id", blockId),
                new Npgsql.NpgsqlParameter("new_type", newType));
        }

        await TouchDocumentSqlAsync(documentId);
        await _previewCacheService.InvalidateCacheAsync(documentId);

        _logger.LogInformation("ConvertBlockAsync: Block {BlockId} converted to type {NewType} in document {DocumentId}",
            blockId, newType, documentId);

        var updated = await _context.Blocks
            .Where(b => b.DocumentId == documentId && b.Id == blockId)
            .FirstOrDefaultAsync();
        return updated == null ? null : MapToDto(updated);
    }

    // Tier 1 bulk-convert — DB-driven throughout. The block content (JSONB)
    // never transits .NET memory: we pull a tiny type/id projection to
    // decide the heuristic, then do one UPDATE (with a CTE that reads the
    // old content inline) and one bulk DELETE. Three round-trips, zero
    // entity materialisation — consistent with the import pipeline rule.
    public async Task<BatchConvertResultDto?> BatchConvertAsync(Guid documentId, BatchConvertBlocksDto dto)
    {
        if (dto.BlockIds.Count == 0) return null;

        // Tiny projection — types + sort order, no JSONB — to drive the
        // heading-as-label heuristic and existence check.
        var metas = await _context.Blocks
            .Where(b => b.DocumentId == documentId && dto.BlockIds.Contains(b.Id))
            .OrderBy(b => b.SortOrder)
            .Select(b => new { b.Id, b.Type })
            .ToListAsync();

        if (metas.Count != dto.BlockIds.Count) return null;

        switch (dto.Action)
        {
            case "to_list":
                return await ConvertToListSqlAsync(documentId, metas.Select(m => (m.Id, m.Type)).ToList(), ordered: false);
            case "to_ordered_list":
                return await ConvertToListSqlAsync(documentId, metas.Select(m => (m.Id, m.Type)).ToList(), ordered: true);
            case "merge_paragraph":
                return await MergeParagraphSqlAsync(documentId, metas.Select(m => m.Id).ToList());
            case "reheading":
                if (dto.HeadingLevel is null or < 1 or > 6) return null;
                return await ReheadingSqlAsync(documentId, metas.Where(m => m.Type == "heading").Select(m => m.Id).ToList(), dto.HeadingLevel.Value);
            default:
                return null;
        }
    }

    // Pure-SQL fold: CTE reads the old content text columns, aggregates
    // into a jsonb array, and UPDATEs the host block's content + type.
    // Heading-as-label heuristic: when metas[0] is heading and the rest
    // are non-heading, keep metas[0] untouched and fold the tail.
    private async Task<BatchConvertResultDto> ConvertToListSqlAsync(Guid documentId, List<(Guid Id, string Type)> metas, bool ordered)
    {
        var treatFirstAsLabel = metas.Count >= 2
            && metas[0].Type == "heading"
            && metas.Skip(1).All(m => m.Type != "heading");

        var foldIds = (treatFirstAsLabel ? metas.Skip(1) : metas).Select(m => m.Id).ToArray();
        var hostId = foldIds[0];
        var deleteIds = foldIds.Skip(1).ToArray();

        // CTE picks text from the first populated string field per row,
        // aggregates into a jsonb array in sort order, and the UPDATE sets
        // content = { items, ordered }. The fold-set rows are read in SQL
        // only — no EF materialization.
        // When a folded row is already a list, expand its items[] so the
        // merged list inherits every child item instead of flattening to
        // empty. Same pattern used on the import_block_reviews side.
        const string sql = @"
WITH fold AS (
  SELECT id,
         sort_order,
         CASE
           WHEN jsonb_typeof(content->'items') = 'array'
             THEN content->'items'
           ELSE jsonb_build_array(
             COALESCE(
               NULLIF(content->>'text', ''),
               NULLIF(content->>'title', ''),
               NULLIF(content->>'caption', ''),
               NULLIF(content->>'code', ''),
               NULLIF(content->>'latex', ''),
               NULLIF(content->>'name', ''),
               ''
             )
           )
         END AS items_arr
  FROM blocks
  WHERE document_id = @doc AND id = ANY(@fold_ids)
),
flat AS (
  SELECT item_text, f.sort_order, t.ord
  FROM fold f,
       LATERAL jsonb_array_elements_text(f.items_arr) WITH ORDINALITY AS t(item_text, ord)
  WHERE item_text <> ''
)
UPDATE blocks b
SET type = 'list',
    content = jsonb_build_object(
      'items',   COALESCE((SELECT jsonb_agg(to_jsonb(item_text) ORDER BY sort_order, ord) FROM flat), '[]'::jsonb),
      'ordered', @ordered::boolean),
    updated_at = NOW()
WHERE b.document_id = @doc AND b.id = @host;";

        await _context.Database.ExecuteSqlRawAsync(sql,
            new Npgsql.NpgsqlParameter("doc", documentId),
            new Npgsql.NpgsqlParameter("fold_ids", foldIds),
            new Npgsql.NpgsqlParameter("ordered", ordered),
            new Npgsql.NpgsqlParameter("host", hostId));

        if (deleteIds.Length > 0)
        {
            await _context.Blocks
                .Where(b => b.DocumentId == documentId && deleteIds.Contains(b.Id))
                .ExecuteDeleteAsync();
        }

        await TouchDocumentSqlAsync(documentId);
        await _previewCacheService.InvalidateCacheAsync(documentId);
        return await ProjectCreatedAsync(documentId, treatFirstAsLabel ? new[] { metas[0].Id, hostId } : new[] { hostId }, deleteIds);
    }

    private async Task<BatchConvertResultDto> MergeParagraphSqlAsync(Guid documentId, List<Guid> ids)
    {
        var hostId = ids[0];
        var deleteIds = ids.Skip(1).ToArray();

        const string sql = @"
WITH parts AS (
  SELECT sort_order,
         CASE
           WHEN jsonb_typeof(content->'items') = 'array'
             THEN (
               SELECT string_agg(item_text, E'\n')
               FROM jsonb_array_elements_text(content->'items') AS item_text
               WHERE item_text <> ''
             )
           ELSE COALESCE(
             NULLIF(content->>'text', ''),
             NULLIF(content->>'title', ''),
             NULLIF(content->>'caption', ''),
             NULLIF(content->>'code', ''),
             NULLIF(content->>'latex', ''),
             NULLIF(content->>'name', ''),
             ''
           )
         END AS text
  FROM blocks
  WHERE document_id = @doc AND id = ANY(@ids)
)
UPDATE blocks b
SET type = 'paragraph',
    content = jsonb_build_object(
      'text', COALESCE((SELECT string_agg(text, E'\n\n' ORDER BY sort_order) FROM parts WHERE text <> ''), '')),
    updated_at = NOW()
WHERE b.document_id = @doc AND b.id = @host;";

        await _context.Database.ExecuteSqlRawAsync(sql,
            new Npgsql.NpgsqlParameter("doc", documentId),
            new Npgsql.NpgsqlParameter("ids", ids.ToArray()),
            new Npgsql.NpgsqlParameter("host", hostId));

        if (deleteIds.Length > 0)
        {
            await _context.Blocks
                .Where(b => b.DocumentId == documentId && deleteIds.Contains(b.Id))
                .ExecuteDeleteAsync();
        }

        await TouchDocumentSqlAsync(documentId);
        await _previewCacheService.InvalidateCacheAsync(documentId);
        return await ProjectCreatedAsync(documentId, new[] { hostId }, deleteIds);
    }

    // Re-level: one UPDATE that rebuilds content.level for all heading rows
    // in the selection. Text is read inline from the existing content (no
    // .NET materialisation).
    private async Task<BatchConvertResultDto> ReheadingSqlAsync(Guid documentId, List<Guid> headingIds, int level)
    {
        if (headingIds.Count == 0) return new BatchConvertResultDto(Created: new List<BlockDto>(), DeletedIds: new List<Guid>());

        const string sql = @"
UPDATE blocks b
SET content = jsonb_build_object(
      'text', COALESCE(b.content->>'text', ''),
      'level', @level::int),
    updated_at = NOW()
WHERE b.document_id = @doc AND b.id = ANY(@ids) AND b.type = 'heading';";

        await _context.Database.ExecuteSqlRawAsync(sql,
            new Npgsql.NpgsqlParameter("doc", documentId),
            new Npgsql.NpgsqlParameter("ids", headingIds.ToArray()),
            new Npgsql.NpgsqlParameter("level", level));

        await TouchDocumentSqlAsync(documentId);
        await _previewCacheService.InvalidateCacheAsync(documentId);
        return await ProjectCreatedAsync(documentId, headingIds.ToArray(), Array.Empty<Guid>());
    }

    private async Task<BatchConvertResultDto> ProjectCreatedAsync(Guid documentId, Guid[] ids, Guid[] deletedIds)
    {
        var blocks = await _context.Blocks
            .Where(b => b.DocumentId == documentId && ids.Contains(b.Id))
            .OrderBy(b => b.SortOrder)
            .ToListAsync();
        return new BatchConvertResultDto(
            Created: blocks.Select(MapToDto).ToList(),
            DeletedIds: deletedIds.ToList());
    }

    // Every write to a document's blocks advances its version. The Flow editor
    // saves the whole document at once and the server deletes whatever that
    // save leaves out, so a write that did not advance the version was
    // invisible to it: its next save — no 409, no rebase — deleted a block
    // created here or overwrote an edit made here.
    private static void BumpVersion(Document document) => document.Version += 1;

    /// <summary>
    /// The document as it is now. A long request (Ask Lilia editing through
    /// several tool calls) keeps the document it loaded first; meanwhile an
    /// auto-version snapshot or another writer moves its Version, and every
    /// later save failed the concurrency check (11 Oct: on a phone, Lilia said
    /// "add_block keeps failing with a concurrency error" and nothing changed).
    /// A short request is unaffected: nothing is tracked yet, so this is a Find.
    /// </summary>
    private async Task<Document?> FreshDocumentAsync(Guid documentId)
    {
        var tracked = _context.ChangeTracker.Entries<Document>().FirstOrDefault(e => e.Entity.Id == documentId);
        if (tracked is null) return await _context.Documents.FindAsync(documentId);
        await tracked.ReloadAsync();
        return tracked.State == EntityState.Detached ? null : tracked.Entity;
    }

    private async Task TouchDocumentSqlAsync(Guid documentId)
    {
        // The raw-SQL paths (convert, merge, re-level) advance it too.
        await _context.Documents
            .Where(d => d.Id == documentId)
            .ExecuteUpdateAsync(d => d
                .SetProperty(x => x.UpdatedAt, DateTime.UtcNow)
                .SetProperty(x => x.Version, x => x.Version + 1));
    }

    private static BlockDto MapToDto(Block b)
    {
        return new BlockDto(
            b.Id,
            b.DocumentId,
            b.Type,
            b.Content.RootElement,
            b.SortOrder,
            b.ParentId,
            b.Depth,
            b.CreatedAt,
            b.UpdatedAt
        );
    }

    /// <summary>
    /// If <paramref name="block"/> is a Title block with a non-empty title,
    /// copy it onto <paramref name="document"/>.Title.
    /// </summary>
    private static void SyncDocumentTitleFromTitleBlock(Document document, Block block)
    {
        if (!string.Equals(block.Type, BlockTypes.Title, StringComparison.OrdinalIgnoreCase))
            return;
        TryReadTitleField(block, out var newTitle);
        // The document's name holds 255 characters; the Title block holds the full title (the PDF prints it). A longer
        // title made saving the block fail with a database error, a 500 (the document sweep, E-040, 15 Nov 2026).
        if (!string.IsNullOrWhiteSpace(newTitle))
            document.Title = DocumentNameOf(newTitle);
    }

    /// <summary>
    /// Prefer the first Title block in <paramref name="blocks"/> as the
    /// document name. Used by the continuous-sync batch path.
    /// </summary>
    private static void SyncDocumentTitleFromTitleBlock(Document document, IEnumerable<Block> blocks)
    {
        var titleBlock = blocks.FirstOrDefault(b =>
            string.Equals(b.Type, BlockTypes.Title, StringComparison.OrdinalIgnoreCase));
        if (titleBlock is null) return;
        SyncDocumentTitleFromTitleBlock(document, titleBlock);
    }

    /// <summary>The documents table's limit on a document's name.</summary>
    internal const int DocumentNameMaxLength = 255;

    /// <summary>A title as a document name: trimmed, and cut at a word under the 255-character limit, with an ellipsis.</summary>
    internal static string DocumentNameOf(string title)
    {
        var t = title.Trim();
        if (t.Length <= DocumentNameMaxLength) return t;
        var cut = t[..(DocumentNameMaxLength - 1)];
        var space = cut.LastIndexOf(' ');
        if (space > DocumentNameMaxLength / 2) cut = cut[..space];
        return cut.TrimEnd() + "…";
    }

    private static bool TryReadTitleField(Block block, out string? title)
    {
        title = null;
        try
        {
            var root = block.Content.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (!root.TryGetProperty("title", out var tp) || tp.ValueKind != JsonValueKind.String)
                return false;
            title = tp.GetString();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
