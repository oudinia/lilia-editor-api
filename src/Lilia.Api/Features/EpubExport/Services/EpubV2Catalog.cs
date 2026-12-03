using System.Security.Cryptography;
using System.Text;
using Lilia.Core.Entities.Epub;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// The EPUB catalog (API #671's six tables) as the v2 exporter reads it: loaded once, in memory, immutable.
///
/// <para>EPUB v2 export, piece 1 (3 Dec 2026, the owner's requirement of 2 Dec: "the #671 catalog decides block and
/// inline mappings, metadata rules and per-version support; the exporter only reads them"). Every element, epub:type,
/// role, manifest property and metadata field the exporter writes is looked up here for the target version; a
/// construct the target lacks falls back as its row says (<see cref="EpubV2Target"/>).</para>
///
/// <para><see cref="Version"/> is a hash of every row the exporter reads, so a changed mapping is a new version and the
/// per-block fragment cache never serves a fragment written from an older catalog.</para>
/// </summary>
public sealed class EpubV2Catalog
{
    public string Version { get; }
    public IReadOnlyDictionary<string, EpubSpecVersion> Versions { get; }
    public IReadOnlyDictionary<Guid, EpubConstruct> Constructs { get; }
    public IReadOnlyList<EpubBlockMapping> BlockMappings { get; }
    public IReadOnlyDictionary<string, EpubInlineMapping> Inlines { get; }
    public IReadOnlyList<EpubMetadataRule> Rules { get; }

    private readonly Dictionary<(string Kind, string Name), EpubConstruct> _byName;
    private readonly Dictionary<(Guid, string), string> _support;
    private readonly Dictionary<(string Type, string Variant), EpubBlockMapping> _blocks;

    public EpubV2Catalog(
        IEnumerable<EpubSpecVersion> versions, IEnumerable<EpubConstruct> constructs, IEnumerable<EpubConstructSupport> support,
        IEnumerable<EpubBlockMapping> blocks, IEnumerable<EpubInlineMapping> inlines, IEnumerable<EpubMetadataRule> rules,
        IEnumerable<EpubConstructFinding>? avoided = null)
    {
        Versions = versions.ToDictionary(v => v.Slug, StringComparer.Ordinal);
        Constructs = constructs.ToDictionary(c => c.Id);
        _byName = Constructs.Values.ToDictionary(c => (c.Kind, c.Name));
        _support = support.ToDictionary(s => (s.ConstructId, s.VersionSlug), s => s.Status);
        // Piece 2: a construct a checker's finding marks "avoid" for a version is absent from it, so its fallback is
        // written instead (the owner's "findings stop them being offered"). It changes the hash, so no cached
        // fragment written with it is served again.
        foreach (var f in avoided ?? Enumerable.Empty<EpubConstructFinding>())
            if (f.Status == "avoid" && f.ConstructId is { } id) _support.Remove((id, f.VersionSlug));
        BlockMappings = blocks.OrderBy(b => b.BlockType, StringComparer.Ordinal).ThenBy(b => b.Variant, StringComparer.Ordinal).ToList();
        _blocks = BlockMappings.ToDictionary(b => (b.BlockType, b.Variant));
        Inlines = inlines.ToDictionary(i => i.MarkKey, StringComparer.Ordinal);
        Rules = rules.OrderBy(r => r.VersionSlug, StringComparer.Ordinal).ThenBy(r => r.ConstructId).ToList();
        Version = ComputeVersion();
    }

    public EpubConstruct? Construct(Guid? id) => id is { } g && Constructs.TryGetValue(g, out var c) ? c : null;

    public EpubConstruct? Find(string kind, string name) => _byName.GetValueOrDefault((kind, name));

    /// <summary>supported / legacy / outdated / deprecated / removed, or null when the version doesn't have it.</summary>
    public string? Status(Guid id, string versionSlug) => _support.GetValueOrDefault((id, versionSlug));

    /// <summary>The row for a block type and variant; the type's default row (empty variant) when the variant has none.</summary>
    public EpubBlockMapping? Mapping(string blockType, string? variant)
    {
        if (!string.IsNullOrEmpty(variant) && _blocks.TryGetValue((blockType, variant), out var exact)) return exact;
        return _blocks.GetValueOrDefault((blockType, ""));
    }

    public bool HasVariant(string blockType, string variant) => _blocks.ContainsKey((blockType, variant));

