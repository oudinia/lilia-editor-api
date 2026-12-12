using System.Security.Cryptography;
using System.Text.Json;
using Lilia.Api.Models.Documents;
using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Lilia.Engines;
using Lilia.Engines.Themes;

namespace Lilia.Api.Services;

public class DocumentService : IDocumentService
{
    private readonly LiliaDbContext _context;
    private readonly ILogger<DocumentService> _logger;
    private readonly IAiService _aiService;
    private readonly IEntitlementService? _entitlements;
    private readonly DocumentCapLock? _capLock;
    private readonly IPreviewCacheService? _previewCache;
    // Who a document is shared with is Sharing's to say (2 Nov 2026, the bounded contexts, step 3).
    private readonly Lilia.Api.Directories.ISharingDirectory _sharing;
    private readonly Lilia.Api.Directories.ITeamDirectory _teams;
    private readonly IDocumentAccess _access;

    public DocumentService(LiliaDbContext context, ILogger<DocumentService> logger, IAiService aiService,
        Lilia.Api.Directories.ISharingDirectory sharing, IDocumentAccess access, Lilia.Api.Directories.ITeamDirectory teams,
        IEntitlementService? entitlements = null, IPreviewCacheService? previewCache = null, DocumentCapLock? capLock = null)
    {
        _capLock = capLock;
        _context = context;
        _sharing = sharing;
        _teams = teams;
        _access = access;
        _logger = logger;
        _aiService = aiService;
        _entitlements = entitlements;
        _previewCache = previewCache;
    }

    /// <summary>Refuses a new document when the plan's documents are used (and limits are enforced).</summary>
    private Task EnsureRoomForDocumentAsync(string userId) =>
        _entitlements?.EnsureCanCreateDocumentAsync(userId) ?? Task.CompletedTask;

    /// <summary>
    /// Generate (or regenerate) the document's one-sentence AI gist and persist it.
    /// On-demand only — never on the autosave hot path. Owner-only, AI-gated.
    /// Returns the new summary, or null if the doc isn't found / not owned.
    /// </summary>
    public async Task<string?> GenerateSummaryAsync(Guid id, string userId)
    {
        var doc = await _context.Documents
            .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
            .FirstOrDefaultAsync(d => d.Id == id && d.OwnerId == userId && d.DeletedAt == null);
        if (doc == null) return null;

        // Pull a cheap text sample: title + plaintext of the first blocks (cap ~3k chars).
        var sb = new System.Text.StringBuilder();
        foreach (var block in doc.Blocks)
        {
            var text = BlockPlainText(block.Content);
            if (!string.IsNullOrWhiteSpace(text))
            {
                sb.Append(text).Append('\n');
                if (sb.Length > 3000) break;
            }
        }
        var content = sb.ToString().Trim();

        string summary;
        if (string.IsNullOrWhiteSpace(content))
        {
            summary = "Empty document — nothing written yet.";
        }
        else
        {
            try
            {
                summary = await _aiService.GenerateOneLinerAsync(doc.Title, content);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "One-liner generation failed for document {DocumentId}", id);
                return null;
            }
        }

