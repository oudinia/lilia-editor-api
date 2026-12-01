using System.Collections.Concurrent;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// The in-memory memory of the step capture (30 Nov 2026): whether a noisy step was already written in its window
/// (an edit once per person, document and session every 10 minutes; a document opened once per session), and the
/// sessions the server makes up for callers that send none. Keys hold ids only, in memory only. Bounded: old entries
/// are swept now and then, and everything is forgotten past <see cref="MaxEntries"/> (a step written twice is the
/// worst that follows).
/// </summary>
public sealed class StepCoalescer(TimeProvider clock)
{
    public const int MaxEntries = 200_000;
    private static readonly TimeSpan Forget = TimeSpan.FromHours(12);

    /// <summary>A session with no word from its caller for this long is over: the next request starts a new one.</summary>
    public static readonly TimeSpan SessionIdle = TimeSpan.FromMinutes(30);

    private readonly ConcurrentDictionary<string, long> _seen = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (string Id, long Last)> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _remembered = new(StringComparer.Ordinal);
    private int _calls;

    public int Count => _seen.Count;

    /// <summary>True, and remembered, when <paramref name="key"/> wasn't seen in the last <paramref name="window"/>.</summary>
    public bool Allow(string key, TimeSpan window)
    {
        Sweep();
        var now = clock.GetUtcNow().UtcTicks;
        var allowed = false;
        _seen.AddOrUpdate(key,
            _ => { allowed = true; return now; },
            (_, last) =>
            {
                if (now - last < window.Ticks) { allowed = false; return last; }
                allowed = true;
                return now;
            });
        return allowed;
    }

    /// <summary>
    /// A session for a caller that sends none (the connector runs stateless; an old web build): the same id while the
    /// caller keeps asking, a new one after <see cref="SessionIdle"/> of silence.
    /// </summary>
    public string SessionFor(string userId, string source)
    {
        Sweep();
        var now = clock.GetUtcNow().UtcTicks;
        var entry = _sessions.AddOrUpdate($"{source}|{userId}",
            _ => (NewId(), now),
            (_, e) => now - e.Last > SessionIdle.Ticks ? (NewId(), now) : (e.Id, now));
        return entry.Id;
    }

    private static string NewId() => "srv-" + Guid.NewGuid().ToString("N")[..16];

    /// <summary>
    /// A value first seen on one request and wanted on later ones (1 Dec 2026: a connector's <c>?ref=</c>, in case an app
    /// drops the query after the first call; a client's name from <c>initialize</c>): <paramref name="seen"/> is kept
    /// when given, else the kept one is returned (or null). Forgotten past <see cref="MaxEntries"/>.
    /// </summary>
    public string? Remember(string key, string? seen)
    {
        if (seen is not null)
        {
            if (_remembered.Count >= MaxEntries) _remembered.Clear();
            _remembered[key] = seen;
            return seen;
        }
        return _remembered.TryGetValue(key, out var kept) ? kept : null;
    }

    private void Sweep()
    {
        if (Interlocked.Increment(ref _calls) % 4096 != 0 && _seen.Count + _sessions.Count < MaxEntries) return;
        if (_seen.Count + _sessions.Count >= MaxEntries) { _seen.Clear(); _sessions.Clear(); return; }
        var before = clock.GetUtcNow().UtcTicks - Forget.Ticks;
        foreach (var (k, v) in _seen) if (v < before) _seen.TryRemove(k, out _);
        foreach (var (k, v) in _sessions) if (v.Last < before) _sessions.TryRemove(k, out _);
    }
}
