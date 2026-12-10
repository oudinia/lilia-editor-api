using System.Threading.Channels;
using Lilia.Api.Features.Steps.Contracts;
using Lilia.Core.Entities;

namespace Lilia.Api.Features.Steps.Services;

/// <summary>
/// The steps waiting to be written (30 Nov 2026): a bounded channel. A full queue drops the step and counts it, so a
/// slow database never slows a request; <see cref="UserStepWriter"/> empties it in batches.
/// </summary>
public sealed class UserStepQueue(StepSession sessions, TimeProvider clock, ILogger<UserStepQueue> logger,
    IHttpContextAccessor? http = null) : IUserSteps
{
    public const int Capacity = 10_000;

    internal sealed record QueuedStep(UserStep Step, bool OnlyIfFirst);

    private readonly Channel<QueuedStep> _channel = Channel.CreateBounded<QueuedStep>(new BoundedChannelOptions(Capacity)
    {
        FullMode = BoundedChannelFullMode.Wait,   // TryWrite then answers false, and the step is dropped here
        SingleReader = true,
        SingleWriter = false,
    });
    private long _dropped;

    public long Dropped => Interlocked.Read(ref _dropped);
    internal ChannelReader<QueuedStep> Reader => _channel.Reader;

    public void Record(StepEntry entry)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(entry.UserId) || string.IsNullOrWhiteSpace(entry.Kind)) return;
            var source = entry.Source;
            var session = entry.SessionId;
            if (source is null || session is null)
            {
                var info = http?.HttpContext is { } ctx ? sessions.Resolve(ctx, this) : null;
                if (info is not null && info.UserId == entry.UserId)
                {
                    source ??= info.Source;
                    session ??= info.SessionId;
                }
            }
            var step = new UserStep
            {
                UserId = Cut(entry.UserId, 255)!,
                At = clock.GetUtcNow().UtcDateTime,
                Kind = Cut(entry.Kind, 40)!,
                Source = source ?? StepSources.Server,
                Route = Cut(entry.Route, 200),
                Status = entry.Status,
                DurationMs = entry.DurationMs,
                SessionId = Cut(session, 64),
                Detail = Cut(entry.Detail, 200),
                DocumentId = entry.DocumentId,
            };
            if (!_channel.Writer.TryWrite(new QueuedStep(step, entry.OnlyIfFirst)))
            {
                var n = Interlocked.Increment(ref _dropped);
                if (n == 1 || n % 1000 == 0) logger.LogWarning("[Steps] queue full: {Dropped} steps dropped since start", n);
            }
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[Steps] a step could not be queued");
        }
    }

    private static string? Cut(string? s, int max) => s is null ? null : s.Length <= max ? s : s[..max];
}