        doc.AiSummary = string.IsNullOrWhiteSpace(summary) ? null : summary;
        doc.AiSummaryGeneratedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        return doc.AiSummary;
    }

    /// <summary>Best-effort plaintext from a block's ProseMirror-ish content JSON.</summary>
    private static string BlockPlainText(JsonDocument? content)
    {
        if (content == null) return string.Empty;
        try
        {
            var root = content.RootElement;
            if (root.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String)
                return t.GetString() ?? string.Empty;
            var parts = new List<string>();
            void Walk(JsonElement el)
            {
                if (el.ValueKind == JsonValueKind.Object)
                {
                    if (el.TryGetProperty("text", out var tt) && tt.ValueKind == JsonValueKind.String)
                        parts.Add(tt.GetString() ?? string.Empty);
                    if (el.TryGetProperty("content", out var c) && c.ValueKind == JsonValueKind.Array)
                        foreach (var ch in c.EnumerateArray()) Walk(ch);
                }
                else if (el.ValueKind == JsonValueKind.Array)
                {
                    foreach (var ch in el.EnumerateArray()) Walk(ch);
                }
            }
            Walk(root);
            return string.Join(" ", parts).Trim();
        }
        catch
        {
            return string.Empty;
        }
    }

    public async Task<PaginatedResult<DocumentListDto>> GetDocumentsPaginatedAsync(
        string userId,
        int page = 1,
        int pageSize = 20,
        string? search = null,
        Guid? labelId = null,
        string sortBy = "updatedAt",
        string sortDir = "desc",
        string? scope = null,
        int? skip = null)
    {
        // Ensure valid pagination params
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        // The documents this user may see, gathered first: owned, shared with them, shared with a
        // group they are in, in a team they are in. Each part reads its own index. Written as
        // owner OR EXISTS(…) OR EXISTS(…), Postgres checked every document in the database against
        // the user: ~100 ms for a user with three documents among 11,000 (18 Oct, the request
        // timings), and growing with every author. As a UNION of ids, ~1 ms. The shares (with the user,
        // with a group they are in) come from Sharing as a list of ids, read by primary key here.
        var sharedIds = await _sharing.DocumentsSharedWithAsync(userId, throughGroups: true);
        var userTeams = (await _teams.TeamsOfAsync(userId)).Select(t => (Guid?)t).ToList();
        var visible = _context.Documents.Where(x => x.OwnerId == userId).Select(x => x.Id)
            .Union(_context.Documents.Where(x => sharedIds.Contains(x.Id)).Select(x => x.Id))
            .Union(_context.Documents.Where(x => x.TeamId != null && userTeams.Contains(x.TeamId)).Select(x => x.Id));

        var query = _context.Documents
            .Include(d => d.Owner)
            .Include(d => d.DocumentLabels)
                .ThenInclude(dl => dl.Label)
            .Where(d => d.DeletedAt == null)
            .Where(d => !d.IsTemplate)
            .Where(d => !d.IsPlayground) // FT-SANDBOX-SCOPE: sandbox docs never in real lists
            // Lilia for Typst (12 Dec 2026, PoC 1): a Typst document is listed by its own app, never here.
            .Where(d => d.App == DocumentApps.Latex)
            .Where(d => visible.Contains(d.Id))
            // "Remove from my documents" — shared with them, but not listed.
            .Where(d => !_context.DocumentHides.Any(h => h.DocumentId == d.Id && h.UserId == userId));

        // Home's "Shared with you" and Documents' Owned / Shared with me tabs: filtered here, so a
        // page holds 20 of them rather than the shared ones among 20 of everything.
        if (string.Equals(scope, "mine", StringComparison.OrdinalIgnoreCase))
            query = query.Where(d => d.OwnerId == userId);
        else if (string.Equals(scope, "shared", StringComparison.OrdinalIgnoreCase))
            query = query.Where(d => d.OwnerId != userId);

        if (!string.IsNullOrWhiteSpace(search))
        {
            query = query.Where(d => d.Title.ToLower().Contains(search.ToLower()));
        }

        if (labelId.HasValue)
        {
            query = query.Where(d => d.DocumentLabels.Any(dl => dl.LabelId == labelId.Value));
        }

        // Get total count before pagination
        var totalCount = await query.CountAsync();

        // Apply sorting
        query = (sortBy.ToLower(), sortDir.ToLower()) switch
        {
            // The MCP connector's orders (16 Nov 2026): the last change, and the owner's "documents
            // ordered by max warnings". Each ends on the id, so an offset never repeats or skips one.
            ("changed", _) => query.OrderByDescending(d => d.UpdatedAt).ThenBy(d => d.Id),
            ("warnings", _) => query.OrderByDescending(d => d.ValidationWarningCount).ThenByDescending(d => d.ValidationErrorCount)
                .ThenByDescending(d => d.UpdatedAt).ThenBy(d => d.Id),
            ("errors", _) => query.OrderByDescending(d => d.ValidationErrorCount).ThenByDescending(d => d.ValidationWarningCount)
                .ThenByDescending(d => d.UpdatedAt).ThenBy(d => d.Id),
            ("title", "asc") => query.OrderBy(d => d.Title),
            ("title", _) => query.OrderByDescending(d => d.Title),
            ("createdat", "asc") => query.OrderBy(d => d.CreatedAt),
            ("createdat", _) => query.OrderByDescending(d => d.CreatedAt),
            ("updatedat", "asc") => query.OrderBy(d => d.UpdatedAt),
            (_, "asc") => query.OrderBy(d => d.LastOpenedAt ?? d.UpdatedAt),
            _ => query.OrderByDescending(d => d.LastOpenedAt ?? d.UpdatedAt)
        };

        // Apply pagination
        var documents = await query
            .Skip(skip is { } from ? Math.Max(0, from) : (page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        // Get block counts for these documents
        var documentIds = documents.Select(d => d.Id).ToList();
        var blockCounts = await _context.Blocks
            .Where(b => documentIds.Contains(b.DocumentId))
            .GroupBy(b => b.DocumentId)
            .Select(g => new { DocumentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.DocumentId, x => x.Count);

        // Get section counts and outlines (heading blocks)
        var headingBlocks = await _context.Blocks
            .Where(b => documentIds.Contains(b.DocumentId) && b.Type == BlockTypes.Heading)
            .OrderBy(b => b.SortOrder)
            .Select(b => new { b.DocumentId, b.Content })
            .ToListAsync();

        var sectionCounts = headingBlocks
            .GroupBy(b => b.DocumentId)
            .ToDictionary(g => g.Key, g => g.Count());

        var outlines = headingBlocks
            .GroupBy(b => b.DocumentId)
            .ToDictionary(
                g => g.Key,
                g => g.Select(b => ExtractOutlineItem(b.Content)).Where(o => o != null).ToList()
            );

        // Determine user's role per document
        var collaboratorRoles = await _sharing.RolesOfAsync(userId, documentIds);

        // Teams whose documents the user may edit (their team role writes).
        var teamIds = documents.Where(d => d.TeamId != null && d.OwnerId != userId)
            .Select(d => d.TeamId!.Value).Distinct().ToList();
        var writableTeams = (await _teams.PermissionsInAsync(userId, teamIds))
            .Where(x => x.Value.Contains(Permissions.Write))
            .Select(x => x.Key)
            .ToHashSet();
        // The teams' names, for the list's team column: Teams' to say (3 Nov 2026, step 5).
        var teamNames = await _teams.NamesOfAsync(documents.Where(d => d.TeamId != null).Select(d => d.TeamId!.Value));
        // Read-only over the owner's plan limit (4d): the rail shows a lock. Per owner on this page.
        var locked = new HashSet<Guid>();
        if (_entitlements is not null)
            foreach (var ownerId in documents.Select(d => d.OwnerId).Distinct())
                locked.UnionWith(await _entitlements.PlanLockedDocumentsAsync(ownerId));
        // Over a per-document cap (8 Dec 2026, #312): the card shows it, as it shows the plan lock.
        var capLocks = _capLock is null ? new Dictionary<Guid, CapLockDto>()
            : await _capLock.OfManyAsync(documents);

        var items = documents.Select(d =>
        {
            string role;
            if (d.OwnerId == userId)
                role = "owner";
            else if (collaboratorRoles.TryGetValue(d.Id, out var roleName) && roleName is RoleNames.Owner or RoleNames.Editor)
                role = roleName;
            else if (d.TeamId is { } teamId && writableTeams.Contains(teamId))
                role = RoleNames.Editor;
            else if (roleName != null)
                role = roleName;
            else
                role = "viewer"; // group access fallback

            return new DocumentListDto(
                d.Id,
                d.Title,
                d.OwnerId,
                d.Owner?.Name,
                d.TeamId,
                d.TeamId is { } team ? teamNames.GetValueOrDefault(team) : null,
                d.CreatedAt,
                d.UpdatedAt,
                d.LastOpenedAt,
                blockCounts.GetValueOrDefault(d.Id, 0),
                sectionCounts.GetValueOrDefault(d.Id, 0),
                outlines.GetValueOrDefault(d.Id, new List<OutlineItemDto?>())!.Where(o => o != null).Select(o => o!).ToList(),
                d.DocumentLabels.Select(dl => new LabelDto(
                    dl.Label.Id,
                    dl.Label.Name,
                    dl.Label.Color,
                    dl.Label.CreatedAt
                )).ToList(),
                role,
                d.ValidationErrorCount,
                d.ValidationWarningCount,
                d.ValidationCheckedAt,
                d.AiSummary,
                ReadLook(d.Look),
                locked.Contains(d.Id),
                capLocks.GetValueOrDefault(d.Id)
            );
        }).ToList();

        var totalPages = (int)Math.Ceiling((double)totalCount / pageSize);

        return new PaginatedResult<DocumentListDto>(items, page, pageSize, totalCount, totalPages);
    }

    public async Task<List<DocumentListDto>> GetDocumentsAsync(string userId, string? search = null, Guid? labelId = null)
    {
        // Legacy method - returns all documents without pagination
        var result = await GetDocumentsPaginatedAsync(userId, 1, 1000, search, labelId);
        return result.Items;
    }

    public async Task<DocumentDto?> GetDocumentAsync(Guid id, string userId)
    {
        var document = await _context.Documents
            .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
            .Include(d => d.BibliographyEntries)
            .Include(d => d.DocumentLabels)
                .ThenInclude(dl => dl.Label)
            // Lilia for Typst (12 Dec 2026, PoC 1): a Typst document has no LaTeX blocks; the LaTeX app answers "not found".
            .FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null && d.App == DocumentApps.Latex);

        if (document == null) return null;

        if (!await HasAccessAsync(id, userId, Permissions.Read))
            return null;

        // When it was last opened, written on its own (10 Dec 2026, Mohammed's report): through the tracked entity the
        // update carried the document's version check, so a save landing between the load and this write made the
        // read itself fail with 409. The stamp skips the check and never fails the read; the loaded entity is told
        // the new value as already saved, so no later save in this request writes it again.
        var openedAt = DateTime.UtcNow;
        try
        {
            await _context.Documents.Where(d => d.Id == id).ExecuteUpdateAsync(s => s.SetProperty(d => d.LastOpenedAt, openedAt));
            var stamp = _context.Entry(document).Property(d => d.LastOpenedAt);
            stamp.CurrentValue = openedAt;
            stamp.OriginalValue = openedAt;
        }
        catch (Exception ex) when (ex is DbUpdateException or InvalidOperationException or Npgsql.NpgsqlException)
        {
            _logger.LogWarning(ex, "[Documents] last-opened stamp for {DocumentId} not written", id);
        }

        var owner = await _context.Users
            .Where(u => u.Id == document.OwnerId)
            .Select(u => new { u.Name, u.Email })
            .FirstOrDefaultAsync();

        return MapToDto(document) with
        {
            Role = await RoleForAsync(document, userId),
            OwnerName = owner?.Name,
            OwnerEmail = owner?.Email,
            PlanLocked = _entitlements is not null
                && (await _entitlements.PlanLockedDocumentsAsync(document.OwnerId)).Contains(document.Id),
            // Over a per-document cap of the owner's plan (8 Dec 2026, #312), from the blocks just loaded.
            CapLock = _capLock is null ? null : await _capLock.OfAsync(document),
        };
    }

    /// <summary>
    /// "Title (copy)", then "(copy 2)", "(copy 3)"… — the first name the user
    /// doesn't already have. A suffix, so the copies sort beside the original;
    /// and a copy of a copy counts on rather than stacking "(copy) (copy)"
    /// (Olivia, documents-actions reply, 26 Sep).
    /// </summary>
    private async Task<string> CopyTitleAsync(string title, string userId)
    {
        var stem = CopySuffix.Replace(title ?? "", "");
        var prefix = stem + " (copy";
        var taken = (await _context.Documents
            .Where(d => d.OwnerId == userId && d.DeletedAt == null && d.Title.StartsWith(prefix))
            .Select(d => d.Title)
            .ToListAsync()).ToHashSet();
        var name = $"{stem} (copy)";
        for (var n = 2; taken.Contains(name); n++) name = $"{stem} (copy {n})";
        return name;
    }

    private static readonly System.Text.RegularExpressions.Regex CopySuffix =
        new(@" \(copy(?: \d+)?\)$", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>The user's role on one document, by the list's rules.</summary>
    private async Task<string> RoleForAsync(Document document, string userId)
    {
        if (document.OwnerId == userId) return "owner";
        var collaborator = await _sharing.RoleOfAsync(document.Id, userId);
        if (collaborator is RoleNames.Owner or RoleNames.Editor) return collaborator;
        // Group or team access can be more than the direct share: say what
        // the user can actually do, so the editor opens read-only only for
        // someone who can't write.
        if (await HasAccessAsync(document.Id, userId, Permissions.Write)) return RoleNames.Editor;
        return collaborator ?? RoleNames.Viewer;
    }

    /// <summary>
    /// Iter 8 — link expiry gate. An expired link is "no longer shared": the
    /// viewer gets the same 404 as a revoked link, and nothing can be copied
    /// through it. The owner can re-enable from the drawer.
    /// </summary>
    private static bool LinkIsLive(Document document) =>
        document.LinkExpiresAt is not { } expiry || expiry >= DateTime.UtcNow;

    public async Task<DocumentDto?> GetSharedDocumentAsync(string shareLink)
    {
        var document = await _context.Documents
            .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
            .Include(d => d.BibliographyEntries)
            .Include(d => d.DocumentLabels)
                .ThenInclude(dl => dl.Label)
            .FirstOrDefaultAsync(d => d.ShareLink == shareLink && d.IsPublic);

        if (document == null) return null;

        if (!LinkIsLive(document)) return null;

        return MapToDto(document);
    }

    public async Task<DocumentDto> CreateDocumentAsync(string userId, CreateDocumentDto dto)
    {
        await EnsureRoomForDocumentAsync(userId);

        // Normalise the structured class options up-front so the same value
        // applies whether we land on the structured columns (PaperSize,
        // FontSize, Columns) or the LatexDocumentClassOptions blob below.
        var paperSize = NormalisePaperSize(dto.PaperSize);
        var fontSize = NormaliseFontSize(dto.FontSize);
        var columns = NormaliseColumns(dto.Columns);

        var document = new Document
        {
            Id = Guid.NewGuid(),
            OwnerId = userId,
            TeamId = dto.TeamId,
            Title = string.IsNullOrWhiteSpace(dto.Title) ? "Untitled" : dto.Title,
            Language = Lilia.Engines.DocumentLanguage.Normalize(dto.Language) ?? Lilia.Engines.DocumentLanguage.Auto,
            PaperSize = paperSize,
            FontFamily = string.IsNullOrWhiteSpace(dto.FontFamily) ? "serif" : dto.FontFamily,
            FontSize = fontSize,
            Columns = columns,
            BalancedColumns = dto.BalancedColumns,
            DocumentCategory = string.IsNullOrWhiteSpace(dto.DocumentCategory) ? null : dto.DocumentCategory,
            LatexDocumentClass = string.IsNullOrWhiteSpace(dto.DocumentClass) ? "article" : dto.DocumentClass,
            LatexDocumentClassOptions = BuildClassOptionsString(dto),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        // Look up the class in the seeded latex_document_classes table to
        // pull DefaultEngine + RequiredPackages. Unknown / user-typed
        // classes ("Other") fall back to pdflatex with no auto-loaded
        // packages — matching the seed default for "article".
        var classRow = await _context.LatexDocumentClasses
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Slug == document.LatexDocumentClass);
        if (classRow != null)
        {
            if (!string.IsNullOrWhiteSpace(classRow.DefaultEngine))
                document.LatexEngine = classRow.DefaultEngine;
            if (!string.IsNullOrWhiteSpace(classRow.RequiredPackages))
                document.LatexPackages = classRow.RequiredPackages;
        }

        // If creating from template, copy blocks from template document
        if (dto.TemplateId.HasValue)
        {
            var templateDoc = await _context.Documents
                .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
                .FirstOrDefaultAsync(d => d.Id == dto.TemplateId.Value && d.IsTemplate);

            if (templateDoc != null)
            {
                // Copy document settings
                // A template's "en" is the old default, not a choice: the new document reads its own text.
                document.Language = templateDoc.Language is "en" or "" ? Lilia.Engines.DocumentLanguage.Auto : templateDoc.Language;
                document.PaperSize = templateDoc.PaperSize;
                document.FontFamily = templateDoc.FontFamily;
                document.FontSize = templateDoc.FontSize;
                document.Columns = templateDoc.Columns;
                document.ColumnSeparator = templateDoc.ColumnSeparator;
                document.ColumnGap = templateDoc.ColumnGap;

                // Copy blocks
                foreach (var srcBlock in templateDoc.Blocks)
                {
                    document.Blocks.Add(new Block
                    {
                        Id = Guid.NewGuid(),
                        DocumentId = document.Id,
                        Type = srcBlock.Type,
                        Content = JsonDocument.Parse(srcBlock.Content.RootElement.GetRawText()),
                        SortOrder = srcBlock.SortOrder,
                        Depth = srcBlock.Depth,
                        Path = srcBlock.Path,
                        Status = "draft",
                        Metadata = JsonDocument.Parse("{}"),
                        CreatedAt = DateTime.UtcNow,
                        UpdatedAt = DateTime.UtcNow
                    });
                }

                templateDoc.TemplateUsageCount++;
            }
        }

        // Ensure every new document has at least one paragraph block
        if (document.Blocks.Count == 0)
        {
            // The auto-seed paragraph's content MUST be a JSON object
            // (not a JSON string). The block-renderer family does
            // `content.TryGetProperty("text", ...)` against the root,
            // which throws InvalidOperationException on a String-kind
            // root and surfaces as the "Error rendering block"
            // sentinel — the symptom behind REGRESSION-001. An empty
            // object `{}` parses to a JsonValueKind.Object root that
            // every per-type renderer handles cleanly (defaulting
            // text="" when the property is absent).
            document.Blocks.Add(new Block
            {
                Id = Guid.NewGuid(),
                DocumentId = document.Id,
                Type = "paragraph",
                Content = JsonDocument.Parse("{}"),
                SortOrder = 0,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            });
        }

        _context.Documents.Add(document);
        await _context.SaveChangesAsync();

        return (await GetDocumentAsync(document.Id, userId))!;
    }

    /// <summary>
    /// FT-SANDBOX-SCOPE: create a real-but-throwaway "playground" document
    /// seeded with sample blocks — the substrate for authed editor / sharing /
    /// comments playgrounds. IsPlayground=true keeps it out of lists + quotas
    /// but loadable + editable by id, so the real editor runs against it and
    /// autosave actually persists. Reaped by the FT-SANDBOX-SCOPE cleanup.
    /// </summary>
    public async Task<DocumentDto> CreatePlaygroundDocumentAsync(string userId)
    {
        JsonDocument J(object o) => JsonDocument.Parse(JsonSerializer.Serialize(o));
        var document = new Document
        {
            Id = Guid.NewGuid(),
            OwnerId = userId,
            Title = "Editor playground",
            Language = Lilia.Engines.DocumentLanguage.Auto,
            PaperSize = "a4",
            FontFamily = "serif",
            FontSize = 12,
            Columns = 1,
            LatexDocumentClass = "article",
            IsPlayground = true,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };
        var i = 0;
        void Add(string type, object content) => document.Blocks.Add(new Block
        {
            Id = Guid.NewGuid(),
            DocumentId = document.Id,
            Type = type,
            Content = J(content),
            SortOrder = i++,
            Status = "draft",
            Metadata = JsonDocument.Parse("{}"),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });

        Add("heading", new { text = "Editor playground", level = 1 });
        Add("paragraph", new { text = "This is a real, throwaway document. Edit anything — it autosaves to the sandbox doc, but it never shows in your dashboard and doesn't count against your quota." });
        Add("heading", new { text = "Try the blocks", level = 2 });
        Add("paragraph", new { text = "Type and format, or insert blocks with + or the slash menu. Everything here is the real editor against a real document." });
        Add("equation", new { latex = "e^{i\\pi} + 1 = 0", displayMode = true });
        Add("code", new { code = "const playground = true;\nconsole.log('edit me');", language = "javascript" });
        Add("list", new { items = new[] { "Edit me", "Delete me", "Reorder me" }, ordered = false });
        Add("blockquote", new { text = "A sandbox is the best place to learn." });
        // Citations — seeded with a resolvable bib entry so the citation pill
        // (and its mode switcher: parenthetical / textual / author / year)
        // works out of the box. \citet renders textual, \citep parenthetical.
        Add("heading", new { text = "Citations", level = 2 });
        Add("paragraph", new { text = "As shown by \\citet{lila2026}, a sandbox speeds up learning \\citep{lila2026}. Click a citation to switch its style." });

        document.BibliographyEntries.Add(new BibliographyEntry
        {
            Id = Guid.NewGuid(),
            DocumentId = document.Id,
            CiteKey = "lila2026",
            EntryType = "article",
            Data = J(new { title = "Learning in a Sandbox", author = "Lila, A.", year = "2026", journal = "Journal of Practice" }),
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        });

        _context.Documents.Add(document);
        await _context.SaveChangesAsync();

        return (await GetDocumentAsync(document.Id, userId))!;
    }

    // A blank text setting clears it; stored as null, the one value for "unset". Margins read "" from
    // some writers and null from others (MCP-75), which every reader then had to treat alike.
    private static string? Unset(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public async Task<DocumentDto?> UpdateDocumentAsync(Guid id, string userId, UpdateDocumentDto dto)
    {
        var document = await _context.Documents.FindAsync(id);
        if (document == null) return null;

        if (!await HasAccessAsync(id, userId, Permissions.Write))
            return null;

        // The look is checked before anything is applied, against the class the document will
        // have after this update, so a refused look leaves the whole update unapplied.
        var lookUpdate = ResolveLookUpdate(dto, dto.DocumentClass ?? dto.LatexDocumentClass ?? document.LatexDocumentClass);

        if (dto.Title != null)
        {
            // The name holds 255 characters (like a Title block's sync, API #557); the Title block gets the full text.
            document.Title = BlockService.DocumentNameOf(dto.Title);
            // Bidirectional sync with the Title block: top-bar rename must
            // update content.title so LaTeX/Typst preview (which prefer the
            // Title block over documents.title) stays consistent.
            await SyncTitleBlockFromDocumentTitleAsync(id, dto.Title);
        }
        // A code DocumentLanguage knows, or auto; anything else leaves the language as it was.
        if (dto.Language != null && Lilia.Engines.DocumentLanguage.Normalize(dto.Language) is { } language) document.Language = language;
        if (dto.PaperSize != null) document.PaperSize = dto.PaperSize;
        if (dto.FontFamily != null) document.FontFamily = dto.FontFamily;
        if (dto.FontSize.HasValue) document.FontSize = dto.FontSize.Value;
        if (dto.Columns.HasValue) document.Columns = Math.Clamp(dto.Columns.Value, 1, 3);
        if (dto.ColumnSeparator != null) document.ColumnSeparator = dto.ColumnSeparator;
        if (dto.ColumnGap.HasValue) document.ColumnGap = dto.ColumnGap.Value;
        if (dto.LatexDocumentClass != null) document.LatexDocumentClass = dto.LatexDocumentClass;
        if (dto.LatexDocumentClassOptions != null) document.LatexDocumentClassOptions = Unset(dto.LatexDocumentClassOptions);
        if (dto.LatexPackages != null) document.LatexPackages = dto.LatexPackages;
        if (dto.CustomPreamble != null) document.CustomPreamble = Unset(dto.CustomPreamble);
        if (dto.BalancedColumns.HasValue) document.BalancedColumns = dto.BalancedColumns.Value;
        if (dto.MarginTop != null) document.MarginTop = Unset(dto.MarginTop);
        if (dto.MarginBottom != null) document.MarginBottom = Unset(dto.MarginBottom);
        if (dto.MarginLeft != null) document.MarginLeft = Unset(dto.MarginLeft);
        if (dto.MarginRight != null) document.MarginRight = Unset(dto.MarginRight);
        if (dto.HeaderText != null) document.HeaderText = Unset(dto.HeaderText);
        if (dto.FooterText != null) document.FooterText = Unset(dto.FooterText);
        if (dto.HeaderLeft != null) document.HeaderLeft = Unset(dto.HeaderLeft);
        if (dto.HeaderCenter != null) document.HeaderCenter = Unset(dto.HeaderCenter);
        if (dto.HeaderRight != null) document.HeaderRight = Unset(dto.HeaderRight);
        if (dto.FooterLeft != null) document.FooterLeft = Unset(dto.FooterLeft);
        if (dto.FooterCenter != null) document.FooterCenter = Unset(dto.FooterCenter);
        if (dto.FooterRight != null) document.FooterRight = Unset(dto.FooterRight);
        if (dto.LineSpacing.HasValue) document.LineSpacing = dto.LineSpacing.Value;
        if (dto.ParagraphIndent != null) document.ParagraphIndent = Unset(dto.ParagraphIndent);
        if (dto.PageNumbering != null) document.PageNumbering = dto.PageNumbering;
        // -1 returns to the class default; 0 numbers none; 1–5 number levels 1 to n.
        if (dto.HeadingNumbering is { } hn) document.HeadingNumbering = hn < 0 ? null : Math.Clamp(hn, 0, 5);
        // How the PDF is made (14 Nov 2026): "auto" (stored as null) or "latex"; anything else is ignored, as for
        // LatexEngine below.
        if (dto.PdfEngine?.Trim().ToLowerInvariant() is ("auto" or "latex") and var pdfEngine)
            document.PdfEngine = pdfEngine == "latex" ? "latex" : null;
        if (!string.IsNullOrWhiteSpace(dto.PaginationPolicy))
        {
            // Same shape as LatexEngine below: the DB CHECK would reject a bad
            // value, but rejecting up-front keeps it a 400 rather than a 500.
            var policy = dto.PaginationPolicy.Trim().ToLowerInvariant();
            if (policy is "ragged" or "flush")
                document.PaginationPolicy = policy;
        }
        if (dto.AiEnabled.HasValue) document.AiEnabled = dto.AiEnabled.Value;
        if (dto.ExperimentalLatexEdit.HasValue) document.ExperimentalLatexEdit = dto.ExperimentalLatexEdit.Value;
        if (!string.IsNullOrWhiteSpace(dto.LatexEngine))
        {
            // Guard against arbitrary values; DB CHECK would reject but
            // rejecting up-front gives a cleaner error to the caller.
            var engine = dto.LatexEngine.ToLowerInvariant();
            if (engine is "pdflatex" or "xelatex" or "lualatex")
                document.LatexEngine = engine;
        }

        // Documentclass-first popover fields (LILIA-131). The editor's
        // DocumentStamp popover sends DocumentClass / DocumentCategory
        // directly, plus structured Sides / TitlePage / Orientation that
        // get translated into the LatexDocumentClassOptions blob — same
        // logic as CreateDocumentAsync. Cross-team contract is locked in
        // lilia-docs/teams/2026-05-06-documentclass-first/01-shared-contract.md.
        if (dto.DocumentClass != null) document.LatexDocumentClass = dto.DocumentClass;
        if (dto.DocumentCategory != null) document.DocumentCategory = dto.DocumentCategory;
        // Rebuild the options blob when any of the three structured options
        // arrives. The popover always sends all three together, so reading
        // current values for the unprovided ones isn't strictly necessary —
        // but defensive against a partial payload from a future caller.
        if (dto.Sides != null || dto.TitlePage.HasValue || dto.Orientation != null)
        {
            var existing = ParseExistingOptions(document.LatexDocumentClassOptions);
            var sides = dto.Sides ?? existing.Sides;
            var titlePage = dto.TitlePage ?? existing.TitlePage;
            var orientation = dto.Orientation ?? existing.Orientation;
            document.LatexDocumentClassOptions = BuildClassOptionsString(sides, titlePage, orientation,
                keep: document.LatexDocumentClassOptions);
            // The preamble builder also reads the structured column, so keep the
            // two in step. The popover only ever wrote the options blob, which
            // left a document that was once landscape landscape for good.
            if (dto.Orientation != null)
                document.Orientation = string.Equals(dto.Orientation, "landscape", StringComparison.OrdinalIgnoreCase)
                    ? "landscape" : "portrait";
        }

        if (lookUpdate.Apply) document.Look = lookUpdate.Stored;
        // Collaboration safeguard (publisher templates phase 3, 25 Oct 2026): the venue and its stage are
        // the owner's to choose. A co-author changing them would change the class, the front matter and
        // the reference style under everyone; the owner decides where the paper goes.
        if (dto.PublisherProfile is not null && document.OwnerId != userId
            && !string.Equals(dto.PublisherProfile, document.PublisherProfile ?? "", StringComparison.OrdinalIgnoreCase))
            throw new PublisherOwnerOnlyException("Only the document's owner can choose its venue or stage.");
        ApplyPublisherProfile(document, dto.PublisherProfile);
        // The class version the venue was chosen with (the template update service): pinned when a
        // venue is set, cleared with it.
        if (document.PublisherProfile is null) document.PublisherTemplateVersion = null;
        else if (dto.PublisherProfile is { Length: > 0 })
            document.PublisherTemplateVersion = await Lilia.Engines.Publishers.PublisherClassVersions.InstalledAsync(document.LatexDocumentClass!);

        document.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync();
        // The previews are built from these settings and the title: cached, they kept the old ones
        // for up to an hour after a rename or a settings change (16 Oct).
        if (_previewCache is not null) await _previewCache.InvalidateCacheAsync(id);

        return await GetDocumentAsync(id, userId);
    }

    /// <summary>
    /// A publisher profile (25 Oct 2026): an id sets the profile, its class and its options; "" clears
    /// the profile; an unknown id is refused (<see cref="PublisherProfileException"/>, 400). With no
    /// profile in the request, a class change away from the profile's class clears the profile.
    ///
    /// <para>Clearing also undoes what the profile set, when the document still has it: the class goes back to the
    /// category's own (article, report, book; moderncv for a CV) and the profile's class options go. The editor
    /// offers this as "None — Lilia's own layout", but the document stayed in revtex4-2 with [aip,preprint] (the
    /// launch bot's #118, 16 Nov 2026). A class the author changed since is left as it is.</para>
    /// </summary>
    internal static void ApplyPublisherProfile(Document document, string? requested)
    {
        if (requested is "")
        {
            if (Lilia.Engines.Publishers.PublisherProfiles.Find(document.PublisherProfile) is { } was
                && string.Equals(was.DocumentClass, document.LatexDocumentClass, StringComparison.OrdinalIgnoreCase))
            {
                document.LatexDocumentClass = (document.DocumentCategory ?? "").ToLowerInvariant() switch
                {
                    "report" => "report",
                    "book" => "book",
                    "cv" => "moderncv",
                    _ => "article",
                };
                var profileOptions = (was.ClassOptions ?? "").Split(',').Select(o => o.Trim()).Where(o => o.Length > 0)
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var kept = (document.LatexDocumentClassOptions ?? "").Split(',').Select(o => o.Trim())
                    .Where(o => o.Length > 0 && !profileOptions.Contains(o)).ToList();
                document.LatexDocumentClassOptions = kept.Count == 0 ? null : string.Join(",", kept);
            }
            document.PublisherProfile = null;
            return;
        }
        if (requested is not null)
        {
            var profile = Lilia.Engines.Publishers.PublisherProfiles.Find(requested)
                ?? throw new PublisherProfileException($"Unknown publisher profile \"{requested}\". GET /api/publishers lists them.");
            document.PublisherProfile = profile.Id;
            document.LatexDocumentClass = profile.DocumentClass;
            document.LatexDocumentClassOptions = string.IsNullOrEmpty(profile.ClassOptions) ? null : profile.ClassOptions;
            return;
        }
        if (Lilia.Engines.Publishers.PublisherProfiles.Find(document.PublisherProfile) is { } current
            && !string.Equals(current.DocumentClass, document.LatexDocumentClass, StringComparison.OrdinalIgnoreCase))
            document.PublisherProfile = null;
    }

    /// <summary>
    /// Validate <see cref="UpdateDocumentDto.Look"/>. Absent or null: no change. Classic without
    /// table settings clears the column. Anything else must be a known, available theme (or
    /// Classic with table settings) that the class may use (<see cref="ThemeLock.ThemesFor"/>,
    /// the document's <c>lookThemes</c>); otherwise <see cref="DocumentLookException"/> (400) says
    /// what is valid. A beamer document takes Classic or a theme with a beamer version (Cerulean,
    /// Index, Exposition), and Exposition is for beamer only. A PUT that changes the class without a look is never refused: the stored look is
    /// kept and a theme the new class cannot use prints as Classic (DocumentLook.ForClass).
    /// </summary>
    internal static (bool Apply, string? Stored) ResolveLookUpdate(UpdateDocumentDto dto, string? documentClass)
    {
        if (dto.Look is not { } element || element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            return (false, null);
        var (look, errors) = DocumentLook.Validate(element);
        if (errors.Count > 0 || look is null) throw new DocumentLookException(string.Join(" ", errors));
        if (ThemeLock.Reason(documentClass) is { } locked)
        {
            // Under a publisher class tables stay ruled: a table setting is refused with the
            // reason, like a theme, never stored to be silently ignored.
            if (look.IsClassic && !look.HasTableOptions) return (true, look.ToStorage());
            throw new DocumentLookException(look.IsClassic ? $"{locked} Its tables stay ruled." : locked);
        }
        if (ThemeLock.WhyNot(documentClass, look.Theme) is { } wrongClass) throw new DocumentLookException(wrongClass);
        if (look.IsClassic) return (true, look.ToStorage());
        if (ThemeAvailability.WhyUnavailable(look.Theme, documentClass) is { } why) throw new DocumentLookException(why);
        return (true, look.ToStorage());
    }

    /// <summary>
    /// When the document name is renamed (top bar), push the new title into
    /// any Title block while preserving author/date fields.
    /// </summary>
    private async Task SyncTitleBlockFromDocumentTitleAsync(Guid documentId, string title)
    {
        if (string.IsNullOrWhiteSpace(title)) return;

        var titleBlock = await _context.Blocks
            .FirstOrDefaultAsync(b => b.DocumentId == documentId && b.Type == BlockTypes.Title);
        if (titleBlock is null) return;

        string author = "", date = "";
        try
        {
            var root = titleBlock.Content.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("author", out var a) && a.ValueKind == JsonValueKind.String)
                    author = a.GetString() ?? "";
                if (root.TryGetProperty("date", out var d) && d.ValueKind == JsonValueKind.String)
                    date = d.GetString() ?? "";
                // Skip rewrite when title already matches (avoids dirty churn), and when the name is only the block's
                // title cut to the name's 255 characters: writing it back replaced a long title with its cut form,
                // ellipsis and all, and the PDF printed that (the launch bot's #117, 16 Nov 2026).
                if (root.TryGetProperty("title", out var t) && t.GetString() is { } current
                    && (string.Equals(current.Trim(), title.Trim(), StringComparison.Ordinal)
                        || string.Equals(BlockService.DocumentNameOf(current), title.Trim(), StringComparison.Ordinal)))
                    return;
            }
        }
        catch
        {
            // Malformed content — overwrite with a clean object.
        }

        titleBlock.Content = JsonDocument.Parse(
            JsonSerializer.Serialize(new { title = title.Trim(), author, date }));
        titleBlock.UpdatedAt = DateTime.UtcNow;
    }

    public async Task<(DocumentDto? Document, SetDocumentTeamStatus Status)> SetDocumentTeamAsync(Guid id, string userId, Guid? teamId)
    {
        var document = await _context.Documents.FindAsync(id);
        if (document == null)
        {
            _logger.LogWarning(
                "SetDocumentTeam refused — document {DocumentId} not found (user {UserId})",
                id, userId);
            return (null, SetDocumentTeamStatus.DocumentNotFound);
        }
        // Only the owner can attach to or detach from a team —
        // collaborators shouldn't be able to move someone else's
        // doc into their own team.
        if (document.OwnerId != userId)
        {
            _logger.LogWarning(
                "SetDocumentTeam refused — user {UserId} is not owner of document {DocumentId} (owner={OwnerId})",
                userId, id, document.OwnerId);
            return (null, SetDocumentTeamStatus.NotOwner);
        }

        if (teamId.HasValue)
        {
            // A member of the team, or its owner: Teams' answer.
            var hasTeamAccess = await _teams.BelongsToAsync(userId, teamId.Value);
            if (!hasTeamAccess)
            {
                _logger.LogWarning(
                    "SetDocumentTeam refused — user {UserId} cannot access team {TeamId} for document {DocumentId}",
                    userId, teamId.Value, id);
                return (null, SetDocumentTeamStatus.TeamNotAccessible);
            }
        }

        document.TeamId = teamId;
        document.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();
        var dto = await GetDocumentAsync(id, userId);
        return (dto, SetDocumentTeamStatus.Ok);
    }

    public async Task<DocumentDto?> CloneSharedDocumentAsync(string shareToken, string userId)
    {
        // Public-link gate — clone is allowed only if the source
        // actually has its public link on. Prevents an old
        // revoked-link URL from cloning anything new.
        var source = await _context.Documents.FirstOrDefaultAsync(d =>
            d.ShareLink == shareToken && d.IsPublic);
        if (source == null || !LinkIsLive(source)) return null;
        // Reuse the existing clone machinery — DuplicateDocumentAsync
        // would 403 here because the requester has no collaborator
        // row, so we call it as the source's owner and then re-own
        // the result to the visitor. Cheap and avoids duplicating
        // block-copy logic.
        // The copy becomes the visitor's, so it's the visitor's plan that needs room.
        await EnsureRoomForDocumentAsync(userId);
        var clone = await DuplicateDocumentAsync(source.Id, source.OwnerId, checkPlan: false);
        if (clone == null) return null;
        var freshlyCreated = await _context.Documents.FindAsync(clone.Id);
        if (freshlyCreated == null) return null;
        freshlyCreated.OwnerId = userId;
        freshlyCreated.TeamId = null;
        // Title gets a "(Copy)" suffix from Duplicate; leave alone.
        await _context.SaveChangesAsync();
        return await GetDocumentAsync(clone.Id, userId);
    }

    public async Task<bool> DeleteDocumentAsync(Guid id, string userId)
    {
        var document = await _context.Documents.FindAsync(id);
        if (document == null) return false;

        if (!await HasAccessAsync(id, userId, Permissions.Delete))
            return false;

        document.DeletedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        return true;
    }

    public Task<DocumentDto?> DuplicateDocumentAsync(Guid id, string userId) =>
        DuplicateDocumentAsync(id, userId, checkPlan: true);

    private async Task<DocumentDto?> DuplicateDocumentAsync(Guid id, string userId, bool checkPlan)
    {
        var original = await _context.Documents
            .Include(d => d.Blocks)
            .Include(d => d.BibliographyEntries)
            .FirstOrDefaultAsync(d => d.Id == id);

        if (original == null) return null;
        if (checkPlan) await EnsureRoomForDocumentAsync(userId);

        if (!await HasAccessAsync(id, userId, Permissions.Read))
            return null;

        // Every setting comes along; identity, sharing and collaborators do
        // not. DocumentCopy holds the rule, shared with templates.
        var newDoc = DocumentCopy.Of(_context, original, userId, await CopyTitleAsync(original.Title, userId));

        _context.Documents.Add(newDoc);
        await _context.SaveChangesAsync();

        return await GetDocumentAsync(newDoc.Id, userId);
    }

    public async Task<DocumentShareResultDto?> ShareDocumentAsync(Guid id, string userId, ShareDocumentDto dto)
    {
        var document = await _context.Documents.FindAsync(id);
        if (document == null) return null;

        if (!await HasAccessAsync(id, userId, Permissions.Manage))
            return null;

        document.IsPublic = dto.IsPublic;
        if (dto.IsPublic && string.IsNullOrEmpty(document.ShareLink))
        {
            document.ShareLink = GenerateShareLink();
            document.ShareSlug = GenerateSlug(document.Title);
        }

        // Iter 8 — permission + expiry. Permission defaults to "view"
        // (the spec rules out "Can edit" via link, and "comment" is
        // reserved until the commenting layer ships). We accept the
        // value but normalize to "view" if the caller sends anything
        // outside the {view, comment} set so a typo doesn't disable
        // the link silently.
        if (!string.IsNullOrWhiteSpace(dto.Permission))
        {
            var p = dto.Permission.Trim().ToLowerInvariant();
            document.LinkPermission = (p == "comment") ? "comment" : "view";
        }
        if (dto.ClearExpiry)
        {
            document.LinkExpiresAt = null;
        }
        else if (dto.ExpiresAt.HasValue)
        {
            document.LinkExpiresAt = DateTime.SpecifyKind(dto.ExpiresAt.Value, DateTimeKind.Utc);
        }

        document.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        return new DocumentShareResultDto(
            document.ShareLink ?? "",
            document.ShareSlug,
            document.IsPublic,
            document.LinkExpiresAt,
            document.LinkPermission);
    }

    public async Task<bool> RevokeShareAsync(Guid id, string userId)
    {
        var document = await _context.Documents.FindAsync(id);
        if (document == null) return false;

        if (!await HasAccessAsync(id, userId, Permissions.Manage))
            return false;

        document.IsPublic = false;
        document.ShareLink = null;
        document.ShareSlug = null;
        document.UpdatedAt = DateTime.UtcNow;

        await _context.SaveChangesAsync();
        return true;
    }

    public async Task<bool> IsExperimentalLatexEditEnabledAsync(Guid documentId)
    {
        return await _context.Documents
            .Where(d => d.Id == documentId)
            .Select(d => d.ExperimentalLatexEdit)
            .FirstOrDefaultAsync();
    }

    // The rule lives in DocumentAccess (3 Nov 2026), so what needs only it doesn't depend on this service.
    public Task<bool> HasAccessAsync(Guid documentId, string userId, string requiredPermission) =>
        _access.CanAsync(documentId, userId, requiredPermission);

    public async Task<PaginatedResult<TrashDocumentDto>> GetTrashDocumentsPaginatedAsync(string userId, int page = 1, int pageSize = 20)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var query = _context.Documents.IgnoreQueryFilters()
            .Where(d => d.DeletedAt != null && d.OwnerId == userId)
            .OrderByDescending(d => d.DeletedAt);

        var totalCount = await query.CountAsync();

        var documents = await query
            .Skip((page - 1) * pageSize)
            .Take(pageSize)
            .ToListAsync();

        var items = documents.Select(d =>
        {
            var daysSinceDeletion = (int)(DateTime.UtcNow - d.DeletedAt!.Value).TotalDays;
            var daysUntilPurge = Math.Max(0, 30 - daysSinceDeletion);

            return new TrashDocumentDto(
                d.Id,
                d.Title,
                d.OwnerId,
                d.CreatedAt,
                d.UpdatedAt,
                d.DeletedAt.Value,
                daysUntilPurge
            );
        }).ToList();

        var totalPages = (int)Math.Ceiling((double)totalCount / pageSize);

        return new PaginatedResult<TrashDocumentDto>(items, page, pageSize, totalCount, totalPages);
    }

    public async Task<bool> HideDocumentAsync(Guid id, string userId)
    {
        var document = await _context.Documents.FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt == null);
        // The owner trashes instead; nobody hides what they can't read.
        if (document == null || document.OwnerId == userId) return false;
        if (!await HasAccessAsync(id, userId, Permissions.Read)) return false;

        if (!await _context.DocumentHides.AnyAsync(h => h.DocumentId == id && h.UserId == userId))
        {
            _context.DocumentHides.Add(new DocumentHide { DocumentId = id, UserId = userId, HiddenAt = DateTime.UtcNow });
            await _context.SaveChangesAsync();
        }
        return true;
    }

    public async Task<bool> UnhideDocumentAsync(Guid id, string userId)
    {
        var removed = await _context.DocumentHides
            .Where(h => h.DocumentId == id && h.UserId == userId)
            .ExecuteDeleteAsync();
        return removed > 0;
    }

    public async Task<bool> RestoreDocumentAsync(Guid id, string userId)
    {
        var document = await _context.Documents.IgnoreQueryFilters().FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt != null);
        if (document == null) return false;

        if (document.OwnerId != userId) return false;
        // Back in the list, it counts again: a Free account with 3 documents could hold more by trashing
        // and restoring (PROD-25, found 23 Oct). Refused like a new document when the plan's are used.
        // A blog example's copy (29 Nov 2026) is outside the count, one per example: restored while a newer copy of the
        // same example is in the list, it comes back as an ordinary document, which needs room like any other.
        if (document.ExampleSlug is { } slug
            && await _context.Documents.AnyAsync(d => d.OwnerId == userId && d.ExampleSlug == slug))
            document.ExampleSlug = null;
        if (document.ExampleSlug is null) await EnsureRoomForDocumentAsync(userId);

        document.DeletedAt = null;
        document.UpdatedAt = DateTime.UtcNow;
        await _context.SaveChangesAsync();

        return true;
    }

    public async Task<bool> PermanentDeleteDocumentAsync(Guid id, string userId)
    {
        var document = await _context.Documents.IgnoreQueryFilters().FirstOrDefaultAsync(d => d.Id == id && d.DeletedAt != null);
        if (document == null) return false;

        if (document.OwnerId != userId) return false;

        _context.Documents.Remove(document);
        await _context.SaveChangesAsync();

        return true;
    }

    public async Task<int> PurgeExpiredDocumentsAsync(int retentionDays = 30)
    {
        var cutoff = DateTime.UtcNow.AddDays(-retentionDays);

        var expiredDocuments = await _context.Documents.IgnoreQueryFilters()
            .Where(d => d.DeletedAt != null && d.DeletedAt < cutoff)
            .ToListAsync();

        if (expiredDocuments.Count == 0) return 0;

        _context.Documents.RemoveRange(expiredDocuments);
        await _context.SaveChangesAsync();

        return expiredDocuments.Count;
    }

    /// <summary>
    /// FT-SANDBOX-SCOPE reaper: hard-delete playground (sandbox) documents
    /// idle past <paramref name="ttlHours"/>. Keyed on UpdatedAt (bumped on
    /// every block/metadata write) so an actively-edited playground is never
    /// reaped mid-session — only abandoned ones. Idempotent + multi-instance
    /// safe (a second replica's DELETE just matches the already-gone rows).
    /// Blocks + related rows cascade with the document. No expires_at column
    /// needed (documents has none); idle-TTL on UpdatedAt is the expiry path.
    /// </summary>
    public async Task<int> PurgePlaygroundDocumentsAsync(int ttlHours = 24)
    {
        var cutoff = DateTime.UtcNow.AddHours(-ttlHours);

        var staleDocuments = await _context.Documents.IgnoreQueryFilters()
            .Where(d => d.IsPlayground && d.UpdatedAt < cutoff)
            .ToListAsync();

        if (staleDocuments.Count == 0) return 0;

        _context.Documents.RemoveRange(staleDocuments);
        await _context.SaveChangesAsync();

        return staleDocuments.Count;
    }

    public async Task<int> CloneStarterDocumentsAsync(string userId)
    {
        const string sampleUserId = "sample-content";

        // With limits on, four sample documents would fill a 3-document plan before the author
        // wrote a word. Those accounts start from the welcome screen's blank, template or import.
        if (_entitlements is { Enforced: true } && await _entitlements.HasFiniteDocumentLimitAsync(userId))
            return 0;

        // Only clone the curated starter set (CV, book, article, report)
        // — IsStarter is set on a small handful of sample-content docs
        // by StarterDocumentSeeder. Previously this cloned every doc
        // sample-content owned, which was 30+ research-paper fixtures
        // and made every new account look like a research lab.
        var sampleDocs = await _context.Documents
            .Include(d => d.Blocks)
            .Include(d => d.BibliographyEntries)
            .Where(d => d.OwnerId == sampleUserId && d.IsStarter && d.DeletedAt == null)
            .AsNoTracking()
            .ToListAsync();

        if (sampleDocs.Count == 0) return 0;

        foreach (var original in sampleDocs)
        {
            var newDoc = new Document
            {
                Id = Guid.NewGuid(),
                OwnerId = userId,
                Title = original.Title,
                Language = original.Language,
                PaperSize = original.PaperSize,
                FontFamily = original.FontFamily,
                FontSize = original.FontSize,
                Columns = original.Columns,
                ColumnGap = original.ColumnGap,
                ColumnSeparator = original.ColumnSeparator,
                LineSpacing = original.LineSpacing,
                ParagraphIndent = original.ParagraphIndent,
                MarginTop = original.MarginTop,
                MarginBottom = original.MarginBottom,
                MarginLeft = original.MarginLeft,
                MarginRight = original.MarginRight,
                HeaderText = original.HeaderText,
                FooterText = original.FooterText,
                PageNumbering = original.PageNumbering,
                HeadingNumbering = original.HeadingNumbering,
                PdfEngine = original.PdfEngine,
                PaginationPolicy = original.PaginationPolicy,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow
            };

            foreach (var block in original.Blocks.OrderBy(b => b.SortOrder))
            {
                newDoc.Blocks.Add(new Block
                {
                    Id = Guid.NewGuid(),
                    DocumentId = newDoc.Id,
                    Type = block.Type,
                    Content = JsonDocument.Parse(block.Content.RootElement.GetRawText()),
                    SortOrder = block.SortOrder,
                    Depth = block.Depth,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
            }

            foreach (var entry in original.BibliographyEntries)
            {
                newDoc.BibliographyEntries.Add(new BibliographyEntry
                {
                    Id = Guid.NewGuid(),
                    DocumentId = newDoc.Id,
                    CiteKey = entry.CiteKey,
                    EntryType = entry.EntryType,
                    Data = JsonDocument.Parse(entry.Data.RootElement.GetRawText()),
                    FormattedText = entry.FormattedText,
                    CreatedAt = DateTime.UtcNow,
                    UpdatedAt = DateTime.UtcNow
                });
            }

            _context.Documents.Add(newDoc);
        }

        await _context.SaveChangesAsync();

        _logger.LogInformation("[Onboarding] Cloned {Count} starter documents for user {UserId}",
            sampleDocs.Count, userId);

        return sampleDocs.Count;
    }

    /// <summary>
    /// Builds the comma-joined LaTeX \documentclass options string from the
    /// non-structured create-DTO options. PaperSize / FontSize / Columns are
    /// stored on the structured Document columns and merged at export time;
    /// they do NOT appear here, otherwise we'd double-emit the same option
    /// in the rendered preamble (same bug the C1 import-sync helper fixes).
    ///
    /// Tokens emitted only when non-default for the article base class:
    ///   Sides = "two"          → "twoside"
    ///   TitlePage = true       → "titlepage"
    ///   Orientation != portrait→ "landscape"
    /// </summary>
    private static string? BuildClassOptionsString(CreateDocumentDto dto) =>
        BuildClassOptionsString(dto.Sides, dto.TitlePage, dto.Orientation);

    /// <summary>
    /// Build the LatexDocumentClassOptions blob from the three structured
    /// options the popover (LILIA-122) and create dialog (LILIA-123) send.
    /// Shared by Create + Update paths so both routes write the same string.
    /// </summary>
    private static readonly HashSet<string> OwnedClassOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "twoside", "oneside", "titlepage", "notitlepage", "landscape", "portrait",
    };

    private static string? BuildClassOptionsString(string? sides, bool titlePage, string? orientation, string? keep = null)
    {
        var tokens = new List<string>();
        // Options this method does not own (fleqn, draft, leqno, openany, ...) stay. Rebuilding from the three
        // owned ones alone dropped them whenever orientation changed, which Ask Lilia's settings tool now
        // does (5 Oct review).
        if (!string.IsNullOrWhiteSpace(keep))
            tokens.AddRange(keep.Split(',').Select(t => t.Trim()).Where(t => t.Length > 0 && !OwnedClassOptions.Contains(t)));
        if (string.Equals(sides, "two", StringComparison.OrdinalIgnoreCase))
            tokens.Add("twoside");
        if (titlePage)
            tokens.Add("titlepage");
        if (string.Equals(orientation, "landscape", StringComparison.OrdinalIgnoreCase))
            tokens.Add("landscape");
        return tokens.Count == 0 ? null : string.Join(",", tokens);
    }

    /// <summary>
    /// Parse an existing LatexDocumentClassOptions blob back to the three
    /// structured options. Lets UpdateDocumentAsync rebuild the blob without
    /// losing fields the caller didn't send. Defensive against unexpected
    /// tokens (other class options the user typed manually); only the three
    /// we own are extracted.
    /// </summary>
    private static (string Sides, bool TitlePage, string Orientation) ParseExistingOptions(string? blob)
    {
        // Defaults matching the article-class baseline (one-sided, inline title,
        // portrait) — same as CreateDocumentDto's defaults so a missing blob
        // round-trips identically.
        var sides = "one";
        var titlePage = false;
        var orientation = "portrait";
        if (string.IsNullOrWhiteSpace(blob)) return (sides, titlePage, orientation);
        foreach (var raw in blob.Split(','))
        {
            var t = raw.Trim();
            if (string.Equals(t, "twoside", StringComparison.OrdinalIgnoreCase)) sides = "two";
            else if (string.Equals(t, "oneside", StringComparison.OrdinalIgnoreCase)) sides = "one";
            else if (string.Equals(t, "titlepage", StringComparison.OrdinalIgnoreCase)) titlePage = true;
            else if (string.Equals(t, "notitlepage", StringComparison.OrdinalIgnoreCase)) titlePage = false;
            else if (string.Equals(t, "landscape", StringComparison.OrdinalIgnoreCase)) orientation = "landscape";
            else if (string.Equals(t, "portrait", StringComparison.OrdinalIgnoreCase)) orientation = "portrait";
        }
        return (sides, titlePage, orientation);
    }

    private static string NormalisePaperSize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "a4";
        return raw.ToLowerInvariant() switch
        {
            "a4" or "a5" or "letter" or "legal" or "executive" or "b5" => raw.ToLowerInvariant(),
            _ => "a4"
        };
    }

    private static int NormaliseFontSize(int raw)
    {
        return raw is 10 or 11 or 12 ? raw : 11;
    }

    private static int NormaliseColumns(int raw)
    {
        return Math.Clamp(raw, 1, 2);
    }

    private static string GenerateShareLink()
    {
        var bytes = RandomNumberGenerator.GetBytes(16);
        return Convert.ToBase64String(bytes)
            .Replace("+", "-")
            .Replace("/", "_")
            .Replace("=", "");
    }

    private static string GenerateSlug(string title)
    {
        if (string.IsNullOrWhiteSpace(title) || title == "Untitled")
            return "document";

        // Normalize unicode, strip diacritics (é → e, ü → u)
        var normalized = title.Normalize(System.Text.NormalizationForm.FormD);
        var sb = new System.Text.StringBuilder(normalized.Length);
        foreach (var c in normalized)
        {
            var category = char.GetUnicodeCategory(c);
            if (category != System.Globalization.UnicodeCategory.NonSpacingMark)
                sb.Append(c);
        }

        var slug = sb.ToString().Normalize(System.Text.NormalizationForm.FormC).ToLowerInvariant();

        // Replace non-alphanumeric with hyphens
        slug = System.Text.RegularExpressions.Regex.Replace(slug, @"[^a-z0-9]+", "-");

        // Trim hyphens and truncate
        slug = slug.Trim('-');
        if (slug.Length > 60)
            slug = slug[..60].TrimEnd('-');

        return string.IsNullOrEmpty(slug) ? "document" : slug;
    }

    /// <summary>
    /// The language the PDF is typeset in, when it is not simply the setting: "auto", or text in a
    /// script the setting cannot print (DocumentLanguage.For). The editor shows dates in it (20 Oct).
    /// </summary>
    private static string? PrintedLanguage(Document d)
    {
        var setting = Lilia.Engines.DocumentLanguage.Normalize(d.Language) ?? Lilia.Engines.DocumentLanguage.Auto;
        var printed = Lilia.Engines.DocumentLanguage.For(d).Code;
        return setting == Lilia.Engines.DocumentLanguage.Auto || printed != setting ? printed : null;
    }

    private static DocumentDto MapToDto(Document d)
    {
        return new DocumentDto(
            d.Id,
            d.Title,
            d.OwnerId,
            d.TeamId,
            d.Language,
            d.PaperSize,
            d.FontFamily,
            d.FontSize,
            d.Columns,
            d.ColumnSeparator,
            d.ColumnGap,
            d.IsPublic,
            d.ShareLink,
            d.ShareSlug,
            d.CreatedAt,
            d.UpdatedAt,
            d.LastOpenedAt,
            d.MarginTop,
            d.MarginBottom,
            d.MarginLeft,
            d.MarginRight,
            d.HeaderText,
            d.FooterText,
            d.LineSpacing,
            d.ParagraphIndent,
            d.PageNumbering,
            d.LatexDocumentClass,
            d.LatexDocumentClassOptions,
            d.LatexPackages,
            d.BalancedColumns,
            d.Blocks.Select(b => new BlockDto(
                b.Id,
                b.DocumentId,
                b.Type,
                b.Content.RootElement,
                b.SortOrder,
                b.ParentId,
                b.Depth,
                b.CreatedAt,
                b.UpdatedAt
            )).ToList(),
            d.BibliographyEntries.Select(e => new BibliographyEntryDto(
                e.Id,
                e.DocumentId,
                e.CiteKey,
                e.EntryType,
                e.Data.RootElement,
                e.FormattedText,
                e.CreatedAt,
                e.UpdatedAt
            )).Concat(BibliographyBlocks.Unstored(d.Id, d.Blocks, d.BibliographyEntries.Select(e => e.CiteKey))
                .Select(e => new BibliographyEntryDto(e.Id, e.DocumentId, e.CiteKey, e.EntryType, e.Data.RootElement,
                    e.FormattedText, d.UpdatedAt, d.UpdatedAt, InBlock: true))).ToList(),
            d.DocumentLabels.Select(dl => new LabelDto(
                dl.Label.Id,
                dl.Label.Name,
                dl.Label.Color,
                dl.Label.CreatedAt
            )).ToList(),
            AiEnabled: d.AiEnabled,
            LatexEngine: string.IsNullOrEmpty(d.LatexEngine) ? "pdflatex" : d.LatexEngine,
            ExperimentalLatexEdit: d.ExperimentalLatexEdit,
            DocumentCategory: d.DocumentCategory,
            Version: d.Version,
            CustomPreamble: d.CustomPreamble,
            PaginationPolicy: d.PaginationPolicy,
            Orientation: d.Orientation,
            HeaderLeft: d.HeaderLeft,
            HeaderCenter: d.HeaderCenter,
            HeaderRight: d.HeaderRight,
            FooterLeft: d.FooterLeft,
            FooterCenter: d.FooterCenter,
            FooterRight: d.FooterRight,
            Look: ReadLook(d.Look),
            LookLocked: ThemeLock.Reason(d.LatexDocumentClass),
            LookThemes: ThemeLock.ThemesFor(d.LatexDocumentClass),
            HeadingNumbering: d.HeadingNumbering,
            PdfEngine: d.PdfEngine ?? "auto",
            DetectedLanguage: PrintedLanguage(d),
            PublisherProfile: d.PublisherProfile
        );
    }

    private static OutlineItemDto? ExtractOutlineItem(JsonDocument content)
    {
        try
        {
            var root = content.RootElement;

            // Try to get text from heading block content
            // Format: { "text": "...", "level": 1 } or { "content": [{ "text": "..." }], "level": 1 }
            string? text = null;
            int level = 1;

            if (root.TryGetProperty("level", out var levelProp))
            {
                level = levelProp.GetInt32();
            }

            if (root.TryGetProperty("text", out var textProp))
            {
                text = textProp.GetString();
            }
            else if (root.TryGetProperty("content", out var contentProp) && contentProp.ValueKind == JsonValueKind.Array)
            {
                // ProseMirror-style content array
                var parts = new List<string>();
                foreach (var node in contentProp.EnumerateArray())
                {
                    if (node.TryGetProperty("text", out var nodeTxt))
                    {
                        parts.Add(nodeTxt.GetString() ?? "");
                    }
                }
                text = string.Join("", parts);
            }

            if (string.IsNullOrWhiteSpace(text))
                return null;

            return new OutlineItemDto(text.Trim(), level);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>The stored look as JSON for the DTO; null (Classic) when unset or unreadable.</summary>
    internal static JsonElement? ReadLook(string? stored) => LookJson.Read(stored);
}

/// <summary>A look the server will not store; the message names the valid values. Mapped to 400.</summary>
public sealed class DocumentLookException(string message) : Exception(message);

/// <summary>An unknown publisher profile id in an update (400).</summary>
public sealed class PublisherProfileException(string message) : Exception(message);

/// <summary>A collaborator tried to change the venue or stage, which is the owner's to choose (403).</summary>
public sealed class PublisherOwnerOnlyException(string message) : Exception(message);
