using System.Text;
using System.Text.Json;
using Lilia.Core.Entities.Epub;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// One EPUB version the export writes for (3.4 by default; 3.3 and 3.0 selectable), and every per-version decision,
/// read from the catalog: whether a construct is supported there, and what to write instead when it isn't (the
/// construct's own <c>fallback</c>: <c>div</c>, <c>span</c>, or nothing). The default target is data too: the newest
/// EPUB 3 version the catalog marks as an export target.
///
/// <para>Every construct the exporter actually writes is recorded in <see cref="Written"/>, so a test can hold the
/// output to the catalog ("every construct the exporter writes exists and is allowed for the target version").</para>
/// </summary>
public sealed class EpubV2Target
{
    public EpubV2Catalog Catalog { get; }
    public EpubSpecVersion Spec { get; }
    public string Slug => Spec.Slug;

    /// <summary>(kind, name) of every construct written so far for this export, through this class.</summary>
    public HashSet<(string Kind, string Name)> Written { get; } = new();

    private EpubV2Target(EpubV2Catalog catalog, EpubSpecVersion spec)
    {
        Catalog = catalog;
        Spec = spec;
    }

    /// <summary>EPUB 2.0.1 (an OPF 2.0 package, XHTML 1.1 pages, an NCX, no MathML or epub:type): the older-readers file.</summary>
    public bool IsEpub2 => Spec.PackageVersion == "2.0";

    /// <summary>
    /// The target named by <paramref name="requested"/> ("3.4", "epub-3.3", "3.0", "2.0.1"), or the catalog's default:
    /// the newest EPUB 3 version marked as an export target. Piece 2 (3 Dec 2026) writes EPUB 2.0.1 too.
    /// </summary>
    public static EpubV2Target? Resolve(EpubV2Catalog catalog, string? requested, out string? error)
    {
        error = null;
        var packages = catalog.Versions.Values.Where(v => v.Family == "epub" && v.PackageVersion is "3.0" or "2.0").ToList();
        var epub3 = packages.Where(v => v.PackageVersion == "3.0").ToList();
        EpubSpecVersion? spec;
        if (string.IsNullOrWhiteSpace(requested))
        {
            spec = epub3.Where(v => v.IsExportTarget).OrderByDescending(v => v.SortOrder).FirstOrDefault()
                   ?? epub3.OrderByDescending(v => v.SortOrder).FirstOrDefault();
        }
        else
        {
            var slug = requested.Trim().ToLowerInvariant();
            if (!slug.StartsWith("epub-", StringComparison.Ordinal)) slug = "epub-" + slug;
            if (!catalog.Versions.TryGetValue(slug, out spec) || !packages.Contains(spec))
            {
                error = $"Unknown EPUB version '{requested}'. Known: {string.Join(", ", packages.OrderBy(v => v.SortOrder).Select(v => v.Slug[5..]))}.";
                return null;
            }
        }
        if (spec is null) { error = "The EPUB catalog has no EPUB 3 version."; return null; }
        return new EpubV2Target(catalog, spec);
    }

    /// <summary>The outer element construct a block row writes for this target: the row's EPUB 2 element in EPUB 2
    /// (<c>section</c> → <c>div</c>), its own otherwise.</summary>
    public Guid? RowElementId(EpubBlockMapping row) => IsEpub2 && row.Epub2ElementId is { } e2 ? e2 : row.ElementId;

    /// <summary>The element construct an inline mark writes for this target (its EPUB 2 element in EPUB 2).</summary>
    public Guid? InlineElementId(EpubInlineMapping row) => IsEpub2 && row.Epub2ElementId is { } e2 ? e2 : row.ElementId;

    /// <summary>A row this target writes nothing for: dropped, or dropped in EPUB 2 by its EPUB 2 writer
    /// (<c>epub2_template_key = drop</c>: the contents block, whose job the NCX does).</summary>
    public bool Drops(EpubBlockMapping row) => row.Disposition == "drop" || IsEpub2 && row.Epub2TemplateKey == "drop";

    public string? Status(EpubConstruct? c) => c is null ? null : Catalog.Status(c.Id, Slug);

    public bool Supports(EpubConstruct? c) => Status(c) == "supported";

    public bool Supports(string kind, string name) => Supports(Catalog.Find(kind, name));

    /// <summary>Records a construct as written and says whether the target has it.</summary>
    public bool Use(string kind, string name)
    {
        var c = Catalog.Find(kind, name);
        if (!Supports(c)) return false;
        Written.Add((kind, name));
        return true;
    }

    /// <summary>
    /// The element to write for an xhtml-element construct: itself when the target has it, else its fallback element
    /// (<c>div</c>, <c>span</c>) when the target has that, else null (write the content without the element).
    /// </summary>
    public string? Element(Guid? id) => Element(Catalog.Construct(id));

    public string? Element(EpubConstruct? c)
    {
        if (c is null || c.Kind != "xhtml-element") return null;
        if (Supports(c)) { Written.Add((c.Kind, c.Name)); return c.Name; }
        if (c.Fallback is "div" or "span" && Use("xhtml-element", c.Fallback)) return c.Fallback;
        return null;
    }

    public string? ElementNamed(string name) => Element(Catalog.Find("xhtml-element", name));

