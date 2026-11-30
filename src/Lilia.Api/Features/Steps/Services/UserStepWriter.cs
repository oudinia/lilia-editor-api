using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// Writes the queued steps (30 Nov 2026): every ~2 seconds, or sooner when 500 are waiting, in one batch. A failed
/// batch is logged as a warning and dropped; nothing here ever reaches a request.
/// </summary>
public sealed class UserStepWriter(UserStepQueue queue, IServiceScopeFactory scopes, ILogger<UserStepWriter> logger) : BackgroundService
{
    public const int BatchSize = 500;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<UserStepQueue.QueuedStep>(BatchSize);
        var reader = queue.Reader;
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (!await reader.WaitToReadAsync(stoppingToken)) return;
                using (var window = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
                {
                    window.CancelAfter(Interval);
                    try
                    {
                        while (batch.Count < BatchSize)
                        {
                            while (batch.Count < BatchSize && reader.TryRead(out var q)) batch.Add(q);
                            if (batch.Count >= BatchSize || !await reader.WaitToReadAsync(window.Token)) break;
                        }
                    }
                    catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { /* the window closed */ }
                }
                await using var scope = scopes.CreateAsyncScope();
                await WriteAsync(scope.ServiceProvider.GetRequiredService<LiliaDbContext>(), batch, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Steps] a batch of {Count} steps was not written", batch.Count);
            }
            finally
            {
                batch.Clear();
            }
        }
    }

    /// <summary>One batch: the steps, less a "first only" step the person already has.</summary>
    internal static async Task<int> WriteAsync(LiliaDbContext db, IReadOnlyList<UserStepQueue.QueuedStep> batch, CancellationToken ct)
    {
        if (batch.Count == 0) return 0;
        var written = 0;
        foreach (var q in batch)
        {
            if (q.OnlyIfFirst)
            {
                var s = q.Step;
                if (await db.UserSteps.AnyAsync(x => x.UserId == s.UserId && x.Kind == s.Kind && x.Detail == s.Detail, ct)) continue;
            }
            db.UserSteps.Add(q.Step);
            written++;
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return written;
    }
}
