using System.Text.Json;
using Lilia.Core.DTOs;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

using Lilia.Api.Services.Versioning;

namespace Lilia.Api.Services;

public class VersionService : IVersionService
{
    private readonly LiliaDbContext _context;
    private readonly IDocumentService _documentService;

    private readonly IEntitlementService? _entitlements;

    /// <summary>Refuses a restore that would take a new document past a per-document cap (8 Dec 2026); null outside the app.</summary>
    private readonly DocumentCapLock? _capLock;

    public VersionService(LiliaDbContext context, IDocumentService documentService, IEntitlementService? entitlements = null,
        DocumentCapLock? capLock = null)
    {
        _capLock = capLock;
        _entitlements = entitlements;
        _context = context;
        _documentService = documentService;
    }

    public async Task<List<VersionListDto>> GetVersionsAsync(Guid documentId)
    {
        var versions = await _context.DocumentVersions
            .Include(v => v.Creator)
            .Where(v => v.DocumentId == documentId)
            .OrderByDescending(v => v.VersionNumber)
            .ToListAsync();

        // Which row the document is actually on. Validated rather than trusted —
        // see ValidatedCurrentVersionAsync — so an edit through any path shows
        // up here as "on no version" without that path knowing about the marker.
        var current = await ValidatedCurrentVersionAsync(documentId);

        return versions.Select(v => new VersionListDto(
            v.Id,
            v.VersionNumber,
            v.Name,
            v.IsAutoSave,
            v.CreatedBy,
            v.Creator?.Name,
            v.CreatedAt,
            v.Id == current
        )).ToList();
    }

    public async Task<VersionDto?> GetVersionAsync(Guid documentId, Guid versionId)
    {
        var version = await _context.DocumentVersions
            .Include(v => v.Creator)
            .FirstOrDefaultAsync(v => v.DocumentId == documentId && v.Id == versionId);

        if (version == null) return null;

        return new VersionDto(
            version.Id,
            version.DocumentId,
            version.VersionNumber,
            version.Name,
            version.IsAutoSave,
            version.Snapshot.RootElement,
            version.CreatedBy,
            version.Creator?.Name,
            version.CreatedAt
        );
    }

    public async Task<VersionDto> CreateVersionAsync(Guid documentId, string userId, CreateVersionDto dto)
    {
        var document = await _context.Documents
            .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
            .Include(d => d.BibliographyEntries)
            .FirstOrDefaultAsync(d => d.Id == documentId);

        if (document == null)
            throw new ArgumentException("Document not found");

        // Get next version number
        var maxVersion = await _context.DocumentVersions
            .Where(v => v.DocumentId == documentId)
            .MaxAsync(v => (int?)v.VersionNumber) ?? 0;

        var snapshot = VersionSnapshot.Build(
            document, document.Blocks, document.BibliographyEntries);

        var version = new DocumentVersion
        {
            Id = Guid.NewGuid(),
            DocumentId = documentId,
            VersionNumber = maxVersion + 1,
            Name = dto.Name ?? $"Version {maxVersion + 1}",
            Snapshot = JsonDocument.Parse(JsonSerializer.Serialize(snapshot)),
            CreatedBy = userId,
            CreatedAt = DateTime.UtcNow
        };

        _context.DocumentVersions.Add(version);
        await _context.SaveChangesAsync();

        var creator = await _context.Users.FindAsync(userId);

        return new VersionDto(
            version.Id,
            version.DocumentId,
            version.VersionNumber,
            version.Name,
            version.IsAutoSave,
            version.Snapshot.RootElement,
            version.CreatedBy,
            creator?.Name,
            version.CreatedAt
        );
    }

