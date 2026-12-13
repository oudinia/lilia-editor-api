namespace Lilia.Api.Features.TypstApp.Services;

/// <summary>
/// Fractional sort keys for Typst blocks (12 Dec 2026, Lilia for Typst PoC 1): a key between two neighbours, so an
/// insert never renumbers the list. Keys are base-62 digit strings (0-9, A-Z, a-z, which ASCII orders that way) read as
/// fractions: "V" is about 0.5, "V0V" sits between "V" and "V1". A key never ends in "0" (else nothing would fit
/// below it) and is never empty. Compare keys with <see cref="StringComparer.Ordinal"/> (Postgres: collation "C").
/// The algorithm is the "midpoint" of the well-known fractional-indexing scheme, without its integer part.
/// </summary>
public static class FractionalKey
{
    public const string Digits = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz";

    /// <summary>A key strictly between <paramref name="before"/> and <paramref name="after"/>; null means the open end.</summary>
    public static string Between(string? before, string? after)
    {
        if (before is not null) Validate(before);
        if (after is not null) Validate(after);
        if (before is not null && after is not null && string.CompareOrdinal(before, after) >= 0)
            throw new ArgumentException($"'{before}' is not before '{after}'");
        return Midpoint(before ?? "", after);
    }

    /// <summary><paramref name="count"/> keys in order, spread out, for a new document's blocks.</summary>
    public static IReadOnlyList<string> Sequence(int count)
    {
        var keys = new List<string>(count);
        string? last = null;
        for (var i = 0; i < count; i++) keys.Add(last = Between(last, null));
        return keys;
    }

    /// <summary>
    /// <paramref name="count"/> keys in order, strictly between <paramref name="before"/> and <paramref name="after"/>
    /// (null: the open end), spread evenly by halving (13 Dec 2026, review of #829: a tied run or a whole document is
    /// re-keyed with these). Keys stay short: n keys over the whole range take about log62(n) + 1 characters.
    /// </summary>
    public static IReadOnlyList<string> Spread(string? before, string? after, int count)
    {
        var keys = new List<string>(Math.Max(count, 0));
        Fill(before, after, count, keys);
        return keys;

        static void Fill(string? lo, string? hi, int n, List<string> into)
        {
            if (n <= 0) return;
            var mid = Between(lo, hi);
            var left = (n - 1) / 2;
            Fill(lo, mid, left, into);
            into.Add(mid);
            Fill(mid, hi, n - 1 - left, into);
        }
    }

    public static bool IsValid(string? key)
    {
        if (string.IsNullOrEmpty(key) || key[^1] == '0') return false;
        foreach (var c in key) if (Digits.IndexOf(c) < 0) return false;
        return true;
    }

    private static void Validate(string key)
    {
        if (!IsValid(key)) throw new ArgumentException($"'{key}' is not a sort key");
    }

    // a < b (or b null), neither ends in '0'; a may be "" (the start).
    private static string Midpoint(string a, string? b)
    {
        if (b is not null)
        {
            // The shared prefix stays; the rest is placed between the two tails.
            var n = 0;
            while (n < b.Length && (n < a.Length ? a[n] : '0') == b[n]) n++;
            if (n > 0) return b[..n] + Midpoint(n < a.Length ? a[n..] : "", b[n..]);
        }
        var digitA = a.Length > 0 ? Digits.IndexOf(a[0]) : 0;
        var digitB = b is not null ? Digits.IndexOf(b[0]) : Digits.Length;
        if (digitB - digitA > 1)
            return Digits[(int)Math.Round(0.5 * (digitA + digitB), MidpointRounding.AwayFromZero)].ToString();
        // Neighbouring first digits: b's first digit alone fits if b goes on; else keep a's digit and go one deeper.
        if (b is not null && b.Length > 1) return b[..1];
        return Digits[digitA] + Midpoint(a.Length > 0 ? a[1..] : "", null);
    }
}