    private string ComputeVersion()
    {
        var sb = new StringBuilder();
        foreach (var v in Versions.Values.OrderBy(v => v.Slug, StringComparer.Ordinal))
            sb.Append("V|").Append(v.Slug).Append('|').Append(v.Family).Append('|').Append(v.PackageVersion).Append('|').Append(v.IsExportTarget).Append('|').Append(v.SortOrder).Append('\n');
        foreach (var c in Constructs.Values.OrderBy(c => c.Kind, StringComparer.Ordinal).ThenBy(c => c.Name, StringComparer.Ordinal))
            sb.Append("C|").Append(c.Id).Append('|').Append(c.Kind).Append('|').Append(c.Name).Append('|').Append(c.Fallback).Append('|').Append(c.PairedAriaRole).Append('|').Append(c.Epub2Form).Append('\n');
        foreach (var s in _support.OrderBy(s => s.Key.Item1).ThenBy(s => s.Key.Item2, StringComparer.Ordinal))
            sb.Append("S|").Append(s.Key.Item1).Append('|').Append(s.Key.Item2).Append('|').Append(s.Value).Append('\n');
        foreach (var b in BlockMappings)
            sb.Append("B|").Append(b.BlockType).Append('|').Append(b.Variant).Append('|').Append(b.Disposition).Append('|').Append(b.ElementId)
              .Append('|').Append(b.InnerElementId).Append('|').Append(b.EpubTypeId).Append('|').Append(b.AriaRoleId).Append('|').Append(b.CssClass)
              .Append('|').Append(b.TemplateKey).Append('|').Append(b.Slots).Append('|').Append(b.FileSplit).Append('|').Append(b.Nav)
              .Append('|').Append(string.Join(",", b.ManifestProperties)).Append('|').Append(b.MinVersionSlug).Append('|').Append(b.Reason).Append('\n');
        foreach (var i in Inlines.Values.OrderBy(i => i.MarkKey, StringComparer.Ordinal))
            sb.Append("I|").Append(i.MarkKey).Append('|').Append(i.LmlSyntax).Append('|').Append(i.Direction).Append('|').Append(i.ElementId)
              .Append('|').Append(i.EpubTypeId).Append('|').Append(i.AriaRoleId).Append('|').Append(i.Attributes).Append('|')
              .Append(string.Join(",", i.ManifestProperties)).Append('|').Append(i.TemplateKey).Append('\n');
        foreach (var r in Rules)
            sb.Append("R|").Append(r.ConstructId).Append('|').Append(r.VersionSlug).Append('|').Append(r.Requirement).Append('|').Append(r.Source).Append('\n');
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())))[..16].ToLowerInvariant();
    }
}

/// <summary>
/// Loads <see cref="EpubV2Catalog"/> on the first export and keeps it (nothing runs at start-up: the setting may be off
/// for the life of the process). <see cref="Reload"/> drops it, so the next export reads the tables again.
/// </summary>
public sealed class EpubV2CatalogProvider
{
    private readonly IServiceScopeFactory _scopes;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private EpubV2Catalog? _catalog;

    public EpubV2CatalogProvider(IServiceScopeFactory scopes) => _scopes = scopes;

    public async Task<EpubV2Catalog> GetAsync(CancellationToken ct = default)
    {
        if (Volatile.Read(ref _catalog) is { } ready) return ready;
        await _gate.WaitAsync(ct);
        try
        {
            if (_catalog is not null) return _catalog;
            using var scope = _scopes.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
            var catalog = await LoadAsync(db, ct);
            Volatile.Write(ref _catalog, catalog);
            return catalog;
        }
        finally
        {
            _gate.Release();
        }
    }

    public void Reload() => Volatile.Write(ref _catalog, null);

    public static async Task<EpubV2Catalog> LoadAsync(LiliaDbContext db, CancellationToken ct = default)
    {
        var versions = await db.EpubSpecVersions.AsNoTracking().ToListAsync(ct);
        var constructs = await db.EpubConstructs.AsNoTracking().ToListAsync(ct);
        var support = await db.EpubConstructSupport.AsNoTracking().ToListAsync(ct);
        var blocks = await db.EpubBlockMappings.AsNoTracking().ToListAsync(ct);
        var inlines = await db.EpubInlineMappings.AsNoTracking().ToListAsync(ct);
        var rules = await db.EpubMetadataRules.AsNoTracking().ToListAsync(ct);
        var avoided = await db.EpubConstructFindings.AsNoTracking().Where(f => f.Status == "avoid" && f.ConstructId != null).ToListAsync(ct);
        return new EpubV2Catalog(versions, constructs, support, blocks, inlines, rules, avoided);
    }
}
