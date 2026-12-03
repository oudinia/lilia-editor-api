using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// Written block fragments, by key: the block's content hash, the catalog version, the target version and the
/// document's rendering context (<see cref="EpubV2BlockRenderer.CacheKey"/>). A re-export after one edit rewrites one
/// block.
///
/// <para>Piece 1 keeps them in this process's memory. The same interface over Redis (<c>IDistributedCache</c>, as
/// <c>CompileCache</c> uses) is the next step: <see cref="EpubV2Fragment"/> is plain data (strings and lists), so it
/// serialises to JSON as is, under the same key, with a sliding expiry; the in-memory cache then sits in front of it as
/// the first level.</para>
/// </summary>
public interface IEpubV2FragmentCache
{
    bool TryGet(string key, out EpubV2Fragment fragment);
    void Set(string key, EpubV2Fragment fragment);
}

public sealed class EpubV2MemoryFragmentCache : IEpubV2FragmentCache, IDisposable
{
    /// <summary>About 64 MB of text (characters counted), whatever the number of documents.</summary>
    private const long CharacterBudget = 32_000_000;

    private readonly MemoryCache _cache = new(new MemoryCacheOptions { SizeLimit = CharacterBudget, CompactionPercentage = 0.25 });

    public bool TryGet(string key, out EpubV2Fragment fragment)
    {
        if (_cache.TryGetValue(key, out var value) && value is EpubV2Fragment f)
        {
            fragment = f;
            return true;
        }
        fragment = null!;
        return false;
    }

    public void Set(string key, EpubV2Fragment fragment) =>
        _cache.Set(key, fragment, new MemoryCacheEntryOptions { Size = fragment.Size, SlidingExpiration = TimeSpan.FromHours(12) });

    public void Dispose() => _cache.Dispose();
}
