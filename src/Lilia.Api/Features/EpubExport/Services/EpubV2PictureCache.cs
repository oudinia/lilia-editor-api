using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lilia.Api.Services;
using Microsoft.Extensions.Caching.Memory;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>
/// Drawn pictures kept across exports (EPUB v2 export, 4 Dec 2026): a formula or raw-LaTeX picture, keyed by its LaTeX,
/// the definitions it was drawn with (a hash of the preamble lines it got), the picture setup and the TeX engine's
/// version, so a second export of the same book draws nothing it has drawn before, even after a restart, a deploy or a
/// change to the writer (the fragment cache's key changes then; a picture's doesn't).
///
/// <list type="bullet">
/// <item><b>Where:</b> this process's memory (64 MB, least used out first), then the per-user Redis store the fragment
/// cache uses (<see cref="IUserCacheStore"/>, kind <c>epubpic</c>, <see cref="UserCache.Ttl"/>): a picture is the person's
/// own content, so it lives under their scope and goes with their account (<see cref="UserCache.PurgeUserAsync"/>).</item>
/// <item><b>What:</b> a picture, or the reason LaTeX refused it (so a formula that never draws isn't compiled again
/// each export either). A passing failure (busy, a timeout) is never kept.</item>
/// <item><b>When Redis fails:</b> as the fragment cache: "not there", and Redis isn't asked again for 30 s.</item>
/// </list>
/// </summary>
public sealed class EpubV2PictureCache
{
    public const string Kind = "epubpic";
    /// <summary>Bumped when how a picture is drawn changes (its preamble, its wrapping, its conversion).</summary>
    public const string PicturesVersion = "2026-12-04.1";
    public static readonly TimeSpan PauseAfterFailure = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(1);

    private static readonly MemoryCache Memory = new(new MemoryCacheOptions { SizeLimit = 64L * 1024 * 1024 });

    private readonly IUserCacheStore? _store;
    private readonly Func<string?> _owner;
    private readonly ILogger? _logger;
    private long _pausedUntil;
    private int _redisHits;

    public EpubV2PictureCache(IUserCacheStore? store, Func<string?> owner, ILogger? logger = null)
    {
        _store = store;
        _owner = owner;
        _logger = logger;
    }

    /// <summary>Memory only (tests, and a renderer made without the app's wiring).</summary>
    public static EpubV2PictureCache MemoryOnly { get; } = new(null, () => null);

    /// <summary>Empties this process's memory (tests: to show a picture comes back from Redis).</summary>
    internal static void ForgetMemory() => Memory.Compact(1.0);

    /// <summary>Pictures found in Redis (for tests and the log).</summary>
    public int RedisHits => Volatile.Read(ref _redisHits);

    /// <summary>The key: the kind of picture, its LaTeX, the definitions and setup it was drawn with, the engine's version.</summary>
    public static string Key(string kind, string source, string definitions, string setup) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{PicturesVersion}\u0000{EngineVersion}\u0000{kind}\u0000{source}\u0000{SHA256Hex(definitions)}\u0000{setup}"))).ToLowerInvariant();

    private static string SHA256Hex(string s) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    public async ValueTask<EpubV2PictureResult?> GetAsync(string key, CancellationToken ct = default)
    {
        if (Memory.TryGetValue(key, out EpubV2PictureResult? known) && known is not null) return known;
        if (Scope() is not { } scope) return null;
        try
        {
            var bytes = await _store!.GetAsync(scope, Kind, key).WaitAsync(CallTimeout, ct);
            if (bytes is null || Read(bytes) is not { } found) return null;
            Interlocked.Increment(ref _redisHits);
            Remember(key, found);
            return found;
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

    /// <summary>Keeps a picture or a lasting refusal; a passing failure is not kept.</summary>
    public async ValueTask SetAsync(string key, EpubV2PictureResult result, CancellationToken ct = default)
    {
        if (result.Transient || (result.Picture is null && result.Error is null)) return;
        Remember(key, result);
        if (Scope() is not { } scope) return;
        try
        {
            await _store!.SetAsync(scope, Kind, key, Write(result), UserCache.Ttl).WaitAsync(CallTimeout, ct);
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

    private static void Remember(string key, EpubV2PictureResult result) =>
        Memory.Set(key, result, new MemoryCacheEntryOptions { Size = (result.Picture?.Data.Length ?? 0) + 256, SlidingExpiration = TimeSpan.FromHours(12) });

    private string? Scope()
    {
        if (_store is null || _owner() is not { } user) return null;
        if (Environment.TickCount64 < Interlocked.Read(ref _pausedUntil)) return null;
        return CacheOwner.Scope(user);
    }

    private void Pause(Exception ex, string what)
    {
        var now = Environment.TickCount64;
        var before = Interlocked.Exchange(ref _pausedUntil, now + (long)PauseAfterFailure.TotalMilliseconds);
        if (before <= now)
            _logger?.LogWarning("[EpubV2] Redis picture {What} failed ({Error}); pictures from memory only for {Seconds} s",
                what, ex.GetType().Name, (int)PauseAfterFailure.TotalSeconds);
    }

    private sealed record KeptPicture(int F, string? T, double? H, string? D, string? E);

    internal static byte[] Write(EpubV2PictureResult r) => JsonSerializer.SerializeToUtf8Bytes(new KeptPicture(1, r.Picture?.MediaType, r.Picture?.HeightEm,
        r.Picture is null ? null : Convert.ToBase64String(r.Picture.Data), r.Picture is null ? r.Error : null));

    internal static EpubV2PictureResult? Read(byte[] bytes)
    {
        try
        {
            var s = JsonSerializer.Deserialize<KeptPicture>(bytes);
            if (s is null || s.F != 1) return null;
            if (s.D is { } data && s.T is { Length: > 0 } type) return new EpubV2PictureResult(new EpubV2Picture(Convert.FromBase64String(data), type, s.H));
            return s.E is { Length: > 0 } error ? EpubV2PictureResult.Failed(error) : null;
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return null;
        }
    }

    private static readonly Lazy<string> Engine = new(ProbeEngine);

    /// <summary>The TeX engine's version line (<c>pdfTeX 3.141592653-2.6-1.40.25 (TeX Live 2023/Debian)</c>), read once.</summary>
    public static string EngineVersion => Engine.Value;

    private static string ProbeEngine()
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo("pdflatex", "--version")
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            });
            if (p is null) return "unknown";
            var first = p.StandardOutput.ReadLine();
            if (!p.WaitForExit(5000)) { try { p.Kill(); } catch { /* gone */ } }
            return string.IsNullOrWhiteSpace(first) ? "unknown" : first.Trim();
        }
        catch (Exception)
        {
            return "unknown";
        }
    }
}
