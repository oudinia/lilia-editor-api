using FluentAssertions;
using Lilia.Api.Features.TypstApp.Services;

namespace Lilia.Api.Tests.Features.TypstApp;

/// <summary>Fractional sort keys of Typst blocks (12 Dec 2026, PoC 1): a key between any two, in byte order.</summary>
public class FractionalKeyTests
{
    private static void Between(string? a, string? b)
    {
        var k = FractionalKey.Between(a, b);
        FractionalKey.IsValid(k).Should().BeTrue($"'{k}' between '{a}' and '{b}'");
        if (a is not null) string.CompareOrdinal(a, k).Should().BeNegative($"'{a}' < '{k}'");
        if (b is not null) string.CompareOrdinal(k, b).Should().BeNegative($"'{k}' < '{b}'");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("V", null)]
    [InlineData(null, "V")]
    [InlineData("V", "W")]
    [InlineData("V", "V1")]
    [InlineData("A", "z")]
    [InlineData("zz", null)]
    [InlineData(null, "01")]
    [InlineData("V01", "V1")]
    public void A_key_between_two(string? a, string? b) => Between(a, b);

    [Fact]
    public void The_first_key_is_the_middle()
    {
        FractionalKey.Between(null, null).Should().Be("V");
    }

    [Fact]
    public void A_new_documents_keys_are_in_order()
    {
        var keys = FractionalKey.Sequence(50);
        keys.Should().BeInAscendingOrder(StringComparer.Ordinal).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public void Inserting_again_and_again_at_the_same_place_never_runs_out()
    {
        // Always right after the first block: the worst case for key length.
        var a = FractionalKey.Between(null, null);
        var b = FractionalKey.Between(a, null);
        for (var i = 0; i < 500; i++)
        {
            var k = FractionalKey.Between(a, b);
            string.CompareOrdinal(a, k).Should().BeNegative();
            string.CompareOrdinal(k, b).Should().BeNegative();
            b = k;
        }
        b.Length.Should().BeLessThan(200, "the column holds 200 characters");
    }

    [Fact]
    public void Inserting_at_the_start_again_and_again()
    {
        string? first = FractionalKey.Between(null, null);
        for (var i = 0; i < 300; i++)
        {
            var k = FractionalKey.Between(null, first);
            string.CompareOrdinal(k, first).Should().BeNegative();
            first = k;
        }
    }

    [Fact]
    public void Random_inserts_keep_a_strict_order()
    {
        var rnd = new Random(12);
        var keys = new List<string> { FractionalKey.Between(null, null) };
        for (var i = 0; i < 400; i++)
        {
            var at = rnd.Next(keys.Count + 1);
            var k = FractionalKey.Between(at == 0 ? null : keys[at - 1], at == keys.Count ? null : keys[at]);
            keys.Insert(at, k);
        }
        keys.Should().BeInAscendingOrder(StringComparer.Ordinal).And.OnlyHaveUniqueItems();
    }

    [Theory]
    [InlineData("W", "V")]
    [InlineData("V", "V")]
    public void Refuses_keys_out_of_order(string a, string b)
    {
        var act = () => FractionalKey.Between(a, b);
        act.Should().Throw<ArgumentException>();
    }

    [Theory]
    [InlineData("")]
    [InlineData("V0")]
    [InlineData("a-b")]
    public void Refuses_what_is_not_a_key(string key)
    {
        FractionalKey.IsValid(key).Should().BeFalse();
        var act = () => FractionalKey.Between(key, null);
        act.Should().Throw<ArgumentException>();
    }
}
