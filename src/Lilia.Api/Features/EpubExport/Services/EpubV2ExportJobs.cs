using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;

namespace Lilia.Api.Features.EpubExport.Services;

/// <summary>What an EPUB export job ended with: the book on disk with its headers, or an answer to send instead (a JSON
/// body and its status: 422 check failed, 503 checker missing), or the exception it threw.</summary>
public sealed class EpubV2JobOutcome
{
    public string? Path { get; init; }
    public string FileName { get; init; } = "document.epub";
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();
    public int? Status { get; init; }
    public object? Body { get; init; }
    public ExceptionDispatchInfo? Error { get; init; }

    /// <summary>Removes the file if nobody took it.</summary>
    public void Discard()
    {
        if (Path is null) return;
        try { File.Delete(Path); } catch { /* a temp file */ }
    }
}

/// <summary>
/// EPUB exports that outlive their request (3 Dec 2026). A 1,800-block maths book with the check took about two minutes
/// and Cloudflare cut the request at 100 s (524). The same mechanism as the accessible PDF
/// (<c>ExportController.ExportPdf</c>, 10 Nov 2026): the export runs once per key (person, document version, EPUB version,
/// check) in a scope of its own, detached from the request; the request waits for it a while
/// (<c>EpubExport:WaitSeconds</c>, 60 by default), then answers 202 with <c>Retry-After</c>. The web asks the same URL again
/// (<c>fetchUntilReady</c>) and gets the book once it is ready. A finished book nobody fetches is deleted after
/// <see cref="KeepFor"/>.
/// </summary>
public sealed class EpubV2ExportJobs
{
    public static readonly TimeSpan KeepFor = TimeSpan.FromMinutes(10);
    public const int RetryAfterSeconds = 5;

    private readonly ConcurrentDictionary<string, Lazy<Task<EpubV2JobOutcome>>> _running = new(StringComparer.Ordinal);

    /// <summary>The job for <paramref name="key"/>: the one under way or finished, else <paramref name="start"/>'s, started now.</summary>
    public Task<EpubV2JobOutcome> GetOrStart(string key, Func<Task<EpubV2JobOutcome>> start)
    {
        var lazy = _running.GetOrAdd(key, k => new Lazy<Task<EpubV2JobOutcome>>(() =>
        {
            var task = Task.Run(async () =>
            {
                try { return await start(); }
                catch (Exception ex) { return new EpubV2JobOutcome { Error = ExceptionDispatchInfo.Capture(ex) }; }
            });
            // Kept for whoever comes back for it, then dropped (and its file deleted) if nobody did.
            _ = task.ContinueWith(async t =>
            {
                await Task.Delay(KeepFor);
                if (Take(key, t)) t.Result.Discard();
            }, TaskScheduler.Default);
            return task;
        }));
        return lazy.Value;
    }

    /// <summary>Takes a finished job out, for its one caller: true for exactly one caller per job.</summary>
    public bool Take(string key, Task<EpubV2JobOutcome> job)
    {
        if (!_running.TryGetValue(key, out var lazy) || !lazy.IsValueCreated || lazy.Value != job) return false;
        return _running.TryRemove(new KeyValuePair<string, Lazy<Task<EpubV2JobOutcome>>>(key, lazy));
    }

    public int Count => _running.Count;
}
