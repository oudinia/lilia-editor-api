using System.Text.RegularExpressions;

namespace Lilia.Import.Services;

/// <summary>
/// Post-parse pass that walks the raw LaTeX source once and collects
/// every command / environment it sees, with per-token counts. Feeds
/// the LaTeX catalog (Phase 2) — ILatexCatalogService then attributes
/// each token to its package and records usage against the review
/// session so we get observability on what users throw at us.
/// </summary>
public static class LatexCatalogTokenScanner
{
    // \cmd (optional star) — captures the bare name without backslash.
    // Excludes LaTeX-internal tokens like \@, \%, \{, \}, \\ (single char).
    private static readonly Regex CommandRegex = new(@"\\([a-zA-Z]+\*?)", RegexOptions.Compiled);

    // \begin{env} and \end{env} — we only count \begin so each env = 1.
    private static readonly Regex BeginEnvRegex = new(@"\\begin\s*\{([^}]+)\}", RegexOptions.Compiled);

    /// <summary>
    /// Walk the source once, return a dictionary keyed by
    /// (name, kind) with hit counts. Kind is "command" or "environment".
    /// Caller pairs with a catalog lookup to resolve package attribution.
    /// </summary>
    public static Dictionary<(string Name, string Kind), int> Scan(string latexSource)
    {
        var counts = new Dictionary<(string, string), int>();

        foreach (Match m in BeginEnvRegex.Matches(latexSource))
        {
            var env = m.Groups[1].Value.Trim();
            if (string.IsNullOrEmpty(env)) continue;
            var key = (env, "environment");
            counts[key] = counts.TryGetValue(key, out var v) ? v + 1 : 1;
        }

        foreach (Match m in CommandRegex.Matches(latexSource))
        {
            var name = m.Groups[1].Value;
            // Skip begin/end — handled as environments above.
            if (name == "begin" || name == "end") continue;
            var key = (name, "command");
            counts[key] = counts.TryGetValue(key, out var v) ? v + 1 : 1;
        }

        return counts;
    }

    /// <summary>
    /// <paramref name="counts"/> less the tokens of the sources the import keeps verbatim (11 Dec 2026, Grok on the test
    /// copy: a figure drawn with <c>\textcolor{blue}{\rule{1cm}{2cm}}</c> is kept and drawn as a drawn figure, its source
    /// passed to LaTeX as written, yet the review listed <c>\rule</c> (3) and <c>\textcolor</c> (2) as "Unsupported").
    /// Nothing in a kept source is converted, so nothing in it can be unsupported: a token <paramref name="wouldBeUnsupported"/>
    /// counts only its uses outside those sources, and goes from the list when it has none. A token the catalog covers keeps
    /// its count, so the coverage figures still see what the drawings use.
    /// </summary>
    public static void SubtractKept(
        Dictionary<(string Name, string Kind), int> counts,
        IEnumerable<string> keptSources,
        Func<(string Name, string Kind), bool> wouldBeUnsupported)
    {
        foreach (var source in keptSources)
        {
            if (string.IsNullOrEmpty(source)) continue;
            foreach (var (key, inSource) in Scan(source))
            {
                if (!counts.TryGetValue(key, out var total) || !wouldBeUnsupported(key)) continue;
                var left = total - inSource;
                if (left > 0) counts[key] = left;
                else counts.Remove(key);
            }
        }
    }
}
