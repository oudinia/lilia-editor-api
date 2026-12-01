using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lilia.Admin.Data;

/// <summary>One reason an account is on the watchlist: a short code, the plain sentence the page shows, and its weight.</summary>
/// <param name="Title">A tooltip with the detail (the compile token, the words found), when there is one.</param>
public sealed record WatchReason(string Code, string Text, int Weight, string? Title = null);

/// <summary>
/// The watchlist's settings (1 Dec 2026, the owner: "a separate tab for hacking email and similar weird offensive naming").
/// Every value has its default here; the admin's settings change them under <c>Watchlist:</c>, for example
/// <c>Watchlist:HackingWeight = 5</c>, <c>Watchlist:ErrorBurstCount = 20</c>, or add words with
/// <c>Watchlist:ExtraHacking</c>, <c>ExtraImpersonation</c>, <c>ExtraOffensive</c>, <c>ExtraIgnore</c>,
/// <c>ExtraDisposableDomains</c> (arrays). The default word lists are in <c>Data/watchlist-lists.json</c>.
///
/// <para>A score is the sum of the weights of the distinct reasons. It only orders a review queue: nothing is done to
/// an account automatically, and an IP address is never used (privacy rule: no raw IP on accounts).</para>
/// </summary>
public sealed class WatchlistSettings
{
    // Weights: what each kind of reason adds to the score.
    public int HackingWeight { get; set; } = 3;
    public int ImpersonationWeight { get; set; } = 3;
    public int OffensiveWeight { get; set; } = 3;
    public int ThrowawayNameWeight { get; set; } = 1;
    public int DisposableDomainWeight { get; set; } = 2;
    public int ErrorBurstWeight { get; set; } = 2;
    public int BlockedWeight { get; set; } = 2;
    public int ConnectorCapWeight { get; set; } = 2;
    public int CompileFileAccessWeight { get; set; } = 4;
    public int ImportRefusedWeight { get; set; } = 2;
    public int SharedSessionWeight { get; set; } = 3;

    // Thresholds.
    /// <summary>Errors in <see cref="ErrorBurstMinutes"/> that make a burst.</summary>
    public int ErrorBurstCount { get; set; } = 10;
    public int ErrorBurstMinutes { get; set; } = 10;
    /// <summary>The day's connector allowance used up within this many minutes of the day's first action.</summary>
    public int ConnectorCapMinutes { get; set; } = 60;
    /// <summary>Accounts that used the same browser tab and were created within this many minutes of each other.</summary>
    public int SharedSessionMinutes { get; set; } = 30;
    /// <summary>How far back behaviour is read (steps are kept 30 days, errors 90).</summary>
    public int LookbackDays { get; set; } = 30;

    public string[] ExtraHacking { get; set; } = [];
    public string[] ExtraImpersonation { get; set; } = [];
    public string[] ExtraOffensive { get; set; } = [];
    public string[] ExtraIgnore { get; set; } = [];
    public string[] ExtraDisposableDomains { get; set; } = [];

    /// <summary>Lilia's own domains: their names aren't impersonation (their accounts are test accounts anyway).</summary>
    public string[] OwnDomains { get; set; } = ["liliaeditor.com", "lilia.test", "lilia.internal"];

    public static WatchlistSettings From(IConfiguration? configuration) =>
        configuration?.GetSection("Watchlist").Get<WatchlistSettings>() ?? new WatchlistSettings();
}

/// <summary>The default lists, as <c>Data/watchlist-lists.json</c> holds them.</summary>
public sealed class WatchLists
{
    public string[] Hacking { get; set; } = [];
    public string[] Impersonation { get; set; } = [];
    public string[] ImpersonationInDomain { get; set; } = [];
    public string[] Offensive { get; set; } = [];
    public string[] Ignore { get; set; } = [];
    public string[] ThrowawayLocalParts { get; set; } = [];
    public string[] DisposableDomains { get; set; } = [];
    public string[] CompileFileAccess { get; set; } = [];
    public string[] ImportRefused { get; set; } = [];

    private static readonly Lazy<WatchLists> Embedded = new(() =>
    {
        using var stream = typeof(WatchLists).Assembly.GetManifestResourceStream("Lilia.Admin.Data.watchlist-lists.json")
            ?? throw new InvalidOperationException("watchlist-lists.json is not embedded in Lilia.Admin");
        return JsonSerializer.Deserialize<WatchLists>(stream, new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
    });

    public static WatchLists Defaults => Embedded.Value;
}

/// <summary>
/// The name checks, without the database: an address and a display name in, reasons out. How a word matches is in
/// <see cref="WordPattern"/>; how text is prepared is in <see cref="Forms"/>.
/// </summary>
public sealed class WatchlistRules
{
    public const string Hacking = "name.hacking";
    public const string Impersonation = "name.impersonation";
    public const string Offensive = "name.offensive";
    public const string ThrowawayName = "name.throwaway";
    public const string DisposableDomain = "domain.disposable";

