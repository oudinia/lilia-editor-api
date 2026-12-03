using System.Text.Json;
using Lilia.Api.Services;
using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// Written block fragments, by key: the block's content hash, the catalog version, the writers' version, the target
/// version and the document's rendering context (<see cref="EpubV2BlockRenderer.CacheKey"/>). A re-export after one
/// edit rewrites one block.
///
/// <para>Asynchronous since piece 6 (3 Dec 2026): a read may go to Redis (<see cref="EpubV2LayeredFragmentCache"/>).
/// Neither call ever throws for the cache's sake: a cache that can't answer says "not there".</para>
/// </summary>
public interface IEpubV2FragmentCache
{
    ValueTask<EpubV2Fragment?> GetAsync(string key, CancellationToken ct = default);
    ValueTask SetAsync(string key, EpubV2Fragment fragment, CancellationToken ct = default);
}

/// <summary>This process's memory: about 64 MB of text, least used out first. The first level of the layered cache.</summary>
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

    public ValueTask<EpubV2Fragment?> GetAsync(string key, CancellationToken ct = default) =>
        ValueTask.FromResult(TryGet(key, out var f) ? f : null);

    public ValueTask SetAsync(string key, EpubV2Fragment fragment, CancellationToken ct = default)
    {
        Set(key, fragment);
        return ValueTask.CompletedTask;
    }

    public void Dispose() => _cache.Dispose();
}

/// <summary>
/// Memory in front of Redis (EPUB v2 export, piece 6, 3 Dec 2026): a fragment outlives a restart or a deploy, so the
/// first export after one doesn't write every block again.
///
/// <list type="bullet">
/// <item><b>Where in Redis:</b> the per-user store the compile, bibliography and check caches use
/// (<see cref="IUserCacheStore"/>, keys <c>{Redis:Prefix}u:{user scope}:epub:{memory key}</c>), not the shared
/// <c>IDistributedCache</c>: a fragment is the person's text, so it is kept under their scope like a compiled PDF, and
/// deleting the account (<see cref="UserCache.PurgeUserAsync"/>) removes it with the rest. The key after the scope is
/// exactly the memory cache's.</item>
/// <item><b>How long:</b> <see cref="UserCache.Ttl"/> (3 days), as the compile cache. A writer change still bumps
/// <see cref="EpubV2BlockRenderer.WriterVersion"/>, which is in the key: since fragments now outlive a deploy, a forgotten
/// bump would serve the old writing for up to 3 days.</item>
/// <item><b>When Redis fails:</b> the read answers "not there", the write is skipped, and Redis isn't asked again for
/// <see cref="PauseAfterFailure"/>: a 2,000-block export with Redis down costs one failed call, not 2,000 timeouts. A
/// warning at most once per pause; never a failed export.</item>
/// <item><b>Without an owner</b> (outside a request) or without Redis (<c>Redis:ConnectionString</c> unset): memory
/// only, as before piece 6.</item>
/// </list>
/// </summary>
public sealed class EpubV2LayeredFragmentCache : IEpubV2FragmentCache, IDisposable
{
    public const string Kind = "epub";
    /// <summary>Above this many characters a fragment stays in memory only (a page of drawn formulas, say).</summary>
    public const int MaxRedisCharacters = 4_000_000;
    public static readonly TimeSpan PauseAfterFailure = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(1);

    private readonly EpubV2MemoryFragmentCache _memory;
    private readonly IUserCacheStore? _store;
    private readonly Func<string?> _owner;
    private readonly ILogger _logger;
    private readonly Func<long> _clock;
    private long _pausedUntil;

    public EpubV2LayeredFragmentCache(EpubV2MemoryFragmentCache memory, IUserCacheStore? store, Func<string?> owner, ILogger logger,
        Func<long>? clock = null)
    {
        _memory = memory;
        _store = store;
        _owner = owner;
        _logger = logger;
        _clock = clock ?? (() => Environment.TickCount64);
    }

    /// <summary>Reads from Redis that found a fragment (for tests and the log).</summary>
    public int RedisHits => _redisHits;
    private int _redisHits;

    public async ValueTask<EpubV2Fragment?> GetAsync(string key, CancellationToken ct = default)
    {
        if (_memory.TryGet(key, out var inMemory)) return inMemory;
        if (Scope() is not { } scope) return null;
        try
        {
            var bytes = await _store!.GetAsync(scope, Kind, key).WaitAsync(CallTimeout, ct);
            if (bytes is null || EpubV2StoredFragment.Read(bytes) is not { } fragment) return null;
            Interlocked.Increment(ref _redisHits);
            _memory.Set(key, fragment);
            return fragment;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Pause(ex, "read");
            return null;
        }
    }

    public async ValueTask SetAsync(string key, EpubV2Fragment fragment, CancellationToken ct = default)
    {
        _memory.Set(key, fragment);
        if (fragment.Size > MaxRedisCharacters || Scope() is not { } scope) return;
        try
        {
            await _store!.SetAsync(scope, Kind, key, EpubV2StoredFragment.Write(fragment), UserCache.Ttl).WaitAsync(CallTimeout, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Pause(ex, "write");
        }
    }

    /// <summary>The owner's scope when Redis may be asked now; null for memory only.</summary>
    private string? Scope()
    {
        if (_store is null || _owner() is not { } user) return null;
        if (_clock() < Interlocked.Read(ref _pausedUntil)) return null;
        return CacheOwner.Scope(user);
    }

    private void Pause(Exception ex, string what)
    {
        var now = _clock();
        var until = now + (long)PauseAfterFailure.TotalMilliseconds;
        var before = Interlocked.Exchange(ref _pausedUntil, until);
        if (before <= now)
            _logger.LogWarning("[EpubV2] Redis {What} failed ({Error}); fragments from memory only for {Seconds} s",
                what, ex.GetType().Name, (int)PauseAfterFailure.TotalSeconds);
    }

    public void Dispose() => _memory.Dispose();
}

/// <summary>
/// A fragment as it is kept in Redis: JSON, with a format number so a later shape is read as "not there" rather than
/// wrongly. Plain data only; the constructs (tuples) as pairs.
/// </summary>
public sealed record EpubV2StoredFragment(
    int Format, string Xhtml, string Notes, List<string> Properties, List<string> Warnings, int? SectionLevel,
    string? SectionOpen, string? SectionClose, bool HasMath, int Images, int ImagesWithoutAlt, List<string[]> Constructs)
{
    public const int CurrentFormat = 1;

    public static byte[] Write(EpubV2Fragment f) => JsonSerializer.SerializeToUtf8Bytes(new EpubV2StoredFragment(
        CurrentFormat, f.Xhtml, f.Notes, f.Properties.ToList(), f.Warnings.ToList(), f.SectionLevel, f.SectionOpen, f.SectionClose,
        f.HasMath, f.Images, f.ImagesWithoutAlt, f.Constructs.Select(c => new[] { c.Kind, c.Name }).ToList()));

    public static EpubV2Fragment? Read(byte[] bytes)
    {
        try
        {
            var s = JsonSerializer.Deserialize<EpubV2StoredFragment>(bytes);
            if (s is null || s.Format != CurrentFormat || s.Xhtml is null || s.Notes is null) return null;
            return new EpubV2Fragment(s.Xhtml, s.Notes, s.Properties ?? [], s.Warnings ?? [], s.SectionLevel, s.SectionOpen,
                s.SectionClose, s.HasMath, s.Images, s.ImagesWithoutAlt,
                (s.Constructs ?? []).Where(c => c is { Length: 2 }).Select(c => (c[0], c[1])).ToList());
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
