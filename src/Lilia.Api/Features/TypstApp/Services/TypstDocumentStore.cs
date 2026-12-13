using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Lilia.Api.Directories;
using Lilia.Api.Features.TypstApp.Contracts;
using Lilia.Api.Services;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Features.TypstApp.Services;

/// <summary>What became of an edit: written at <see cref="Rev"/>, refused because the block moved on, or no such block.</summary>
public sealed record TypstCommit(TypstCommitOutcome Outcome, int Rev, string? Source, double CommitMs);

public enum TypstCommitOutcome { Committed, Conflict, NotFound }

/// <summary>
/// Typst documents and blocks in Postgres (12 Dec 2026, Lilia for Typst PoC 1). Rights are the documents' own
/// (<see cref="IDocumentAccess"/>: the owner, a collaborator, a team), as <c>BlocksController</c> checks them, and only
/// for a document whose <see cref="Document.App"/> is <c>typst</c>.
/// </summary>
public sealed class TypstDocumentStore
{
    /// <summary>The block kinds of PoC 1 (the design's five, plus figure and table for later).</summary>
    public static readonly IReadOnlySet<string> Kinds = new HashSet<string>(StringComparer.Ordinal)
        { "heading", "paragraph", "equation", "list", "code", "figure", "table" };

    /// <summary>A block's source is refused above this (characters).</summary>
    public const int MaxSourceLength = 200_000;

    /// <summary>
    /// …and above this in UTF-8 (13 Dec 2026, the audit's B5): 200 KB, so a block that passes always fits in one hub
    /// message (<see cref="Lilia.Api.Features.TypstApp.Hubs.TypstHub.MaximumReceiveMessageSize"/>, 256 KB) with room for the envelope and JSON's
    /// escapes. 200,000 ASCII characters are 195 KB; text in another script reaches the bytes first.
    /// </summary>
    public const int MaxSourceBytes = 200 * 1024;

    /// <summary>Whether a block's source is over <see cref="MaxSourceLength"/> characters or <see cref="MaxSourceBytes"/> bytes.</summary>
    public static bool SourceTooLong(string source) =>
        source.Length > MaxSourceLength || (source.Length > MaxSourceBytes / 3 && Encoding.UTF8.GetByteCount(source) > MaxSourceBytes);

    /// <summary>The sentence for a block over <see cref="SourceTooLong"/>.</summary>
    public static string SourceTooLongMessage => $"A block holds at most {MaxSourceLength:N0} characters ({MaxSourceBytes / 1024} KB).";

    private readonly LiliaDbContext _db;
    private readonly IDocumentAccess _access;
    private readonly ISharingDirectory _sharing;
    private readonly TypstLimits _limits;

    public TypstDocumentStore(LiliaDbContext db, IDocumentAccess access, ISharingDirectory sharing, TypstLimits limits)
    {
        _db = db;
        _access = access;
        _sharing = sharing;
        _limits = limits;
    }

    // ---- the Beta's content limits (13 Dec 2026, the audit's B3) ----------------------------------------------------

    /// <summary>Null when <paramref name="userId"/> may make one more Typst document (owns fewer than <see cref="TypstLimits.MaxDocumentsPerUser"/>).</summary>
    public async Task<TypstLimitError?> CheckNewDocumentAsync(string userId, CancellationToken ct = default)
    {
        var max = _limits.MaxDocumentsPerUser;
        var owned = await _db.Documents.AsNoTracking().CountAsync(d => d.OwnerId == userId && d.App == DocumentApps.Typst, ct);
        return owned < max ? null
            : new TypstLimitError(TypstLimitCodes.DocumentLimit, $"You have reached the Beta's limit of {max:N0} Typst documents.", max);
    }

    /// <summary>Null when a block of <paramref name="sourceLength"/> characters can be added (blocks and characters within the limits).</summary>
    public async Task<TypstLimitError?> CheckNewBlockAsync(Guid docId, int sourceLength, CancellationToken ct = default)
    {
        var blocks = _db.TypstBlocks.AsNoTracking().Where(b => b.DocumentId == docId);
        var max = _limits.MaxBlocksPerDocument;
        if (await blocks.CountAsync(ct) >= max)
            return new TypstLimitError(TypstLimitCodes.BlockLimit, $"This document has the Beta's limit of {max:N0} blocks.", max);
        return CharsError(await blocks.SumAsync(b => (long)b.Source.Length, ct) + sourceLength);
    }

