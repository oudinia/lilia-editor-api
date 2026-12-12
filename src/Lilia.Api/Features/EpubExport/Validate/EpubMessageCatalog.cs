using System.Text.Json;
using System.Text.Json.Serialization;

namespace Lilia.Api.Features.EpubValidate;

/// <summary>A message's plain texts in one language: a title, what it means for a reader or a store, and how to fix it.</summary>
public sealed record EpubMessageText(
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("meaning")] string Meaning,
    [property: JsonPropertyName("fix")] string Fix);

/// <summary>One checker message id in the catalog: the tool that reports it, its usual category and its texts per language.</summary>
public sealed record EpubMessageEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("tool")] string Tool,
    [property: JsonPropertyName("category")] string Category,
    [property: JsonPropertyName("texts")] IReadOnlyDictionary<string, EpubMessageText> Texts);

/// <summary>A category's label and description in one language.</summary>
public sealed record EpubCategoryText(
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("description")] string Description);

public sealed record EpubCategoryEntry(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("texts")] IReadOnlyDictionary<string, EpubCategoryText> Texts);

/// <summary>A finding as the person reads it: its category and plain texts, and where it is ("EPUB/ch1.xhtml, line 7").</summary>
/// <param name="Known">The id is in the catalog; when false the title is the checker's own text and there is no meaning or fix.</param>
public sealed record EpubPlainFinding(string Category, string Title, string? Meaning, string? Fix, string? Where, bool Known);

/// <summary>
/// The plain-language texts for the validator's findings (12 Dec 2026, the EPUB validator, step 2): EPUBCheck's message
/// ids (RSC-005, OPF-014…) and Ace's rule ids (color-contrast, metadata-accessmode…), each with a title, what it means for
/// a reader or a store, and how to fix it. Data, not code branches, as the EPUB catalog is: <c>epub-messages.json</c>,
/// embedded in the API, with the texts under a language key (English only for now; French and Spanish go next to it).
///
/// <para>The category a finding is shown under comes from what the checker said, not the table: an EPUBCheck fatal or
/// error "blocks stores" (stores run EPUBCheck and refuse the book), an EPUBCheck warning is a "warning", every Ace
/// finding is "accessibility". The table's category is the id's usual one, for reading the table. An id not in the table
/// keeps the checker's own text.</para>
/// </summary>
public sealed class EpubMessageCatalog
{
    public const string BlocksStores = "blocks-stores";
    public const string Warning = "warning";
    public const string Accessibility = "accessibility";

    /// <summary>The categories, in the order the answer gives them.</summary>
    public static readonly IReadOnlyList<string> Categories = [BlocksStores, Warning, Accessibility];

    public const string DefaultLanguage = "en";

    private const string ResourceName = "EpubValidate.epub-messages.json";

    private static readonly Lazy<EpubMessageCatalog> Embedded = new(() =>
    {
        using var stream = typeof(EpubMessageCatalog).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded {ResourceName} is missing from the API.");
        return Parse(stream);
    });

    /// <summary>The catalog built into the API.</summary>
    public static EpubMessageCatalog Default => Embedded.Value;

    public IReadOnlyList<EpubMessageEntry> Messages { get; }
    public IReadOnlyList<EpubCategoryEntry> CategoryEntries { get; }
    public IReadOnlyList<string> Languages { get; }

    private readonly Dictionary<(string Tool, string Id), EpubMessageEntry> _byId;
    private readonly Dictionary<string, EpubCategoryEntry> _categories;

    private EpubMessageCatalog(IReadOnlyList<EpubMessageEntry> messages, IReadOnlyList<EpubCategoryEntry> categories, IReadOnlyList<string> languages)
    {
        Messages = messages;
        CategoryEntries = categories;
        Languages = languages;
        _byId = new Dictionary<(string, string), EpubMessageEntry>();
        foreach (var m in messages)
            if (!_byId.TryAdd((m.Tool, Normalize(m.Tool, m.Id)), m))
                throw new InvalidOperationException($"epub-messages.json lists {m.Tool} {m.Id} twice.");
        _categories = categories.ToDictionary(c => c.Id, StringComparer.Ordinal);
    }

    /// <summary>Reads a catalog in <c>epub-messages.json</c>'s shape.</summary>
    public static EpubMessageCatalog Parse(Stream json)
    {
        var file = JsonSerializer.Deserialize<CatalogFile>(json) ?? throw new InvalidOperationException("epub-messages.json is empty.");
        return new EpubMessageCatalog(file.Messages ?? [], file.Categories ?? [], file.Languages ?? [DefaultLanguage]);
    }

    /// <summary>
    /// The key an id is matched by: EPUBCheck's ids upper case with a hyphen (it names some HTM_058, MED_007), Ace's lower
    /// case (Ace builds metadata ids from property names, and one keeps a capital: metadata-accessibilityFeature-…).
    /// EPUBCheck's lower-case suffixes (RSC-007w, OPF-004c) stay as they are.
    /// </summary>
    private static string Normalize(string tool, string id)
    {
        var trimmed = id.Trim();
        if (tool != "epubcheck") return trimmed.ToLowerInvariant();
        var hyphen = trimmed.Replace('_', '-');
        return hyphen.Length >= 7 ? hyphen[..7].ToUpperInvariant() + hyphen[7..] : hyphen.ToUpperInvariant();
    }

    /// <summary>The catalog's entry for a checker's id, or null.</summary>
    public EpubMessageEntry? Find(string tool, string id) =>
        string.IsNullOrWhiteSpace(id) ? null : _byId.GetValueOrDefault((tool, Normalize(tool, id)));

    /// <summary>The texts in <paramref name="language"/>, else English.</summary>
    public static EpubMessageText TextOf(EpubMessageEntry entry, string? language) =>
        language is not null && entry.Texts.TryGetValue(language, out var t) ? t : entry.Texts[DefaultLanguage];

    /// <summary>A category's label and description in <paramref name="language"/>, else English.</summary>
    public EpubCategoryText Category(string category, string? language = null)
    {
        var entry = _categories[category];
        return language is not null && entry.Texts.TryGetValue(language, out var t) ? t : entry.Texts[DefaultLanguage];
    }

    /// <summary>The category a finding is shown under, from what its checker said (see the class summary).</summary>
    public static string CategoryOf(string tool, string severity) =>
        tool != "epubcheck" ? Accessibility : severity is "fatal" or "error" ? BlocksStores : Warning;

    /// <summary>Where a finding is, for a person: "EPUB/ch1.xhtml, line 7", the file alone, or null (the whole book).</summary>
    public static string? Where(string? file, int? line) =>
        string.IsNullOrEmpty(file) ? null : line is { } l ? $"{file}, line {l}" : file;

    /// <summary>A finding in plain words: the catalog's texts when it knows the id, else the checker's own message.</summary>
    public EpubPlainFinding Plain(EpubValidationFinding f, string? language = null)
    {
        var category = CategoryOf(f.Tool, f.Severity);
        var where = Where(f.File, f.Line);
        if (Find(f.Tool, f.Id) is { } entry)
        {
            var text = TextOf(entry, language);
            return new EpubPlainFinding(category, text.Title, text.Meaning, text.Fix, where, true);
        }
        return new EpubPlainFinding(category, f.Message, null, null, where, false);
    }

    private sealed class CatalogFile
    {
        [JsonPropertyName("languages")] public List<string>? Languages { get; init; }
        [JsonPropertyName("categories")] public List<EpubCategoryEntry>? Categories { get; init; }
        [JsonPropertyName("messages")] public List<EpubMessageEntry>? Messages { get; init; }
    }
}
