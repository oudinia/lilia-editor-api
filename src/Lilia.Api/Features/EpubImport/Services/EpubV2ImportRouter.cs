using System.Text.Json;
using System.Text.RegularExpressions;
using Lilia.Api.Features.EpubExport.Services;
using Lilia.Core.Entities.Epub;

namespace Lilia.Api.Features.EpubImport.Services;

/// <summary>What the router reads of an XHTML element: its name, classes, epub:type values and role.</summary>
public sealed record EpubV2ElementInfo(string Name, IReadOnlySet<string> Classes, IReadOnlySet<string> EpubTypes, string? Role,
    IReadOnlyDictionary<string, string> Attributes)
{
    public bool Has(string attribute) => Attributes.ContainsKey(attribute);
    public string? Attr(string attribute) => Attributes.GetValueOrDefault(attribute);
}

/// <summary>Where an element goes: the block row (its type, variant and reverse writer), and whether it is the section a
/// heading opens (a container read child by child) or a block read whole.</summary>
public sealed record EpubV2BlockRoute(EpubBlockMapping Row, bool Container, int? HeadingLevel)
{
    public string Template => Row.TemplateKey ?? "";
}

/// <summary>
/// The EPUB catalog (API #671) read backwards, for the import (piece 3, 3 Dec 2026). The owner's requirement of 2 Dec
/// ("the #671 catalog decides block and inline mappings… the exporter only reads them") holds for the import too: an
/// element becomes the block whose <c>epub_block_mappings</c> row would write it, and an inline element the mark whose
/// <c>epub_inline_mappings</c> row (or one of its <c>import_synonyms</c>) names it. There is no switch on element names:
/// pointing an element at another block is a row change.
///
/// <para><b>Blocks.</b> A row matches an element when the element is the row's element (or its EPUB 2 element), carries
/// the row's CSS classes, and carries its <c>epub:type</c> or its ARIA role. An EPUB 2 book has neither attribute, so
/// there a row is matched by its class, or by a class named like its <c>epub:type</c> (<c>div class="footnote"</c>, the
/// EPUB 2 convention). The best match wins: element over EPUB 2 element, more classes and a semantic over fewer, then the
/// row's <c>import_priority</c>. A row whose <c>slots</c> name a heading <c>level</c> (<c>"h1"</c>, <c>"h2-h6"</c>) takes the
/// heading elements of that range, and its outer element (the <c>section</c> a heading opens) is a container: read child by
/// child, never as a whole.</para>
///
/// <para><b>Inline marks.</b> Each row's element with its semantics (<c>a[role=doc-biblioref]</c>), its import synonyms
/// (<c>b</c>, <c>span[style*=bold]</c>, <c>a[epub:type=noteref]</c>), and its EPUB 2 element: a plain <c>span</c> there
/// carries the mark's key as its class (<c>span class="underline"</c>), as the export writes it. The most specific
/// selector wins.</para>
/// </summary>
public sealed class EpubV2ImportRouter
{
    private sealed record BlockCandidate(EpubBlockMapping Row, string? Element, string? Epub2Element, string[] Classes,
        string? EpubType, string? Role, (int From, int To)? Levels);

    private sealed record InlineSelector(EpubInlineMapping Row, string Element, (string Attr, string Op, string? Value)[] Conditions);

    private readonly List<BlockCandidate> _blocks = new();
    private readonly List<InlineSelector> _inlines = new();
    private readonly HashSet<string> _navTypes;
    private readonly List<BlockCandidate> _dropped = new();

    public EpubV2Catalog Catalog { get; }

