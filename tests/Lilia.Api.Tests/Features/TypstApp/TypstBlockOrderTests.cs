using FluentAssertions;
using Lilia.Api.Features.TypstApp.Services;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>
/// Where an added or moved block goes and which keys change (13 Dec 2026, review of #829): the place is the display
/// order, a tie re-keys its run, a key that would pass 64 characters re-keys the document, and a move to where the
/// block already is changes nothing. Pure: the store runs this plan under the document's lock.
/// </summary>
public class TypstBlockOrderTests
{
    private static List<(Guid Id, string Key)> Doc(params string[] keys) => keys.Select(k => (Guid.NewGuid(), k)).ToList();

    /// <summary>The plan applied to the list, re-sorted as the store reads it (key, then id).</summary>
    private static List<(Guid Id, string Key)> Apply(List<(Guid Id, string Key)> doc, Guid id, TypstBlockOrder.Plan plan)
    {
        var keys = doc.ToDictionary(b => b.Id, b => b.Key);
        foreach (var (k, v) in plan.Keys) keys[k] = v;
        var next = keys.Select(kv => (kv.Key, kv.Value)).ToList();
        next.Sort((x, y) => string.CompareOrdinal(x.Value, y.Value) is var c and not 0 ? c : x.Key.CompareTo(y.Key));
        return next;
    }

    private static void StrictlyIncreasing(List<(Guid Id, string Key)> doc)
    {
        for (var i = 1; i < doc.Count; i++)
            string.CompareOrdinal(doc[i - 1].Key, doc[i].Key).Should().BeNegative($"keys {i - 1} and {i} are '{doc[i - 1].Key}' and '{doc[i].Key}'");
        doc.Should().OnlyContain(b => FractionalKey.IsValid(b.Key));
    }

    [Fact]
    public void Spread_gives_short_increasing_keys_between_the_bounds()
    {
        var all = FractionalKey.Spread(null, null, 5000);
        all.Should().HaveCount(5000);
        all.Max(k => k.Length).Should().BeLessThanOrEqualTo(4);
        for (var i = 1; i < all.Count; i++) string.CompareOrdinal(all[i - 1], all[i]).Should().BeNegative();

        var inside = FractionalKey.Spread("V", "W", 7);
        inside.Should().HaveCount(7).And.OnlyContain(k => string.CompareOrdinal("V", k) < 0 && string.CompareOrdinal(k, "W") < 0);
        FractionalKey.Spread("V", "W", 0).Should().BeEmpty();
    }

    [Fact]
    public void A_move_into_an_open_gap_writes_one_key()
    {
        var doc = Doc("F", "V", "k");
        var plan = TypstBlockOrder.Place(doc, doc[2].Id, doc[0].Id);
        plan.Outcome.Should().Be(TypstStructureOutcome.Changed);
        plan.Rekeyed.Should().BeFalse();
        plan.Keys.Should().ContainSingle().Which.Key.Should().Be(doc[2].Id);
        Apply(doc, doc[2].Id, plan).Select(b => b.Id).Should().Equal(doc[0].Id, doc[2].Id, doc[1].Id);
        plan.Order.Should().Equal(doc[0].Id, doc[2].Id, doc[1].Id);
    }

    [Fact]
    public void A_move_to_where_the_block_is_changes_nothing_even_beside_a_tie()
    {
        // The review's no-op bug: B sits right after A (they share a key); "B after A" used to skip over the tie and write.
        var doc = Doc("F", "V", "V", "k");
        doc.Sort((x, y) => string.CompareOrdinal(x.Key, y.Key) is var c and not 0 ? c : x.Id.CompareTo(y.Id));
        TypstBlockOrder.Place(doc, doc[2].Id, doc[1].Id).Outcome.Should().Be(TypstStructureOutcome.Unchanged);
        TypstBlockOrder.Place(doc, doc[0].Id, null).Outcome.Should().Be(TypstStructureOutcome.Unchanged);
        TypstBlockOrder.Place(doc, doc[3].Id, doc[2].Id).Outcome.Should().Be(TypstStructureOutcome.Unchanged);
    }

    [Fact]
    public void A_tie_is_met_the_tied_run_is_rekeyed_and_the_block_lands_where_asked()
    {
        // A and B share "V" (two inserts given one key before the lock); C goes after A: between A and B, as the web shows.
        var doc = Doc("F", "V", "V", "V", "k");
        doc.Sort((x, y) => string.CompareOrdinal(x.Key, y.Key) is var c and not 0 ? c : x.Id.CompareTo(y.Id));
        var (a, b, b2, c) = (doc[1].Id, doc[2].Id, doc[3].Id, doc[4].Id);
        var plan = TypstBlockOrder.Place(doc, c, a);
        plan.Outcome.Should().Be(TypstStructureOutcome.Changed);
        plan.Rekeyed.Should().BeTrue();
        plan.Keys.Keys.Should().BeEquivalentTo([a, b, b2, c], "the tied run and the moved block, nothing else");
        var after = Apply(doc, c, plan);
        after.Select(x => x.Id).Should().Equal(doc[0].Id, a, c, b, b2);
        plan.Order.Should().Equal(after.Select(x => x.Id));
        StrictlyIncreasing(after);
    }