    /// <summary>
    /// Null when block <paramref name="blockId"/> may become <paramref name="sourceLength"/> characters long. An edit that
    /// doesn't make the block longer is always allowed (one small read, no sum).
    /// </summary>
    public async Task<TypstLimitError?> CheckEditAsync(Guid docId, Guid blockId, int sourceLength, CancellationToken ct = default)
    {
        var current = await _db.TypstBlocks.AsNoTracking().Where(b => b.Id == blockId && b.DocumentId == docId)
            .Select(b => (int?)b.Source.Length).FirstOrDefaultAsync(ct);
        if (current is { } length && sourceLength <= length) return null;
        var others = await _db.TypstBlocks.AsNoTracking().Where(b => b.DocumentId == docId && b.Id != blockId)
            .SumAsync(b => (long)b.Source.Length, ct);
        return CharsError(others + sourceLength);
    }

    private TypstLimitError? CharsError(long total)
    {
        var max = _limits.MaxDocumentChars;
        return total <= max ? null
            : new TypstLimitError(TypstLimitCodes.DocumentTooLong, $"This change would take the document over the Beta's limit of {max:N0} characters.", max);
    }

    public static string Hash(string source) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(source))).ToLowerInvariant();

    public Task<bool> IsTypstAsync(Guid docId, CancellationToken ct = default) =>
        _db.Documents.AsNoTracking().AnyAsync(d => d.Id == docId && d.App == DocumentApps.Typst, ct);

    /// <summary>A Typst document the user may read (or write, …): false for a LaTeX one, a trashed one, or no rights.</summary>
    public async Task<bool> CanAsync(Guid docId, string userId, string permission, CancellationToken ct = default) =>
        await IsTypstAsync(docId, ct) && await _access.CanAsync(docId, userId, permission, ct);

    /// <summary>
    /// A new document's Typst setup (12 Dec 2026, Siddik's test): headings and equations numbered, so a reference
    /// (<c>@sec-method</c>, <c>@eq-1</c>) works from the start instead of "cannot reference … without numbering".
    /// </summary>
    public const string DefaultSetup = "#set heading(numbering: \"1.\")\n#set math.equation(numbering: \"(1)\")";

    /// <summary>A new document: its <c>documents</c> row (app "typst"), its <c>typst_documents</c> row, a heading and a paragraph.</summary>
    public async Task<Guid> CreateAsync(string userId, string? title, string typstVersion, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var name = string.IsNullOrWhiteSpace(title) ? "Untitled" : title.Trim();
        if (name.Length > 255) name = name[..255];
        var doc = new Document { Id = Guid.NewGuid(), OwnerId = userId, Title = name, App = DocumentApps.Typst, CreatedAt = now, UpdatedAt = now };
        _db.Documents.Add(doc);
        _db.TypstDocuments.Add(new TypstDocument { DocumentId = doc.Id, TypstVersion = typstVersion, Setup = DefaultSetup, StructureRev = 0 });
        var keys = FractionalKey.Sequence(2);
        var heading = $"= {EscapeHeading(name)}";
        const string paragraph = "Start writing here. Inline maths: $a^2 + b^2 = c^2$.";
        _db.TypstBlocks.Add(NewBlock(doc.Id, keys[0], "heading", heading, userId, now));
        _db.TypstBlocks.Add(NewBlock(doc.Id, keys[1], "paragraph", paragraph, userId, now));
        await _db.SaveChangesAsync(ct);
        return doc.Id;
    }

    /// <summary>The Typst documents the user owns or has been given (directly or through a group), newest first.</summary>
    public async Task<IReadOnlyList<TypstDocumentListItem>> ListAsync(string userId, CancellationToken ct = default)
    {
        var shared = await _sharing.DocumentsSharedWithAsync(userId, throughGroups: true, ct);
        return await _db.Documents.AsNoTracking()
            .Where(d => d.App == DocumentApps.Typst && (d.OwnerId == userId || shared.Contains(d.Id)))
            .OrderByDescending(d => d.UpdatedAt)
            .Select(d => new TypstDocumentListItem(d.Id, d.Title, d.UpdatedAt))
            .ToListAsync(ct);
    }

    public async Task<TypstDocumentDto?> GetAsync(Guid docId, CancellationToken ct = default)
    {
        var title = await _db.Documents.AsNoTracking().Where(d => d.Id == docId && d.App == DocumentApps.Typst)
            .Select(d => d.Title).FirstOrDefaultAsync(ct);
        if (title is null) return null;
        var blocks = await OrderedBlocksAsync(docId, ct);
        return new TypstDocumentDto(docId, title, blocks.Select(ToDto).ToList());
    }

    /// <summary>A new block after <paramref name="afterBlockId"/> (null: first). Null when that block isn't in the document.</summary>
    public async Task<TypstBlockDto?> AddBlockAsync(Guid docId, Guid? afterBlockId, string kind, string source, string userId, CancellationToken ct = default)
    {
        var keys = (await OrderedBlocksAsync(docId, ct)).Select(b => (b.Id, b.SortKey)).ToList();
        var (found, before, after) = Place(keys, afterBlockId);
        if (!found) return null;
        var block = NewBlock(docId, FractionalKey.Between(before, after), kind, source, userId, DateTime.UtcNow);
        _db.TypstBlocks.Add(block);
        await _db.SaveChangesAsync(ct);
        await TouchAsync(docId, structure: true, ct);
        return ToDto(block);
    }

    /// <summary>
    /// The block moved after <paramref name="afterBlockId"/> (null: first), 13 Dec 2026 (Zayd: blocks reordered in flow
    /// and blocks modes). Only its key changes: its source and rev stay as they are, so the Typst is moved as written and
    /// an edit in flight still lands. Already there: unchanged. Null when either block isn't in the document.
    /// </summary>
    public async Task<TypstBlockDto?> MoveBlockAsync(Guid docId, Guid blockId, Guid? afterBlockId, CancellationToken ct = default)
    {
        var blocks = await OrderedBlocksAsync(docId, ct);
        var at = blocks.FindIndex(b => b.Id == blockId);
        if (at < 0) return null;
        var moving = blocks[at];
        var rest = blocks.Where(b => b.Id != blockId).Select(b => (b.Id, b.SortKey)).ToList();
        var (found, before, after) = Place(rest, afterBlockId);
        if (!found) return null;
        var wanted = afterBlockId is { } a ? rest.FindIndex(k => k.Id == a) + 1 : 0;
        if (wanted == at) return ToDto(moving);
        var key = FractionalKey.Between(before, after);
        var n = await _db.TypstBlocks.Where(b => b.Id == blockId && b.DocumentId == docId)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.SortKey, key), ct);
        if (n == 0) return null;
        await TouchAsync(docId, structure: true, ct);
        moving.SortKey = key;
        return ToDto(moving);
    }

    /// <summary>The keys a block after <paramref name="afterBlockId"/> (null: first) goes between; not found when that block isn't there.</summary>
    private static (bool Found, string? Before, string? After) Place(List<(Guid Id, string SortKey)> keys, Guid? afterBlockId)
    {
        if (afterBlockId is not { } a)
            // No block named: first (what the web half sends for "insert at the top").
            return (true, null, keys.Count > 0 ? keys[0].SortKey : null);
        var i = keys.FindIndex(k => k.Id == a);
        if (i < 0) return (false, null, null);
        var before = keys[i].SortKey;
        var after = i + 1 < keys.Count ? keys[i + 1].SortKey : null;
        // Two blocks that were given the same key (two inserts at once): go after both.
        while (after is not null && string.CompareOrdinal(after, before) <= 0)
        {
            i++;
            before = keys[i].SortKey;
            after = i + 1 < keys.Count ? keys[i + 1].SortKey : null;
        }
        return (true, before, after);
    }

    public async Task<bool> DeleteBlockAsync(Guid docId, Guid blockId, CancellationToken ct = default)
    {
        var n = await _db.TypstBlocks.Where(b => b.Id == blockId && b.DocumentId == docId).ExecuteDeleteAsync(ct);
        if (n > 0) await TouchAsync(docId, structure: true, ct);
        return n > 0;
    }

    /// <summary>
    /// The edit, committed first (Oussama's rule, 12 Dec 2026): one guarded update,
    /// <c>UPDATE typst_blocks SET source=…, rev=rev+1 WHERE id=@id AND document_id=@doc AND rev=@baseRev</c>. One row:
    /// committed at <c>baseRev + 1</c>. None: the block is elsewhere (a conflict, with the stored rev and source) or gone.
    /// <see cref="TypstCommit.CommitMs"/> is the update's own time.
    /// </summary>
    public async Task<TypstCommit> CommitEditAsync(Guid docId, Guid blockId, int baseRev, string source, string userId, CancellationToken ct = default)
    {
        var hash = Hash(source);
        var now = DateTime.UtcNow;
        var clock = Stopwatch.StartNew();
        var n = await _db.TypstBlocks.IgnoreQueryFilters()
            .Where(b => b.Id == blockId && b.DocumentId == docId && b.Rev == baseRev)
            .ExecuteUpdateAsync(s => s
                .SetProperty(b => b.Source, source)
                .SetProperty(b => b.SourceHash, hash)
                .SetProperty(b => b.Rev, b => b.Rev + 1)
                .SetProperty(b => b.UpdatedAt, now)
                .SetProperty(b => b.UpdatedBy, userId), ct);
        clock.Stop();
        var ms = Math.Round(clock.Elapsed.TotalMilliseconds, 2);
        if (n == 1)
        {
            await TouchAsync(docId, structure: false, ct);
            return new TypstCommit(TypstCommitOutcome.Committed, baseRev + 1, null, ms);
        }
        var current = await _db.TypstBlocks.AsNoTracking().IgnoreQueryFilters()
            .Where(b => b.Id == blockId && b.DocumentId == docId)
            .Select(b => new { b.Rev, b.Source }).FirstOrDefaultAsync(ct);
        return current is null
            ? new TypstCommit(TypstCommitOutcome.NotFound, 0, null, ms)
            : new TypstCommit(TypstCommitOutcome.Conflict, current.Rev, current.Source, ms);
    }

    /// <summary>The document's setup and blocks joined into <c>main.typ</c>, with the join map; null when it isn't a Typst document.</summary>
    public async Task<(string Title, TypstJoinMap Map)?> JoinAsync(Guid docId, CancellationToken ct = default)
    {
        var head = await _db.Documents.AsNoTracking().Where(d => d.Id == docId && d.App == DocumentApps.Typst)
            .Select(d => new { d.Title }).FirstOrDefaultAsync(ct);
        if (head is null) return null;
        var setup = await _db.TypstDocuments.AsNoTracking().Where(t => t.DocumentId == docId).Select(t => t.Setup).FirstOrDefaultAsync(ct);
        var blocks = await OrderedBlocksAsync(docId, ct);
        return (head.Title, TypstJoinMap.Build(setup, blocks.Select(b => (b.Id, b.Source)).ToList()));
    }

    private async Task<List<TypstBlock>> OrderedBlocksAsync(Guid docId, CancellationToken ct)
    {
        var blocks = await _db.TypstBlocks.AsNoTracking().Where(b => b.DocumentId == docId).ToListAsync(ct);
        // Byte order, whatever the database's collation; the id breaks a tie (two inserts given one key).
        blocks.Sort((x, y) => string.CompareOrdinal(x.SortKey, y.SortKey) is var c and not 0 ? c : x.Id.CompareTo(y.Id));
        return blocks;
    }

    private async Task TouchAsync(Guid docId, bool structure, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        await _db.Documents.Where(d => d.Id == docId).ExecuteUpdateAsync(s => s.SetProperty(d => d.UpdatedAt, now), ct);
        if (structure)
            await _db.TypstDocuments.Where(t => t.DocumentId == docId)
                .ExecuteUpdateAsync(s => s.SetProperty(t => t.StructureRev, t => t.StructureRev + 1), ct);
    }

    private static TypstBlock NewBlock(Guid docId, string key, string kind, string source, string userId, DateTime now) => new()
    {
        Id = Guid.NewGuid(), DocumentId = docId, SortKey = key, Kind = kind, Source = source, SourceHash = Hash(source),
        Rev = 1, UpdatedAt = now, UpdatedBy = userId,
    };

    private static TypstBlockDto ToDto(TypstBlock b) => new(b.Id, b.Kind, b.Source, b.Rev, b.SortKey);

    /// <summary>A title as heading text: Typst markup characters escaped, on one line.</summary>
    internal static string EscapeHeading(string title)
    {
        var sb = new StringBuilder();
        foreach (var c in title.Replace('\n', ' ').Replace('\r', ' '))
        {
            if ("\\#$*_`<>@=[]~/".Contains(c)) sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }
}