    public WatchlistSettings Settings { get; }
    private readonly WordPattern[] _hacking, _impersonation, _impersonationInDomain, _offensive;
    private readonly string[] _ignore;
    private readonly Regex[] _throwaway;
    private readonly string[] _disposable;
    public WatchLists Lists { get; }

    public WatchlistRules(WatchlistSettings? settings = null, WatchLists? lists = null)
    {
        Settings = settings ?? new WatchlistSettings();
        Lists = lists ?? WatchLists.Defaults;
        _hacking = WordPattern.Parse(Lists.Hacking.Concat(Settings.ExtraHacking));
        _impersonation = WordPattern.Parse(Lists.Impersonation.Concat(Settings.ExtraImpersonation));
        _impersonationInDomain = WordPattern.Parse(Lists.ImpersonationInDomain);
        _offensive = WordPattern.Parse(Lists.Offensive.Concat(Settings.ExtraOffensive));
        _ignore = Lists.Ignore.Concat(Settings.ExtraIgnore).Select(Forms.Fold).Where(w => w.Length > 0).Distinct().ToArray();
        _throwaway = Lists.ThrowawayLocalParts.Select(p => new Regex(p, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50))).ToArray();
        _disposable = Lists.DisposableDomains.Concat(Settings.ExtraDisposableDomains).Select(d => d.Trim().TrimStart('@').ToLowerInvariant())
            .Where(d => d.Length > 0).Distinct().ToArray();
    }

    public WatchlistRules(IConfiguration? configuration) : this(WatchlistSettings.From(configuration)) { }

    /// <summary>The reasons an address and a name give, at most one per kind.</summary>
    public IReadOnlyList<WatchReason> ForName(string? email, string? displayName)
    {
        var (local, domain) = Split(email);
        // A plus-address's tag counts: jane+hacking@ is the same as janehacking@.
        var parts = new List<(string Where, Forms Text)>
        {
            ("Address", new Forms(local)),
            ("Name", new Forms(displayName)),
        };
        var own = Settings.OwnDomains.Any(d => domain == d || domain.EndsWith("." + d, StringComparison.Ordinal));
        if (!own) parts.Insert(1, ("Domain", new Forms(DomainName(domain))));

        var reasons = new List<WatchReason>();
        void Add(string code, int weight, IEnumerable<(string Where, string Word)> found)
        {
            var list = found.Distinct().ToList();
            if (list.Count == 0 || weight <= 0) return;
            var first = list[0];
            var more = list.Count > 1 ? $" (and {list.Count - 1} more)" : "";
            reasons.Add(new WatchReason(code, $"{first.Where} contains '{first.Word}'{more}", weight,
                string.Join(", ", list.Select(f => $"{f.Where.ToLowerInvariant()}: {f.Word}"))));
        }

        Add(Hacking, Settings.HackingWeight, Find(parts, _hacking));
        var impersonation = Find(parts, _impersonation).ToList();
        if (!own) impersonation.AddRange(Find([("Domain", new Forms(DomainName(domain)))], _impersonationInDomain));
        Add(Impersonation, Settings.ImpersonationWeight, impersonation);
        Add(Offensive, Settings.OffensiveWeight, Find(parts, _offensive));

        var bare = local.Split('+')[0];
        if (Settings.ThrowawayNameWeight > 0 && bare.Length > 0 && _throwaway.Any(r => SafeMatch(r, bare)))
            reasons.Add(new WatchReason(ThrowawayName, "Address looks made up to throw away", Settings.ThrowawayNameWeight, bare));

        if (Settings.DisposableDomainWeight > 0 && domain.Length > 0
            && _disposable.FirstOrDefault(d => domain == d || domain.EndsWith("." + d, StringComparison.Ordinal)) is { } provider)
            reasons.Add(new WatchReason(DisposableDomain, "Throwaway email provider", Settings.DisposableDomainWeight, provider));
        return reasons;
    }

    private IEnumerable<(string Where, string Word)> Find(IEnumerable<(string Where, Forms Text)> parts, WordPattern[] patterns)
    {
        foreach (var (where, text) in parts)
            foreach (var p in patterns)
                if (p.IsIn(text, _ignore)) yield return (where, p.Display);
    }

