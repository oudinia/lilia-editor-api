namespace Lilia.Api.Features.TypstApp.Services;

/// <summary>What became of an add, a move or a delete of a block (13 Dec 2026, review of #829).</summary>
public enum TypstStructureOutcome { Changed, Unchanged, NotFound }

/// <summary>
/// A structure change as committed (13 Dec 2026, review of #829): the document's new <see cref="StructureRev"/> and the
/// order of every block after it, read in the same locked transaction, so the hub event built from it is the document
/// as stored. <see cref="Rekeyed"/>: blocks other than the added or moved one got new sort keys (a tie or a key too
/// long was met).
/// </summary>
public sealed record TypstStructureChange(Guid DocId, string Change, Guid BlockId, int StructureRev, IReadOnlyList<Guid> Order, bool Rekeyed);

/// <summary>
/// The document's structure as an add, a move or a delete left it (14 Dec 2026, review of web #835): its structure
/// revision and the order of every block, read in the same locked transaction. For a move that changed nothing, the
/// current revision and order (nothing bumped). The REST answer carries it, so the tab that made the change can apply
/// its answer exactly like the hub's <c>TypstStructureChanged</c> (ignored when not newer than the revision it holds).
/// </summary>
public sealed record TypstStructureState(int StructureRev, IReadOnlyList<Guid> Order);

/// <summary>
/// Where an added or moved block goes and which sort keys change (13 Dec 2026, review of #829). Pure: the store calls
/// it under the document's lock with the blocks in display order (key, then id), and writes what it says.
///
/// <para><b>The place</b> is the display order: "after A" is directly after A as the editor shows it, even when A shares
/// its key with the next block (two inserts given one key before the lock existed).</para>
/// <para><b>One key</b> when the gap is open: strictly between the two neighbours' keys.</para>
/// <para><b>A tie</b> (the neighbours share a key): the tied run and the new block are re-keyed evenly between the keys
/// around the run.</para>
/// <para><b>Too long</b> (a key over <see cref="MaxKeyLength"/>, after about 370 moves into one gap): every block of the
/// document is re-keyed evenly, which takes 2 or 3 characters for a few thousand blocks.</para>
/// </summary>
public static class TypstBlockOrder
{
    /// <summary>A key longer than this re-keys the whole document (the column holds 200).</summary>
    public const int MaxKeyLength = 64;

    /// <summary>The plan: the order after the change and the keys to write (only those that change).</summary>
    public sealed record Plan(TypstStructureOutcome Outcome, IReadOnlyList<Guid> Order, IReadOnlyDictionary<Guid, string> Keys, bool Rekeyed)
    {
        public static readonly Plan NotFound = new(TypstStructureOutcome.NotFound, [], new Dictionary<Guid, string>(), false);
    }

    /// <summary>
    /// Block <paramref name="id"/> placed after <paramref name="afterId"/> (null: first). <paramref name="current"/> is
    /// the document's blocks in display order; <paramref name="id"/> is in it for a move, not for an add. Not found when
    /// <paramref name="afterId"/> isn't another block of the document; unchanged when a move leaves the order as it is.
    /// </summary>
    public static Plan Place(IReadOnlyList<(Guid Id, string Key)> current, Guid id, Guid? afterId)
    {
        var rest = current.Where(b => b.Id != id).ToList();
        var pos = 0;
        if (afterId is { } a)
        {
            var i = rest.FindIndex(b => b.Id == a);
            if (i < 0) return Plan.NotFound;
            pos = i + 1;
        }
        var order = rest.Select(b => b.Id).ToList();
        order.Insert(pos, id);
        var moving = rest.Count != current.Count;
        if (moving && order.SequenceEqual(current.Select(b => b.Id)))
            return new Plan(TypstStructureOutcome.Unchanged, order, new Dictionary<Guid, string>(), false);

        var before = pos > 0 ? rest[pos - 1].Key : null;
        var after = pos < rest.Count ? rest[pos].Key : null;
        if (Open(before, after))
        {
            var key = FractionalKey.Between(before, after);
            if (key.Length <= MaxKeyLength)
                return new Plan(TypstStructureOutcome.Changed, order, new Dictionary<Guid, string> { [id] = key }, false);
        }
        else if (before is not null && after is not null && before == after && FractionalKey.IsValid(before))
        {
            // A tie: the run of blocks sharing that key, with the new one in its place, spread between the run's neighbours.
            var lo = pos - 1;
            while (lo > 0 && rest[lo - 1].Key == before) lo--;
            var hi = pos;
            while (hi + 1 < rest.Count && rest[hi + 1].Key == before) hi++;
            var below = lo > 0 ? rest[lo - 1].Key : null;
            var above = hi + 1 < rest.Count ? rest[hi + 1].Key : null;
            if (Open(below, above))
            {
                var run = order.GetRange(lo, hi - lo + 2); // the run's blocks and the placed one, in their new order
                var spread = FractionalKey.Spread(below, above, run.Count);
                if (spread.All(k => k.Length <= MaxKeyLength))
                    return new Plan(TypstStructureOutcome.Changed, order, Changed(current, run, spread, id), true);
            }
        }
        // Too long, or keys that can't be placed between: the whole document, evenly.
        return new Plan(TypstStructureOutcome.Changed, order, Changed(current, order, FractionalKey.Spread(null, null, order.Count), id), true);
    }

    /// <summary>Whether a key fits strictly between these two (null: the open end); false for a tie or a bad key.</summary>
    private static bool Open(string? before, string? after) =>
        (before is null || FractionalKey.IsValid(before))
        && (after is null || FractionalKey.IsValid(after))
        && (before is null || after is null || string.CompareOrdinal(before, after) < 0);

    /// <summary>The keys of <paramref name="ids"/> that differ from what they were; the placed block's always.</summary>
    private static Dictionary<Guid, string> Changed(IReadOnlyList<(Guid Id, string Key)> current, List<Guid> ids, IReadOnlyList<string> keys, Guid placed)
    {
        var old = current.ToDictionary(b => b.Id, b => b.Key);
        var changed = new Dictionary<Guid, string>();
        for (var i = 0; i < ids.Count; i++)
            if (ids[i] == placed || !old.TryGetValue(ids[i], out var was) || was != keys[i])
                changed[ids[i]] = keys[i];
        return changed;
    }
}
