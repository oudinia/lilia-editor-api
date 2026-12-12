namespace Lilia.Api.Features.EpubValidate;

/// <summary>
/// The validator's findings grouped for a person (12 Dec 2026, the EPUB validator, step 2): by category ("blocks stores",
/// "warning", "accessibility", always all three, with counts), and within each, one issue per message id with its plain
/// texts, how many times it was found and where. Shared by <c>POST /api/epub/validate</c> and the connector's
/// <c>validate_epub</c>, which gives fewer places per issue to keep the reply small.
/// </summary>
public static class EpubValidationView
{
    /// <summary>One message id within a category: its plain texts once, and the places it was found.</summary>
    public sealed record EpubValidationIssue(
        string Id, string Tool, string Severity, bool Blocking, string Title, string? Meaning, string? Fix, bool Known,
        int Count, IReadOnlyList<string> Places, int MorePlaces, string Example);

    public sealed record EpubValidationGroup(string Category, string Label, string Description, int Count, IReadOnlyList<EpubValidationIssue> Issues, int MoreIssues);

    /// <summary>Findings per category, by key: blocksStores, warning, accessibility.</summary>
    public sealed record EpubCategoryCounts(int BlocksStores, int Warning, int Accessibility);

    /// <summary>
    /// The groups, in <see cref="EpubMessageCatalog.Categories"/>'s order. Within a group, blocking issues first, then the
    /// most frequent. <paramref name="maxPlaces"/> places per issue and <paramref name="maxIssues"/> issues per group at
    /// most (the rest counted in <c>MorePlaces</c> and <c>MoreIssues</c>); each example message at most
    /// <paramref name="exampleChars"/> characters.
    /// </summary>
    public static IReadOnlyList<EpubValidationGroup> Groups(IEnumerable<EpubValidationFinding> findings, EpubMessageCatalog catalog, string? language = null,
        int maxPlaces = 20, int maxIssues = 100, int exampleChars = 400)
    {
        var byCategory = findings.GroupBy(f => EpubMessageCatalog.CategoryOf(f.Tool, f.Severity)).ToDictionary(g => g.Key, g => g.ToList());
        var groups = new List<EpubValidationGroup>();
        foreach (var category in EpubMessageCatalog.Categories)
        {
            var label = catalog.Category(category, language);
            var items = byCategory.GetValueOrDefault(category) ?? [];
            var issues = items
                .GroupBy(f => (f.Tool, f.Id))
                .Select(g =>
                {
                    var first = g.First();
                    var plain = catalog.Plain(first, language);
                    var places = g.Select(f => EpubMessageCatalog.Where(f.File, f.Line)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
                    return new EpubValidationIssue(first.Id, first.Tool, first.Severity, g.Any(f => f.Blocking), plain.Title, plain.Meaning, plain.Fix, plain.Known,
                        g.Count(), places.Take(maxPlaces).ToList(), Math.Max(0, places.Count - maxPlaces), Clip(first.Message, exampleChars));
                })
                .OrderByDescending(i => i.Blocking).ThenByDescending(i => i.Count).ThenBy(i => i.Id, StringComparer.Ordinal)
                .ToList();
            groups.Add(new EpubValidationGroup(category, label.Label, label.Description, items.Count, issues.Take(maxIssues).ToList(), Math.Max(0, issues.Count - maxIssues)));
        }
        return groups;
    }

    public static EpubCategoryCounts Count(IEnumerable<EpubValidationFinding> findings)
    {
        var list = findings.Select(f => EpubMessageCatalog.CategoryOf(f.Tool, f.Severity)).ToList();
        return new EpubCategoryCounts(list.Count(c => c == EpubMessageCatalog.BlocksStores), list.Count(c => c == EpubMessageCatalog.Warning),
            list.Count(c => c == EpubMessageCatalog.Accessibility));
    }

    /// <summary>One sentence on the outcome, for a person.</summary>
    public static string Verdict(EpubValidationReport report, EpubCategoryCounts summary)
    {
        if (report.Unavailable is { } why && report.Findings.Count == 0) return why;
        var parts = new List<string>();
        if (summary.BlocksStores > 0) parts.Add($"{summary.BlocksStores} problem{(summary.BlocksStores == 1 ? "" : "s")} that stores refuse");
        if (summary.Accessibility > 0) parts.Add($"{summary.Accessibility} accessibility finding{(summary.Accessibility == 1 ? "" : "s")}");
        if (summary.Warning > 0) parts.Add($"{summary.Warning} warning{(summary.Warning == 1 ? "" : "s")}");
        var found = parts.Count == 0 ? "nothing to fix" : string.Join(", ", parts);
        var head = report.Passed
            ? $"The book passes: nothing a store would refuse ({found})."
            : summary.BlocksStores > 0 ? $"Stores would refuse this book as it is: {found}."
            : report.Findings.Any(f => f.Blocking) ? $"No store would refuse this book, but it has serious accessibility problems: {found}."
            : $"Found {found}.";
        return report.Unavailable is { } partly ? $"{head} {partly}" : head;
    }

    private static string Clip(string text, int max) => text.Length <= max ? text : text[..(max - 3)] + "...";
}