    private static bool SafeMatch(Regex r, string s)
    {
        try { return r.IsMatch(s); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    internal static (string Local, string Domain) Split(string? email)
    {
        email = (email ?? "").Trim().ToLowerInvariant();
        var at = email.LastIndexOf('@');
        return at < 0 ? (email, "") : (email[..at], email[(at + 1)..]);
    }

    /// <summary>The domain without its last label (<c>hackers.example.com</c> → <c>hackers.example</c>): "com" is no word.</summary>
    internal static string DomainName(string domain)
    {
        var dot = domain.LastIndexOf('.');
        return dot <= 0 ? domain : domain[..dot];
    }
}

/// <summary>
/// One list entry. <c>word</c> matches a whole word; <c>word*</c> a word that starts with it; <c>*word*</c> anywhere in
/// the text with the separators taken out. A match inside one of the ignored words (<c>shellfish</c>, <c>Scunthorpe</c>)
/// doesn't count.
/// </summary>
public sealed record WordPattern(string Word, WordPattern.Mode How)
{
    public enum Mode { Whole, Prefix, Anywhere }

    public static WordPattern? ParseOne(string raw)
    {
        var s = raw.Trim();
        var mode = Mode.Whole;
        if (s.Length > 2 && s[0] == '*' && s[^1] == '*') { mode = Mode.Anywhere; s = s[1..^1]; }
        else if (s.Length > 1 && s[^1] == '*') { mode = Mode.Prefix; s = s[..^1]; }
        // Written as people type it ("1337", "h4x0r"), compared as the letters it reads as.
        var word = Forms.Fold(Forms.Leet(s, 'i')).Replace(" ", "");
        if (word.Length == 0) word = Forms.Fold(s).Replace(" ", "");
        var display = s.ToLowerInvariant();
        return word.Length == 0 ? null : new WordPattern(word, mode) { Display = display };
    }

    /// <summary>The entry as written, for the page ("Address contains 'hack'").</summary>
    public string Display { get; init; } = "";

    public static WordPattern[] Parse(IEnumerable<string> entries) =>
        entries.Select(ParseOne).OfType<WordPattern>().DistinctBy(p => (p.Word, p.How)).ToArray();

    public bool IsIn(Forms text, IReadOnlyList<string> ignore)
    {
        foreach (var form in text.All)
        {
            if (How == Mode.Anywhere)
            {
                if (Occurs(form.Joined, Word, ignore)) return true;
                continue;
            }
            foreach (var token in form.Tokens)
            {
                var hit = How == Mode.Whole ? token == Word : token.StartsWith(Word, StringComparison.Ordinal);
                if (hit && !Covered(token, 0, Word.Length, ignore)) return true;
            }
        }
        return false;
    }

    private static bool Occurs(string s, string word, IReadOnlyList<string> ignore)
    {
        for (var i = s.IndexOf(word, StringComparison.Ordinal); i >= 0; i = s.IndexOf(word, i + 1, StringComparison.Ordinal))
            if (!Covered(s, i, word.Length, ignore)) return true;
        return false;
    }

    /// <summary>Whether [start, start+length) of <paramref name="s"/> sits inside an occurrence of an ignored word.</summary>
    internal static bool Covered(string s, int start, int length, IReadOnlyList<string> ignore)
    {
        foreach (var w in ignore)
        {
            if (w.Length < length) continue;
            for (var p = s.IndexOf(w, StringComparison.Ordinal); p >= 0; p = s.IndexOf(w, p + 1, StringComparison.Ordinal))
                if (p <= start && p + w.Length >= start + length) return true;
        }
        return false;
    }
}

/// <summary>
/// A piece of text ready to match: lower case, accents removed, then split into words. Read three ways: as written
/// (digits separate words: <c>hack4fun</c> → hack, fun), and with leetspeak undone, once with 1 as i and once as l
/// (<c>h4ck3r</c> → hacker, <c>1337</c> → leet). Separators are anything but a letter: . _ - + space, digits.
/// </summary>
public sealed class Forms
{
    public sealed record Form(IReadOnlyList<string> Tokens, string Joined);

    public IReadOnlyList<Form> All { get; }

    public Forms(string? text)
    {
        var all = new List<Form>();
        if (!string.IsNullOrWhiteSpace(text))
        {
            all.Add(Make(Fold(text)));
            if (text.Any(c => LeetChars.Contains(c)))
            {
                all.Add(Make(Fold(Leet(text, 'i'))));
                all.Add(Make(Fold(Leet(text, 'l'))));
            }
        }
        All = all.DistinctBy(f => f.Joined + "|" + string.Join(' ', f.Tokens)).ToList();
    }

    private const string LeetChars = "013457@$!";

    /// <summary>Leetspeak undone: 0→o, 1→<paramref name="one"/> (i or l), 3→e, 4→a, 5→s, 7→t, @→a, $→s, !→i.</summary>
    public static string Leet(string s, char one)
    {
        var b = new StringBuilder(s.Length);
        foreach (var c in s)
            b.Append(c switch
            {
                '0' => 'o', '1' => one, '3' => 'e', '4' => 'a', '5' => 's', '7' => 't', '@' => 'a', '$' => 's', '!' => 'i',
                _ => c,
            });
        return b.ToString();
    }

    /// <summary>Lower case, accents taken off (enculé → encule), every non-letter a space.</summary>
    public static string Fold(string s)
    {
        var d = s.Normalize(NormalizationForm.FormD);
        var b = new StringBuilder(d.Length);
        foreach (var c in d)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark) continue;
            b.Append(char.IsLetter(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return string.Join(' ', b.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private static Form Make(string folded)
    {
        var tokens = folded.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new Form(tokens, string.Concat(tokens));
    }
}
