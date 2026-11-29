using System.Reflection;
using System.Text.Json;

namespace Lilia.Api.Services;

/// <summary>One example from the blog: its slug (the address's <c>?example=</c>), the document's title, and the post it comes from.</summary>
public sealed record BlogExample(string Slug, string Title, string? Post);

/// <summary>
/// The blog's examples ("Open in Lilia", 29 Nov 2026): complete LaTeX documents built into the API
/// (<c>BlogExamples/&lt;slug&gt;.tex</c> and <c>BlogExamples/index.json</c>, embedded). The list is fixed: a reader opens an
/// example by its slug, and no text ever comes from the request, so the link on the blog can't be used to make a
/// document out of anything else.
/// </summary>
public static class BlogExamples
{
    private static readonly Assembly Asm = typeof(BlogExamples).Assembly;
    private const string Prefix = "BlogExamples.";

    /// <summary>The longest slug kept: the column's width.</summary>
    public const int MaxSlugLength = 100;

    public static IReadOnlyList<BlogExample> All { get; } = Load();

    private static readonly Dictionary<string, BlogExample> BySlug =
        All.ToDictionary(e => e.Slug, StringComparer.Ordinal);

    /// <summary>The example with this slug (trimmed, lower-cased), or null: an unknown slug is never read as a file name.</summary>
    public static BlogExample? Find(string? slug)
    {
        if (string.IsNullOrWhiteSpace(slug)) return null;
        var key = slug.Trim().ToLowerInvariant();
        return key.Length <= MaxSlugLength && BySlug.TryGetValue(key, out var example) ? example : null;
    }

    /// <summary>The example's LaTeX source, as written on the blog.</summary>
    public static string Latex(BlogExample example) =>
        Read($"{Prefix}{example.Slug}.tex") ?? throw new InvalidOperationException($"The blog example '{example.Slug}' has no .tex file in the build.");

    private static IReadOnlyList<BlogExample> Load()
    {
        var json = Read($"{Prefix}index.json") ?? throw new InvalidOperationException("BlogExamples/index.json is not in the build.");
        var listed = JsonSerializer.Deserialize<List<BlogExample>>(json, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? [];
        // Only the examples whose file is in the build, each slug once: a line in the index without its file is not offered.
        var files = Asm.GetManifestResourceNames().ToHashSet(StringComparer.Ordinal);
        return listed
            .Where(e => !string.IsNullOrWhiteSpace(e.Slug) && !string.IsNullOrWhiteSpace(e.Title))
            .Select(e => e with { Slug = e.Slug.Trim().ToLowerInvariant(), Title = e.Title.Trim() })
            .Where(e => e.Slug.Length <= MaxSlugLength && files.Contains($"{Prefix}{e.Slug}.tex"))
            .DistinctBy(e => e.Slug)
            .ToList();
    }

    private static string? Read(string name)
    {
        using var stream = Asm.GetManifestResourceStream(name);
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