    public EpubV2ImportRouter(EpubV2Catalog catalog)
    {
        Catalog = catalog;
        foreach (var row in catalog.BlockMappings.Where(r => r.Disposition == "render" && r.TemplateKey is not null))
        {
            var levels = Levels(row.Slots);
            var element = catalog.Construct(row.ElementId)?.Name;
            if (element is null && levels is null) continue;
            _blocks.Add(new BlockCandidate(row, element, catalog.Construct(row.Epub2ElementId)?.Name,
                (row.CssClass ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries),
                catalog.Construct(row.EpubTypeId)?.Name, catalog.Construct(row.AriaRoleId)?.Name, levels));
        }

        foreach (var row in catalog.Inlines.Values.Where(r => r.Direction is "both" or "import"))
        {
            if (catalog.Construct(row.ElementId)?.Name is { } el)
            {
                var conds = new List<(string, string, string?)>();
                if (catalog.Construct(row.EpubTypeId)?.Name is { } t) conds.Add(("epub:type", "~=", t));
                if (catalog.Construct(row.AriaRoleId)?.Name is { } r) conds.Add(("role", "~=", r));
                // Semantics are alternatives (a book may carry either): one selector each.
                if (conds.Count == 0) _inlines.Add(new InlineSelector(row, el, Array.Empty<(string, string, string?)>()));
                foreach (var c in conds) _inlines.Add(new InlineSelector(row, el, new[] { c }));
            }
            foreach (var synonym in row.ImportSynonyms)
                if (ParseSelector(synonym) is { } sel) _inlines.Add(new InlineSelector(row, sel.Element, sel.Conditions));
            // EPUB 2: a mark written as a plain span says which by its class (span class="underline", span class="math").
            if (catalog.Construct(row.ElementId)?.Name != "span")
                _inlines.Add(new InlineSelector(row, "span", new[] { ("class", "~=", (string?)row.MarkKey) }));
        }

        // Rows the export writes nothing for, on purpose, that still name what they'd be (the page marker: span
        // epub:type=pagebreak): an imported book's markers of that kind are left out, counted.
        foreach (var row in catalog.BlockMappings.Where(r => r.Disposition == "drop" && r.ElementId is not null))
            _dropped.Add(new BlockCandidate(row, catalog.Construct(row.ElementId)?.Name, null, Array.Empty<string>(),
                catalog.Construct(row.EpubTypeId)?.Name, catalog.Construct(row.AriaRoleId)?.Name, null));

        _navTypes = catalog.Constructs.Values.Where(c => c.Kind == "nav-type").Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The heading levels a row's <c>level</c> slot names (<c>"h1"</c> → 1–1, <c>"h2-h6"</c> → 2–6).</summary>
    private static (int, int)? Levels(string? slots)
    {
        if (string.IsNullOrWhiteSpace(slots)) return null;
        try
        {
            using var json = JsonDocument.Parse(slots);
            if (json.RootElement.ValueKind != JsonValueKind.Object || !json.RootElement.TryGetProperty("level", out var level)
                || level.ValueKind != JsonValueKind.String) return null;
            var m = Regex.Match(level.GetString() ?? "", @"^h([1-6])(?:-h([1-6]))?$");
            if (!m.Success) return null;
            var from = int.Parse(m.Groups[1].Value);
            return (from, m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : from);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The block an element becomes, or null when no row names it (the importer then reads it as a container
    /// or as text, and says so in the diagnostics).</summary>
    public EpubV2BlockRoute? Route(EpubV2ElementInfo el, bool epub2)
    {
        var heading = Regex.Match(el.Name, "^h([1-6])$");
        if (heading.Success)
        {
            var level = int.Parse(heading.Groups[1].Value);
            var row = _blocks.Where(b => b.Levels is { } l && level >= l.From && level <= l.To)
                .OrderByDescending(b => b.Row.ImportPriority).FirstOrDefault();
            return row is null ? null : new EpubV2BlockRoute(row.Row, Container: false, level);
        }

        BlockCandidate? best = null;
        var bestScore = int.MinValue;
        foreach (var b in _blocks)
        {
            int score;
            if (b.Element == el.Name) score = 2;
            else if (b.Epub2Element == el.Name) score = 1;
            else continue;
            if (!b.Classes.All(el.Classes.Contains)) continue;
            score += 10 * b.Classes.Length;
            if (b.EpubType is not null || b.Role is not null)
            {
                var semantic = b.EpubType is { } t && (el.EpubTypes.Contains(t) || el.Classes.Contains(t))
                               || b.Role is { } r && el.Role == r;
                if (semantic) score += 10;
                // An EPUB 2 page has no epub:type or role: a row is then known by its classes alone.
                else if (!(epub2 && b.Classes.Length > 0)) continue;
            }
            // Matched only by its EPUB 2 element (a bare div), with no class or semantics to say which block: too weak to
            // read it as that block (every EPUB 2 div would become an aside), so only a container row takes it.
            if (score == 1 && b.Levels is null) continue;
            score = score * 1000 + b.Row.ImportPriority;
            if (score > bestScore)
            {
                bestScore = score;
                best = b;
            }
        }
        return best is null ? null : new EpubV2BlockRoute(best.Row, Container: best.Levels is not null, null);
    }

    /// <summary>An element a dropped row names by its semantics (a print page marker).</summary>
    public bool IsDroppedMarker(EpubV2ElementInfo el) => _dropped.Any(b => b.Element == el.Name
        && (b.EpubType is { } t && (el.EpubTypes.Contains(t) || el.Classes.Contains(t)) || b.Role is { } r && el.Role == r));

    /// <summary>
    /// The block a bare inner element becomes when it stands alone (a <c>math</c> or an <c>img</c> outside any block):
    /// the row whose inner element it is and that asks for no class or semantics, by import priority (the equation's
    /// row for <c>math</c>, the figure's for <c>img</c>).
    /// </summary>
    public EpubV2BlockRoute? RouteByInner(string inner) =>
        _blocks.Where(b => b.Levels is null && b.EpubType is null && b.Role is null
                           && Catalog.Construct(b.Row.InnerElementId)?.Name == inner)
            .OrderByDescending(b => b.Row.ImportPriority).ThenBy(b => b.Row.Variant.Length)
            .Select(b => new EpubV2BlockRoute(b.Row, false, null)).FirstOrDefault();

    /// <summary>The row a block type and variant is written by, for blocks the import makes itself (a paragraph of
    /// loose text, a chapter break between files).</summary>
    public EpubBlockMapping? Row(string blockType, string variant = "") => Catalog.Mapping(blockType, variant);

    /// <summary>The row whose writer is <paramref name="template"/> (the file break between chapters).</summary>
    public EpubBlockMapping? RowByTemplate(string template) =>
        Catalog.BlockMappings.Where(r => r.TemplateKey == template).OrderByDescending(r => r.ImportPriority).FirstOrDefault();

    /// <summary>An element that is the book's navigation (an epub:type the catalog lists as a nav type: landmarks,
    /// page-list) and that no block row took: skipped, with a diagnostic.</summary>
    public bool IsNavigation(EpubV2ElementInfo el) => el.EpubTypes.Any(_navTypes.Contains);

    /// <summary>The mark an inline element carries, or null (its text is kept without the mark).</summary>
    public EpubInlineMapping? Inline(EpubV2ElementInfo el)
    {
        InlineSelector? best = null;
        foreach (var s in _inlines)
        {
            if (s.Element != el.Name) continue;
            if (!s.Conditions.All(c => Holds(el, c))) continue;
            // The most specific selector wins: a semantic or a value (a[role=doc-biblioref]) over a bare attribute (a[href]).
            if (best is null || Specificity(s) > Specificity(best)) best = s;
        }
        return best?.Row;
    }

    private static int Specificity(InlineSelector s) => s.Conditions.Sum(c => c.Op == "exists" ? 1 : 2);

    private static bool Holds(EpubV2ElementInfo el, (string Attr, string Op, string? Value) c)
    {
        var value = c.Attr switch
        {
            "class" => string.Join(' ', el.Classes),
            "epub:type" => string.Join(' ', el.EpubTypes),
            "role" => el.Role,
            _ => el.Attr(c.Attr),
        };
        if (value is null) return false;
        return c.Op switch
        {
            "exists" => true,
            "=" => value == c.Value,
            "*=" => value.Contains(c.Value ?? "", StringComparison.OrdinalIgnoreCase),
            "~=" => value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(c.Value),
            _ => false,
        };
    }

    private static readonly Regex Selector = new(@"^(?<el>[a-z][a-z0-9]*)(?:\[(?<attr>[a-z:-]+)(?:(?<op>\*?=)(?<val>[^\]]*))?\])?$", RegexOptions.Compiled);

    /// <summary>A synonym written as a small CSS selector: <c>b</c>, <c>a[href]</c>, <c>a[role=doc-noteref]</c>,
    /// <c>span[style*=italic]</c>.</summary>
    private static (string Element, (string, string, string?)[] Conditions)? ParseSelector(string synonym)
    {
        var m = Selector.Match(synonym.Trim());
        if (!m.Success) return null;
        if (!m.Groups["attr"].Success) return (m.Groups["el"].Value, Array.Empty<(string, string, string?)>());
        var attr = m.Groups["attr"].Value;
        var op = m.Groups["op"].Success ? m.Groups["op"].Value : "exists";
        // epub:type and role hold lists: "=" there is membership.
        if (op == "=" && attr is "epub:type" or "role" or "class") op = "~=";
        return (m.Groups["el"].Value, new[] { (attr, op, m.Groups["val"].Success ? (string?)m.Groups["val"].Value.Trim('"', '\'') : null) });
    }

    /// <summary>
    /// The LML delimiters of a delimited mark (<c>**</c> for <c>**text**</c>), from its row's <c>lml_syntax</c> as the
    /// export's parser reads it; null for a mark written by its own handler (maths, links, citations, notes).
    /// </summary>
    public static (string Open, string Close)? Delimiters(EpubInlineMapping row)
    {
        if (row.TemplateKey != "inline-mark") return null;
        var syntax = row.LmlSyntax ?? "";
        foreach (var placeholder in new[] { "text", "code" })
        {
            var at = syntax.IndexOf(placeholder, StringComparison.Ordinal);
            if (at <= 0) continue;
            var open = syntax[..at];
            var close = syntax[(at + placeholder.Length)..];
            if (open.Length > 0 && close.Length > 0 && !open.Any(char.IsLetterOrDigit)) return (open, close);
        }
        return null;
    }

    /// <summary>
    /// The key in a link written from a row's <c>attributes</c> pattern (<c>href=#bib-{key}</c> → the cite key of
    /// <c>…#bib-knuth84</c>; <c>href=#{label}</c> → the label), or null when the link doesn't fit the pattern.
    /// </summary>
    public static string? KeyFromHref(EpubInlineMapping row, string href)
    {
        var pattern = row.Attributes ?? "";
        var m = Regex.Match(pattern, @"href=(?<p>\S+)");
        if (!m.Success) return null;
        var p = m.Groups["p"].Value;
        var brace = p.IndexOf('{');
        if (brace < 0) return null;
        var close = p.IndexOf('}', brace);
        if (close < 0) return null;
        var prefix = p[..brace];
        var suffix = p[(close + 1)..];
        var hash = href.IndexOf('#');
        if (hash < 0 || !prefix.StartsWith('#')) return null;
        var fragment = href[hash..];
        if (!fragment.StartsWith(prefix, StringComparison.Ordinal) || !fragment.EndsWith(suffix, StringComparison.Ordinal)) return null;
        var key = fragment[prefix.Length..(fragment.Length - suffix.Length)];
        return key.Length == 0 ? null : Uri.UnescapeDataString(key);
    }
}
