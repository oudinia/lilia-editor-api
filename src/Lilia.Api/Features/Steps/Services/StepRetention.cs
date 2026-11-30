using Lilia.Api.Features.Steps.Contracts;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// How long steps are kept (30 Nov 2026), run once a day by <see cref="UserStepPurgeService"/>:
/// <list type="number">
/// <item>roll the raw steps up into <c>user_step_days</c> (person, day, kind: count, errors, total time), for every
/// whole day still complete in the raw table;</item>
/// <item>delete raw steps older than 30 days, but errors and the one-off milestones (<see cref="StepKinds.Milestones"/>),
/// which stay 90; and summaries older than 90 days;</item>
/// <item>check the table's size: over 500 MB is an error in the log, which the on-call watch reads.</item>
/// </list>
/// Days are whole UTC days, so a day is either all in the raw table or rolled up and gone.
/// </summary>
public static class StepRetention
{
    public const int RawDays = 30;
    public const int KeptDays = 90;
    public const long AlertBytes = 500L * 1024 * 1024;

    public sealed record RetentionRun(int RolledUp, int RawDeleted, int KeptDeleted, int DaysDeleted, long TableBytes);

    public static async Task<RetentionRun> RunAsync(LiliaDbContext db, DateTime nowUtc, CancellationToken ct = default)
    {
        var today = DateTime.SpecifyKind(nowUtc.Date, DateTimeKind.Utc);
        var rawCutoff = today.AddDays(-RawDays);
        var keptCutoff = today.AddDays(-KeptDays);
        var keptDay = DateOnly.FromDateTime(keptCutoff);
        var long90 = new List<string>(StepKinds.Milestones) { StepKinds.Error }.ToArray();

        // 1. Roll up: from the oldest day that still has its ordinary steps (a day older than that holds only errors
        // and milestones, and was rolled up while it was whole) to yesterday. Re-run, it writes the same numbers.
        var rolled = await db.Database.ExecuteSqlRawAsync("""
            WITH lo AS (
                SELECT date_trunc('day', min(at) AT TIME ZONE 'UTC') AS d FROM user_steps WHERE NOT (kind = ANY({0}))
            )
            INSERT INTO user_step_days (user_id, day, kind, count, errors, total_ms)
            SELECT s.user_id, (s.at AT TIME ZONE 'UTC')::date, s.kind, count(*)::int,
                   (count(*) FILTER (WHERE s.kind = 'error' OR s.status >= 400))::int, coalesce(sum(s.duration_ms), 0)::bigint
            FROM user_steps s, lo
            WHERE lo.d IS NOT NULL AND s.at >= (lo.d AT TIME ZONE 'UTC') AND s.at < {1}
            GROUP BY 1, 2, 3
            ON CONFLICT (user_id, day, kind) DO UPDATE
                SET count = EXCLUDED.count, errors = EXCLUDED.errors, total_ms = EXCLUDED.total_ms
            """, [long90, today], ct);

        // 2. Delete.
        var raw = await db.UserSteps.Where(s => s.At < rawCutoff && !long90.Contains(s.Kind)).ExecuteDeleteAsync(ct);
        var kept = await db.UserSteps.Where(s => s.At < keptCutoff).ExecuteDeleteAsync(ct);
        var days = await db.UserStepDays.Where(d => d.Day < keptDay).ExecuteDeleteAsync(ct);

        // 3. Size.
        var bytes = await db.Database.SqlQueryRaw<long>("SELECT pg_total_relation_size('user_steps') AS \"Value\"").SingleAsync(ct);
        return new RetentionRun(rolled, raw, kept, days, bytes);
    }
}

/// <summary>Runs <see cref="StepRetention"/> once a day, the first time 10 minutes after start.</summary>
public sealed class UserStepPurgeService(IServiceScopeFactory scopes, TimeProvider clock, ILogger<UserStepPurgeService> logger) : BackgroundService
{
    private static readonly TimeSpan FirstRun = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan Interval = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try { await Task.Delay(FirstRun, stoppingToken); } catch (OperationCanceledException) { return; }
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
                var r = await StepRetention.RunAsync(db, clock.GetUtcNow().UtcDateTime, stoppingToken);
                logger.LogInformation("[Steps] retention: {Rolled} day rows rolled up, {Raw} steps and {Kept} errors or milestones deleted, {Days} day rows deleted; user_steps is {Mb} MB",
                    r.RolledUp, r.RawDeleted, r.KeptDeleted, r.DaysDeleted, r.TableBytes / (1024 * 1024));
                if (r.TableBytes > StepRetention.AlertBytes)
                    logger.LogError("[Steps] user_steps is over 500 MB ({Mb} MB)", r.TableBytes / (1024 * 1024));
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[Steps] retention run failed; it runs again tomorrow");
            }
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