    /// <summary>
    /// Move the document to a stored version, and move the marker with it.
    ///
    /// <para>This is a checkout, not a revert. An earlier version of this
    /// appended "Restored from version N" so the newest row would equal the
    /// document — honest, but it read backwards: you asked to go back in time
    /// and the history grew. Git makes the same distinction, and the useful half
    /// is <c>checkout</c>: move a pointer, create nothing.</para>
    ///
    /// <para>Immutability is untouched. Versions are still write-once, and the
    /// state about to be overwritten is preserved first when it is not already
    /// stored — quietly, because losing work is unacceptable but announcing the
    /// rescue in the timeline is the clutter this removes.</para>
    /// </summary>
    public async Task<DocumentDto?> RestoreVersionAsync(Guid documentId, Guid versionId, string userId)
    {
        var version = await _context.DocumentVersions
            .FirstOrDefaultAsync(v => v.DocumentId == documentId && v.Id == versionId);
        if (version == null) return null;

        var document = await _context.Documents
            .Include(d => d.Blocks)
            .Include(d => d.BibliographyEntries)
            .FirstOrDefaultAsync(d => d.Id == documentId);
        if (document == null) return null;

        var snapshot = version.Snapshot.RootElement;

        var current = VersionSnapshot.Serialise(
            document, document.Blocks, document.BibliographyEntries);

        // Already there. Restoring a version the document equals only needs the
        // marker set — there is nothing to overwrite and nothing to preserve.
        if (SnapshotsMatch(snapshot, current.RootElement))
        {
            document.CurrentVersionId = versionId;
            await _context.SaveChangesAsync();
            return await _documentService.GetDocumentAsync(documentId, userId);
        }

        // Keep what is about to be overwritten, unless a version already holds
        // it. Without this, restore is a one-way door.
        var newest = await _context.DocumentVersions
            .Where(v => v.DocumentId == documentId)
            .OrderByDescending(v => v.VersionNumber)
            .FirstOrDefaultAsync();

        if (newest == null || !SnapshotsMatch(newest.Snapshot.RootElement, current.RootElement))
        {
            _context.DocumentVersions.Add(new DocumentVersion
            {
                Id = Guid.NewGuid(),
                DocumentId = documentId,
                VersionNumber = await NextVersionNumberAsync(documentId),
                // Named for what it preserves, not for what triggered it. Two
                // rows called "Before restore" tell you nothing about which is
                // which; the version being left is the useful half.
                Name = $"Unsaved work before v{version.VersionNumber}",
                Snapshot = current,
                IsAutoSave = true,
                CreatedBy = userId,
                CreatedAt = DateTime.UtcNow,
            });
            await _context.SaveChangesAsync();
        }

        VersionSnapshot.ApplySettings(snapshot, document);

        _context.Blocks.RemoveRange(document.Blocks);
        foreach (var b in VersionSnapshot.ReadBlocks(snapshot))
        {
            _context.Blocks.Add(new Block
            {
                // The snapshot's id, not a new one: the emitter writes
                // \label{blk-<id>}, so a fresh Guid breaks every cross-reference.
                Id = b.Id,
                DocumentId = documentId,
                Type = b.Type,
                Content = JsonDocument.Parse(b.Content.GetRawText()),
                SortOrder = b.SortOrder,
                ParentId = b.ParentId,
                Depth = b.Depth,
                Path = b.Path,
                Status = b.Status,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
        }

        _context.BibliographyEntries.RemoveRange(document.BibliographyEntries);
        foreach (var e in VersionSnapshot.ReadBibliography(snapshot))
        {
            _context.BibliographyEntries.Add(new BibliographyEntry
            {
                Id = e.Id,
                DocumentId = documentId,
                CiteKey = e.CiteKey,
                EntryType = e.EntryType,
                Data = JsonDocument.Parse(e.Data.GetRawText()),
                FormattedText = e.FormattedText,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
        }

        document.UpdatedAt = DateTime.UtcNow;
        // The marker moves back. Nothing is appended.
        document.CurrentVersionId = versionId;
        // A restore rewrites every block, so it advances the version like any
        // other write (see ConcurrencyVersion). Left alone, an open editor's
        // next save still matched it and wrote its older copy back over the
        // restore — Ask Lilia's Undo came undone.
        document.Version += 1;

        if (_capLock is not null) await _capLock.EnsureChangeWithinCapsAsync(documentId);
        await _context.SaveChangesAsync();

        return await _documentService.GetDocumentAsync(documentId, userId);
    }

    /// <summary>
    /// Copy a stored version into a new document.
    ///
    /// <para>Restore is <c>checkout</c>: move the marker, change nothing else.
    /// This is <c>checkout -b</c>, and it is the action append-on-restore was
    /// impersonating — an old state carried forward as its own document, which
    /// is a coherent thing to want and was never what "restore" meant.</para>
    ///
    /// <para>The source document is not touched at all: no marker moves, no row
    /// is written, nothing is overwritten. That is the whole point of branching
    /// rather than restoring.</para>
    /// </summary>
    public async Task<DocumentDto?> BranchVersionAsync(
        Guid documentId, Guid versionId, string userId, string? title)
    {
        var version = await _context.DocumentVersions
            .FirstOrDefaultAsync(v => v.DocumentId == documentId && v.Id == versionId);
        if (version == null) return null;
        if (_entitlements is not null) await _entitlements.EnsureCanCreateDocumentAsync(userId);

        var snapshot = version.Snapshot.RootElement;

        var branch = new Document
        {
            Id = Guid.NewGuid(),
            OwnerId = userId,
            Status = "draft",
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow,
        };

        // Only the settings that shape output — ApplySettings carries those and
        // nothing else. Sharing links, template and help flags, collaborators
        // and the public bit are deliberately not among them: a branch starts as
        // its author's private draft whatever the document it came from was.
        VersionSnapshot.ApplySettings(snapshot, branch);
        branch.Title = VersionSnapshot.BranchTitle(snapshot, version.VersionNumber, title);

        _context.Documents.Add(branch);

        var blocks = new List<Block>();
        foreach (var b in VersionSnapshot.Rebase(VersionSnapshot.ReadBlocks(snapshot)))
        {
            blocks.Add(new Block
            {
                Id = b.Id,
                DocumentId = branch.Id,
                Type = b.Type,
                Content = JsonDocument.Parse(b.Content.GetRawText()),
                SortOrder = b.SortOrder,
                ParentId = b.ParentId,
                Depth = b.Depth,
                Path = b.Path,
                Status = b.Status,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
        }

        _context.Blocks.AddRange(blocks);

        var bibliography = new List<BibliographyEntry>();
        foreach (var e in VersionSnapshot.ReadBibliography(snapshot))
        {
            bibliography.Add(new BibliographyEntry
            {
                Id = Guid.NewGuid(),
                DocumentId = branch.Id,
                CiteKey = e.CiteKey,
                EntryType = e.EntryType,
                Data = JsonDocument.Parse(e.Data.GetRawText()),
                FormattedText = e.FormattedText,
                CreatedAt = DateTime.UtcNow,
                UpdatedAt = DateTime.UtcNow,
            });
        }

        _context.BibliographyEntries.AddRange(bibliography);

        // The branch point, as the new document's first version, with the marker
        // on it. Otherwise a document that is exactly a saved state opens
        // claiming to be on no version, and its history starts empty — which
        // loses the one fact worth keeping about where it came from.
        //
        // Serialised from the branch, not copied from the source. The copy is
        // the obvious move and it is wrong: rebasing gave the blocks new ids, so
        // the source's snapshot no longer describes this document, and the
        // marker — which is validated against real content — would never match.
        var origin = new DocumentVersion
        {
            Id = Guid.NewGuid(),
            DocumentId = branch.Id,
            VersionNumber = 1,
            Name = $"Branched from v{version.VersionNumber}",
            Snapshot = VersionSnapshot.Serialise(branch, blocks, bibliography),
            IsAutoSave = false,
            CreatedBy = userId,
            CreatedAt = DateTime.UtcNow,
        };
        _context.DocumentVersions.Add(origin);
        branch.CurrentVersionId = origin.Id;

        await _context.SaveChangesAsync();

        return await _documentService.GetDocumentAsync(branch.Id, userId);
    }

    /// <summary>
    /// Whether the document still holds the version it claims to.
    ///
    /// The pointer is a hint. Two dozen code paths mutate blocks and none of
    /// them should have to remember to clear it, so it is checked against the
    /// document's real content on the way out instead — an edit through any path
    /// makes this false without that path knowing this feature exists.
    /// </summary>
    private async Task<Guid?> ValidatedCurrentVersionAsync(Guid documentId)
    {
        var document = await _context.Documents
            .Include(d => d.Blocks)
            .Include(d => d.BibliographyEntries)
            .FirstOrDefaultAsync(d => d.Id == documentId);
        if (document?.CurrentVersionId is not { } pointer) return null;

        var claimed = await _context.DocumentVersions
            .FirstOrDefaultAsync(v => v.DocumentId == documentId && v.Id == pointer);
        if (claimed == null) return null;   // deleted out from under us

        var current = VersionSnapshot.Serialise(
            document, document.Blocks, document.BibliographyEntries);

        return SnapshotsMatch(claimed.Snapshot.RootElement, current.RootElement) ? pointer : null;
    }


    private async Task<int> NextVersionNumberAsync(Guid documentId) =>
        (await _context.DocumentVersions
            .Where(v => v.DocumentId == documentId)
            .MaxAsync(v => (int?)v.VersionNumber) ?? 0) + 1;

    /// <summary>
    /// Whether two snapshots carry the same document. Compared on content rather
    /// than on the raw text so a re-serialisation with different key ordering or
    /// whitespace does not read as a change and pile up "Before restore"
    /// versions on every restore.
    /// </summary>
    internal static bool SnapshotsMatch(JsonElement a, JsonElement b) =>
        VersionSnapshot.Fingerprint(a) == VersionSnapshot.Fingerprint(b);


    private const int AutoVersionThrottleMinutes = 5;
    private const int MaxAutoVersionsPerDocument = 50;

    public async Task CreateAutoVersionAsync(Guid documentId, string userId)
    {
        // Throttle: skip if last auto-version is within 5 minutes
        var lastAutoVersion = await _context.DocumentVersions
            .Where(v => v.DocumentId == documentId && v.IsAutoSave)
            .OrderByDescending(v => v.CreatedAt)
            .FirstOrDefaultAsync();

        if (lastAutoVersion != null &&
            (DateTime.UtcNow - lastAutoVersion.CreatedAt).TotalMinutes < AutoVersionThrottleMinutes)
        {
            return; // Too soon, skip
        }

        var document = await _context.Documents
            .Include(d => d.Blocks.OrderBy(b => b.SortOrder))
            .Include(d => d.BibliographyEntries)
            .FirstOrDefaultAsync(d => d.Id == documentId);

        if (document == null) return;

        var maxVersion = await _context.DocumentVersions
            .Where(v => v.DocumentId == documentId)
            .MaxAsync(v => (int?)v.VersionNumber) ?? 0;

        var snapshot = VersionSnapshot.Build(
            document, document.Blocks, document.BibliographyEntries);

        var version = new DocumentVersion
        {
            Id = Guid.NewGuid(),
            DocumentId = documentId,
            VersionNumber = maxVersion + 1,
            Name = $"Auto-save",
            IsAutoSave = true,
            Snapshot = JsonDocument.Parse(JsonSerializer.Serialize(snapshot)),
            CreatedBy = userId,
            CreatedAt = DateTime.UtcNow
        };

        _context.DocumentVersions.Add(version);

        // Prune old auto-versions beyond limit
        var autoVersions = await _context.DocumentVersions
            .Where(v => v.DocumentId == documentId && v.IsAutoSave)
            .OrderByDescending(v => v.CreatedAt)
            .Skip(MaxAutoVersionsPerDocument)
            .ToListAsync();

        if (autoVersions.Count > 0)
        {
            _context.DocumentVersions.RemoveRange(autoVersions);
        }

        await _context.SaveChangesAsync();
    }

    public async Task<bool> DeleteVersionAsync(Guid documentId, Guid versionId, string userId)
    {
        var version = await _context.DocumentVersions
            .FirstOrDefaultAsync(v => v.DocumentId == documentId && v.Id == versionId);

        if (version == null) return false;

        _context.DocumentVersions.Remove(version);
        await _context.SaveChangesAsync();

        return true;
    }
}