    /// <summary>An epub:type value or ARIA role to write, or null when the target lacks it (or the attribute itself).</summary>
    public string? Semantic(Guid? id)
    {
        var c = Catalog.Construct(id);
        if (c is null) return null;
        var attribute = c.Kind switch { "structural-semantic" => "epub:type", "aria-role" => "role", _ => null };
        if (attribute is null || !Supports("xhtml-attribute", attribute) || !Supports(c)) return null;
        Written.Add(("xhtml-attribute", attribute));
        Written.Add((c.Kind, c.Name));
        return c.Name;
    }

    public string? SemanticNamed(string kind, string name) => Semantic(Catalog.Find(kind, name)?.Id);

    /// <summary>Whether an XHTML attribute (lang, dir, translate, alttext…) may be written.</summary>
    public bool Attribute(string name) => Use("xhtml-attribute", name);

    /// <summary>A manifest property (mathml, cover-image, nav) the target has.</summary>
    public bool ManifestProperty(string name) => Use("manifest-property", name);

    /// <summary>
    /// The metadata rules for this target: its own rows, or, when it has none (3.3 and 3.0 today), the rows of the
    /// nearest EPUB 3 export target; then the accessibility specification's rows. Each is written only when the
    /// target supports its construct, so the choice stays in the data.
    /// </summary>
    public IReadOnlyList<EpubMetadataRule> MetadataRules()
    {
        var own = Catalog.Rules.Where(r => r.VersionSlug == Slug).ToList();
        if (own.Count == 0)
        {
            var nearest = Catalog.Versions.Values
                .Where(v => v.Family == "epub" && v.PackageVersion == Spec.PackageVersion && Catalog.Rules.Any(r => r.VersionSlug == v.Slug))
                .OrderBy(v => Math.Abs(v.SortOrder - Spec.SortOrder)).ThenByDescending(v => v.SortOrder).FirstOrDefault();
            if (nearest is not null) own = Catalog.Rules.Where(r => r.VersionSlug == nearest.Slug).ToList();
        }
        var a11y = Catalog.Rules.Where(r => Catalog.Versions.TryGetValue(r.VersionSlug, out var v) && v.Family == "epub-a11y" && v.IsExportTarget);
        return own.Concat(a11y).ToList();
    }
}

/// <summary>Markers a cached fragment carries for what only the whole document knows (numbers, links, ids, images).</summary>
public static class EpubV2Tokens
{
    public const char Open = '', Sep = '', Close = '';

    public static string T(string op, string arg = "") => $"{Open}{op}{Sep}{arg}{Close}";

    /// <summary>Each token in <paramref name="text"/>, in order: (start, end exclusive, op, arg).</summary>
    public static IEnumerable<(int Start, int End, string Op, string Arg)> Find(string text)
    {
        var i = 0;
        while ((i = text.IndexOf(Open, i)) >= 0)
        {
            var sep = text.IndexOf(Sep, i + 1);
            var close = sep < 0 ? -1 : text.IndexOf(Close, sep + 1);
            if (sep < 0 || close < 0) yield break;
            yield return (i, close + 1, text[(i + 1)..sep], text[(sep + 1)..close]);
            i = close + 1;
        }
    }
}

/// <summary>XML text and attribute values, safe for XHTML: escaped, with characters XML 1.0 forbids removed.</summary>
public static class EpubV2Xml
{
    public static string Text(string? s) => Escape(s, attribute: false);

    public static string Attr(string? s) => Escape(s, attribute: true);

    private static string Escape(string? s, bool attribute)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var sb = new StringBuilder(s.Length + 16);
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            switch (c)
            {
                case '&': sb.Append("&amp;"); break;
                case '<': sb.Append("&lt;"); break;
                case '>': sb.Append("&gt;"); break;
                case '"' when attribute: sb.Append("&quot;"); break;
                case '\n' or '\r' or '\t' when attribute: sb.Append(' '); break;
                case EpubV2Tokens.Open or EpubV2Tokens.Sep or EpubV2Tokens.Close: break;
                default:
                    if (char.IsHighSurrogate(c))
                    {
                        if (i + 1 < s.Length && char.IsLowSurrogate(s[i + 1])) { sb.Append(c).Append(s[i + 1]); i++; }
                    }
                    else if (char.IsLowSurrogate(c)) { }
                    else if (c < 0x20 && c is not '\n' and not '\r' and not '\t') { }
                    else if (c is '￾' or '￿') { }
                    else sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>An XML id (an NCName) from a label or name: letters, digits, '-', '_', '.'; starts with a letter.</summary>
    public static string Id(string raw)
    {
        var sb = new StringBuilder(raw.Length + 2);
        foreach (var c in raw)
            sb.Append(char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' ? c : '-');
        var id = sb.ToString().Trim('-');
        if (id.Length == 0 || !char.IsAsciiLetter(id[0])) id = "l-" + id;
        return id;
    }
}

/// <summary>Small readers for block content: a string, an int stored as a number or text, a boolean.</summary>
public static class EpubV2Json
{
    public static string Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString() ?? "",
                JsonValueKind.Number => v.GetRawText(),
                _ => "",
            }
            : "";

    public static int Int(JsonElement e, string name, int fallback)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return fallback;
    }

    public static bool IsFalse(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        && (v.ValueKind == JsonValueKind.False || (v.ValueKind == JsonValueKind.String && v.GetString() == "false"));

    public static bool IsTrue(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
        && (v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && v.GetString() == "true"));
}
