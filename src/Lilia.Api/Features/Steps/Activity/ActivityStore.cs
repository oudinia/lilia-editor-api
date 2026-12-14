using System.Threading.Channels;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Features.Steps.Activity;

/// <summary>
/// The actions waiting to be written to <c>activity_events</c> (14 Dec 2026): each [Activity] line also lands here, in a
/// bounded channel. A full queue drops the action and counts it (a warning at most once a minute), so a slow or absent
/// database never slows a request; <see cref="ActivityWriter"/> empties it in batches.
/// </summary>
public sealed class ActivityQueue(TimeProvider clock, ILogger<ActivityQueue> logger) : IActivityObserver
{
    public const int Capacity = 10_000;
    private static readonly TimeSpan WarnEvery = TimeSpan.FromMinutes(1);

    private readonly Channel<ActivityEntry> _channel = Channel.CreateBounded<ActivityEntry>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,   // TryWrite then answers false, and the action is dropped here
        SingleReader = true,
        SingleWriter = false,
    });
    private long _dropped;
    private long _warnedAt = long.MinValue;

    public long Dropped => Interlocked.Read(ref _dropped);
    internal ChannelReader<ActivityEntry> Reader => _channel.Reader;

    public void Observe(ActivityEvent e)
    {
        try
        {
            var row = new ActivityEntry
            {
                At = e.At.UtcDateTime,
                UserId = Cut(e.UserId, 255),
                Source = Cut(e.Source, 8)!,
                Action = Cut(e.Action, 200)!,
                DocumentId = e.DocumentId,
                App = Cut(e.App, 40),
                Result = Cut(e.Result, 16),
                ElapsedMs = e.ElapsedMs,
            };
            if (_channel.Writer.TryWrite(row)) return;
            var n = Interlocked.Increment(ref _dropped);
            var now = clock.GetTimestamp();
            var last = Interlocked.Read(ref _warnedAt);
            if ((last == long.MinValue || clock.GetElapsedTime(last, now) >= WarnEvery)
                && Interlocked.CompareExchange(ref _warnedAt, now, last) == last)
                logger.LogWarning("[Activity] queue full: {Dropped} actions not stored since start (the log lines still have them)", n);
        }
        catch
        {
            // An activity row is never worth a failed request.
        }
    }

    private static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}

/// <summary>
/// Writes the queued actions (14 Dec 2026): every ~2 seconds, or sooner when 500 are waiting, one batch. A failed batch
/// is a warning and is dropped (the log lines still have it); nothing here ever reaches a request.
/// </summary>
public sealed class ActivityWriter(ActivityQueue queue, IServiceScopeFactory scopes, ILogger<ActivityWriter> logger) : BackgroundService
{
    public const int BatchSize = 500;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var reader = queue.Reader;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await reader.WaitToReadAsync(stoppingToken)) return;
                await DrainAsync(Interval, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
        }
    }

    /// <summary>
    /// One batch: what is waiting, then what arrives within <paramref name="window"/>, up to <see cref="BatchSize"/>, in one
    /// insert. Returns the rows written; 0 when the batch failed (logged, dropped).
    /// </summary>
    internal async Task<int> DrainAsync(TimeSpan window, CancellationToken ct)
    {
        var reader = queue.Reader;
        var batch = new List<ActivityEntry>(BatchSize);
        using (var timer = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            timer.CancelAfter(window);
            try
            {
                while (batch.Count < BatchSize)
                {
                    while (batch.Count < BatchSize && reader.TryRead(out var row)) batch.Add(row);
                    if (batch.Count >= BatchSize || !await reader.WaitToReadAsync(timer.Token)) break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { /* the window closed */ }
        }
        if (batch.Count == 0) return 0;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
            db.ActivityEvents.AddRange(batch);
            await db.SaveChangesAsync(ct);
            return batch.Count;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Activity] a batch of {Count} actions was not stored (the log lines still have them)", batch.Count);
            return 0;
        }
    }
}

/// <summary>
/// How long actions are kept (14 Dec 2026): <c>Activity:RetentionDays</c>, 90 by default, the same as the activity file.
/// Run once a day by <see cref="ActivityPurgeService"/>.
/// </summary>
public static class ActivityRetention
{
    public const string Setting = "Activity:RetentionDays";
    public const int DefaultDays = 90;

    public static int DaysFrom(IConfiguration config) => Math.Max(1, config.GetValue(Setting, DefaultDays));

    /// <summary>Deletes the rows older than <paramref name="days"/> days; returns how many.</summary>
    public static Task<int> RunAsync(LiliaDbContext db, DateTime nowUtc, int days, CancellationToken ct = default)
    {
        var cutoff = nowUtc.AddDays(-days);
        return db.ActivityEvents.Where(e => e.At < cutoff).ExecuteDeleteAsync(ct);
    }
}

/// <summary>Runs <see cref="ActivityRetention"/> once a day, the first time 15 minutes after start (as the steps' purge).</summary>
public sealed class ActivityPurgeService(IServiceScopeFactory scopes, IConfiguration config, TimeProvider clock, ILogger<ActivityPurgeService> logger)
    : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(FirstRun, stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var days = ActivityRetention.DaysFrom(config);
                var deleted = await ActivityRetention.RunAsync(scope.ServiceProvider.GetRequiredService<LiliaDbContext>(),
                    clock.GetUtcNow().UtcDateTime, days, stoppingToken);
                logger.LogInformation("[Activity] retention: {Deleted} actions older than {Days} days deleted", deleted, days);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Activity] retention run failed; it runs again tomorrow");
            }
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
