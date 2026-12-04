using System.Text.RegularExpressions;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>How a theorem kind prints: its amsthm style (plain, definition, remark), the counter it counts with (its
/// own, or a shared one: <c>\newtheorem{lemma}[theorem]{Lemma}</c>), and the sectioning unit it is numbered within.</summary>
public sealed record EpubV2TheoremKind(string Style, string Counter, string? Within);

/// <summary>
/// The document's theorem kinds, read from its preamble as LaTeX reads them (4 Dec 2026, the comparison's fix 7): the
/// PDF numbered a lemma sharing the theorem counter "Lemma 2" where the EPUB said "Lemma 1", and printed plain-style
/// bodies in italic where the EPUB's were upright.
/// <list type="bullet">
/// <item><c>\theoremstyle{definition}</c> sets the style of the kinds declared after it;</item>
/// <item><c>\newtheorem{lemma}[theorem]{Lemma}</c> shares <c>theorem</c>'s counter;</item>
/// <item><c>\newtheorem{theorem}{Theorem}[section]</c> numbers within sections ("2.1").</item>
/// </list>
/// A kind the preamble doesn't declare is Lilia's own (<c>LaTeXPreamble.TheoremEnvironments</c>): plain style, its own
/// counter, as the PDF prints it.
/// </summary>
public static class EpubV2Theorems
{
    private static readonly Regex Declaration = new(
        @"\\theoremstyle\s*\{(?<style>[^{}]*)\}|\\newtheorem(?<star>\*?)\s*\{(?<env>[^{}]+)\}\s*(?:\[(?<shared>[^\]]*)\])?\s*\{[^{}]*\}\s*(?:\[(?<within>[^\]]*)\])?",
        RegexOptions.Compiled);

    public static IReadOnlyDictionary<string, EpubV2TheoremKind> Read(string? preamble)
    {
        var kinds = new Dictionary<string, EpubV2TheoremKind>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(preamble)) return kinds;
        var style = "plain";
        foreach (Match m in Declaration.Matches(preamble))
        {
            if (m.Groups["style"].Success)
            {
                style = m.Groups["style"].Value.Trim() is { Length: > 0 } s ? s : "plain";
                continue;
            }
            var env = m.Groups["env"].Value.Trim();
            if (env.Length == 0) continue;
            var shared = m.Groups["shared"].Success && m.Groups["shared"].Value.Trim().Length > 0 ? m.Groups["shared"].Value.Trim() : null;
            // A counter shared with a kind that shares another's is that other's (LaTeX resolves it once, at declaration).
            var counter = shared is not null && kinds.TryGetValue(shared, out var owner) ? owner.Counter : shared ?? env;
            var within = shared is null && m.Groups["within"].Success && m.Groups["within"].Value.Trim().Length > 0
                ? m.Groups["within"].Value.Trim()
                : shared is not null && kinds.TryGetValue(shared, out var o) ? o.Within : null;
            kinds[env] = new EpubV2TheoremKind(style, counter, within);
        }
        return kinds;
    }

    /// <summary>The kind's style: the preamble's, else plain (Lilia's own kinds), "proof" for a proof.</summary>
    public static string StyleOf(IReadOnlyDictionary<string, EpubV2TheoremKind>? kinds, string kind)
    {
        if (kind.Equals("proof", StringComparison.OrdinalIgnoreCase)) return "proof";
        var bare = kind.TrimEnd('*');
        return kinds is not null && kinds.TryGetValue(bare, out var k) && k.Style is "definition" or "remark" ? k.Style : "plain";
    }
}