    [Fact]
    public void An_add_or_move_with_an_unknown_neighbour_is_not_found()
    {
        var doc = Doc("F", "V");
        TypstBlockOrder.Place(doc, doc[0].Id, Guid.NewGuid()).Outcome.Should().Be(TypstStructureOutcome.NotFound);
        TypstBlockOrder.Place(doc, Guid.NewGuid(), Guid.NewGuid()).Outcome.Should().Be(TypstStructureOutcome.NotFound);
        TypstBlockOrder.Place(doc, doc[0].Id, doc[0].Id).Outcome.Should().Be(TypstStructureOutcome.NotFound, "a block can't go after itself");
    }

    [Fact]
    public void An_add_into_an_empty_document_and_at_the_top()
    {
        var id = Guid.NewGuid();
        var plan = TypstBlockOrder.Place([], id, null);
        plan.Keys[id].Should().Be("V");
        var doc = Doc("V");
        var top = Guid.NewGuid();
        var first = TypstBlockOrder.Place(doc, top, null);
        Apply(doc, top, first).Select(b => b.Id).Should().Equal(top, doc[0].Id);
    }

    // The review's second finding: ~1,200 moves into one gap passed sort_key varchar(200). Now a key over 64 re-keys
    // the document, so 5,000 moves into the same gap keep every key short and the order right.
    [Theory]
    [InlineData("top")]      // the same block pair, alternately moved to the top
    [InlineData("between")]  // always into the gap right after the first block
    public void Five_thousand_moves_into_the_same_gap_keep_keys_short_and_the_order_right(string pattern)
    {
        var doc = FractionalKey.Spread(null, null, 6).Select(k => (Id: Guid.NewGuid(), Key: k)).ToList();
        var expected = doc.Select(b => b.Id).ToList();
        var rekeys = 0;
        for (var i = 0; i < 5000; i++)
        {
            Guid moving;
            Guid? after;
            if (pattern == "top") (moving, after) = (expected[1], (Guid?)null);
            else (moving, after) = (expected[^1], expected[0]);
            var plan = TypstBlockOrder.Place(doc, moving, after);
            plan.Outcome.Should().Be(TypstStructureOutcome.Changed);
            if (plan.Rekeyed) rekeys++;
            doc = Apply(doc, moving, plan);

            expected.Remove(moving);
            expected.Insert(after is { } a ? expected.IndexOf(a) + 1 : 0, moving);
            doc.Select(b => b.Id).Should().Equal(expected, $"after move {i + 1}");
            plan.Order.Should().Equal(expected);
            doc.Max(b => b.Key.Length).Should().BeLessThanOrEqualTo(TypstBlockOrder.MaxKeyLength);
        }
        StrictlyIncreasing(doc);
        rekeys.Should().BeInRange(5, 60, "a re-key every few hundred moves, not every move");
    }

    [Fact]
    public void Random_adds_and_moves_keep_a_strict_order_that_matches_a_plain_list()
    {
        var rng = new Random(829);
        var doc = new List<(Guid Id, string Key)>();
        var expected = new List<Guid>();
        for (var i = 0; i < 3000; i++)
        {
            var add = expected.Count < 3 || rng.Next(4) == 0;
            var id = add ? Guid.NewGuid() : expected[rng.Next(expected.Count)];
            var candidates = expected.Where(x => x != id).ToList();
            // Mostly the same few gaps, to grow keys.
            Guid? after = candidates.Count == 0 || rng.Next(5) == 0 ? null : candidates[rng.Next(Math.Min(3, candidates.Count))];
            var plan = TypstBlockOrder.Place(doc, id, after);
            plan.Outcome.Should().NotBe(TypstStructureOutcome.NotFound);
            doc = Apply(doc, id, plan);
            expected.Remove(id);
            expected.Insert(after is { } a ? expected.IndexOf(a) + 1 : 0, id);
            doc.Select(b => b.Id).Should().Equal(expected);
        }
        StrictlyIncreasing(doc);
        doc.Max(b => b.Key.Length).Should().BeLessThanOrEqualTo(TypstBlockOrder.MaxKeyLength);
    }
}
