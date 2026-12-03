using System.Text.RegularExpressions;
using System.Threading.Channels;
using Lilia.Core.Entities;
using Lilia.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Lilia.Api.Services.Email;

/// <summary>
/// The record of every email sent (3 Dec 2026, the owner: "saving emails sent in db might help trace better"), as the
/// gateway reports it once the provider answered. <see cref="EmailLogQueue"/> takes it without waiting;
/// <see cref="EmailLogWriter"/> writes it to <c>email_log</c> in the background. See <see cref="EmailLogEntry"/> for
/// what a row holds and never holds.
/// </summary>
public interface IEmailLog
{
    /// <summary>Never throws and never waits: a full queue drops the record and counts it.</summary>
    void Record(EmailLogEntry entry);
}

/// <summary>Settings (<c>EmailLog:*</c>).</summary>
public sealed class EmailLogSettings
{
    /// <summary>
    /// How long rows are kept (default 180 days): long enough to trace a "I never got the email" or a receipt question
    /// months later, short enough not to keep a list of addresses for years. Below 7 is read as 7.
    /// </summary>
    public int RetentionDays { get; set; } = 180;
}

/// <summary>
/// What may be stored of an email (3 Dec 2026). The gateway hands over a subject built from the template with only
/// harmless values (<see cref="EmailTemplates.SubjectForLog"/>); this cleans every subject and error once more, so a
/// free-text subject or a provider's error can never put a link, a token or a code in the table.
/// </summary>
public static partial class EmailLogSafety
{
    public const int SubjectMax = 200;
    public const int ErrorMax = 300;

    [GeneratedRegex(@"(?i)\b(?:https?://|www\.)\S+")]
    private static partial Regex Links();

    // Anything that looks like a key, token or id: 20 or more letters, digits, - or _ in a row (re_…, a JWT's parts,
    // a magic-link token), and Bearer values.
    [GeneratedRegex(@"(?i)\bbearer\s+\S+|[A-Za-z0-9_\-]{20,}")]
    private static partial Regex Tokens();

    // A code: four or more digits in a row (a two-step code is six). Years would go too; a subject has none.
    [GeneratedRegex(@"\d{4,}")]
    private static partial Regex Codes();

    // Query strings and fragments that survive without their scheme (token=…, ?t=…).
    [GeneratedRegex(@"(?i)\b(?:token|t|code|key|secret|password|sig|signature)=\S+")]
    private static partial Regex Pairs();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static string Subject(string? subject) => Clean(subject, SubjectMax) ?? "";

    public static string? Error(string? error) => Clean(error, ErrorMax);

    private static string? Clean(string? s, int max)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = Links().Replace(s, "[link]");
        t = Pairs().Replace(t, "[hidden]");
        t = Tokens().Replace(t, "[hidden]");
        t = Codes().Replace(t, "[number]");
        t = Spaces().Replace(t, " ").Trim();
        return t.Length <= max ? t : t[..(max - 1)] + "…";
    }

    public static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}

/// <summary>
/// The records waiting to be written: a bounded channel, like the journey's steps (<c>UserStepQueue</c>). A full queue
/// drops the record and counts it, so a slow or absent database never touches an email.
/// </summary>
public sealed class EmailLogQueue(ILogger<EmailLogQueue> logger) : IEmailLog
{
    public const int Capacity = 2_000;

    private readonly Channel<EmailLogEntry> _channel = Channel.CreateBounded<EmailLogEntry>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,   // TryWrite then answers false, and the record is dropped here
        SingleReader = true,
        SingleWriter = false,
    });
    private long _dropped;

    public long Dropped => Interlocked.Read(ref _dropped);
    internal ChannelReader<EmailLogEntry> Reader => _channel.Reader;

    public void Record(EmailLogEntry entry)
    {
        try
        {
            if (!_channel.Writer.TryWrite(entry))
            {
                var n = Interlocked.Increment(ref _dropped);
                if (n == 1 || n % 100 == 0) logger.LogWarning("[EmailLog] queue full: {Dropped} records dropped since start", n);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[EmailLog] a record could not be queued");
        }
    }
}

/// <summary>
/// Writes the queued records every ~2 seconds, or sooner when 100 are waiting, in one batch: each address is matched to
/// its account first. A failed batch is logged as a warning and dropped; nothing here ever reaches an email.
/// </summary>
public sealed class EmailLogWriter(EmailLogQueue queue, IServiceScopeFactory scopes, ILogger<EmailLogWriter> logger) : BackgroundService
{
    public const int BatchSize = 100;
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var batch = new List<EmailLogEntry>(BatchSize);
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
                            while (batch.Count < BatchSize && reader.TryRead(out var e)) batch.Add(e);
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
                logger.LogWarning(ex, "[EmailLog] a batch of {Count} email records was not written", batch.Count);
            }
            finally
            {
                batch.Clear();
            }
        }
    }

    /// <summary>One batch: the account of each address that has none yet (by its email, case aside), then the rows.</summary>
    internal static async Task<int> WriteAsync(LiliaDbContext db, IReadOnlyList<EmailLogEntry> batch, CancellationToken ct)
    {
        if (batch.Count == 0) return 0;
        var addresses = batch.Where(e => e.UserId is null).Select(e => e.ToAddress.Trim().ToLowerInvariant()).Distinct().ToList();
        if (addresses.Count > 0)
        {
            var owners = await db.Users.AsNoTracking().Where(u => addresses.Contains(u.Email.ToLower()))
                .Select(u => new { u.Id, u.Email }).ToListAsync(ct);
            var byAddress = owners.GroupBy(o => o.Email.ToLowerInvariant()).ToDictionary(g => g.Key, g => g.OrderBy(o => o.Id, StringComparer.Ordinal).First().Id);
            foreach (var e in batch.Where(e => e.UserId is null))
                if (byAddress.TryGetValue(e.ToAddress.Trim().ToLowerInvariant(), out var id)) e.UserId = id;
        }
        db.EmailLog.AddRange(batch);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return batch.Count;
    }
}

/// <summary>Deletes rows older than <see cref="EmailLogSettings.RetentionDays"/>, once a day (like the steps' purge).</summary>
public static class EmailLogRetention
{
    public const int MinimumDays = 7;

    public static int Days(EmailLogSettings settings) => Math.Max(MinimumDays, settings.RetentionDays);

    public static Task<int> RunAsync(LiliaDbContext db, DateTime nowUtc, int days, CancellationToken ct = default)
    {
        var cutoff = nowUtc.AddDays(-Math.Max(MinimumDays, days));
        return db.EmailLog.Where(e => e.CreatedAt < cutoff).ExecuteDeleteAsync(ct);
    }
}

/// <summary>Runs <see cref="EmailLogRetention"/> once a day, the first time 15 minutes after start.</summary>
public sealed class EmailLogPurgeService(IServiceScopeFactory scopes, EmailLogSettings settings, TimeProvider clock, ILogger<EmailLogPurgeService> logger) : BackgroundService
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
                var db = scope.ServiceProvider.GetRequiredService<LiliaDbContext>();
                var days = EmailLogRetention.Days(settings);
                var n = await EmailLogRetention.RunAsync(db, clock.GetUtcNow().UtcDateTime, days, stoppingToken);
                logger.LogInformation("[EmailLog] retention: {Deleted} email records older than {Days} days deleted", n, days);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "[EmailLog] retention run failed; it runs again tomorrow");
            }
            try { await Task.Delay(Interval, stoppingToken); } catch (OperationCanceledException) { return; }
        }
    }
}
