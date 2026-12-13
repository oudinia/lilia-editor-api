using System.Threading.RateLimiting;
using Microsoft.AspNetCore.SignalR;

namespace Lilia.Api.Hubs;

/// <summary>
/// Per-person limits on the hubs (13 Dec 2026, the Typst beta audit B4). <c>/hubs</c> is outside the HTTP rate limiter
/// (one connection carries many calls), so nothing bounded how fast a person could send Typst edits (each one a
/// Postgres update and a compile request) or open documents (each a join, and on <c>/hubs/typst</c> a warm compiler).
/// <list type="bullet">
/// <item>Typst edits (<c>EditTypstBlock</c>): a token bucket, <c>RateLimit:TypstEditsPerSecond</c> (20) a second with
/// bursts up to <c>RateLimit:TypstEditBurst</c> (40). Typing sends one edit per pause, far below it.</item>
/// <item>Joins (<c>JoinTypstDocument</c>, <c>JoinDocument</c>): <c>RateLimit:HubJoinsPerMinute</c> (30) in any minute.</item>
/// </list>
/// Counted per signed-in person across all their connections and tabs. Over the limit the call is refused with a
/// <see cref="HubException"/> whose message the browser shows as is; nothing is written. <c>RateLimit:Enabled=false</c>
/// turns it off, as it does the HTTP limiter.
/// </summary>
public sealed class HubRateFilter : IHubFilter, IDisposable
{
    public const string TooManyEdits = "Too many edits at once. Wait a moment, then type again.";
    public const string TooManyJoins = "Too many documents opened in a minute. Wait a moment, then try again.";

    public static readonly IReadOnlySet<string> EditMethods = new HashSet<string>(StringComparer.Ordinal) { "EditTypstBlock" };
    public static readonly IReadOnlySet<string> JoinMethods = new HashSet<string>(StringComparer.Ordinal) { "JoinTypstDocument", "JoinDocument" };

    private readonly bool _enabled;
    private readonly PartitionedRateLimiter<string> _edits;
    private readonly PartitionedRateLimiter<string> _joins;
    private readonly ILogger<HubRateFilter> _logger;

    public HubRateFilter(IConfiguration config, ILogger<HubRateFilter> logger)
    {
        _logger = logger;
        _enabled = config.GetValue("RateLimit:Enabled", true);
        var perSecond = Math.Max(1, config.GetValue("RateLimit:TypstEditsPerSecond", 20));
        var burst = Math.Max(perSecond, config.GetValue("RateLimit:TypstEditBurst", 40));
        var joinsPerMinute = Math.Max(1, config.GetValue("RateLimit:HubJoinsPerMinute", 30));
        _edits = PartitionedRateLimiter.Create<string, string>(user => RateLimitPartition.GetTokenBucketLimiter(user, _ =>
            new TokenBucketRateLimiterOptions
            {
                TokenLimit = burst,
                TokensPerPeriod = perSecond,
                ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                AutoReplenishment = true,
                QueueLimit = 0,
            }));
        _joins = PartitionedRateLimiter.Create<string, string>(user => RateLimitPartition.GetSlidingWindowLimiter(user, _ =>
            new SlidingWindowRateLimiterOptions
            {
                PermitLimit = joinsPerMinute,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                AutoReplenishment = true,
                QueueLimit = 0,
            }));
    }

    public async ValueTask<object?> InvokeMethodAsync(HubInvocationContext invocationContext, Func<HubInvocationContext, ValueTask<object?>> next)
    {
        if (_enabled)
        {
            var name = invocationContext.HubMethodName;
            var (limiter, refusal) = EditMethods.Contains(name) ? (_edits, TooManyEdits)
                : JoinMethods.Contains(name) ? (_joins, TooManyJoins)
                : (null, null);
            if (limiter is not null)
            {
                var who = Who(invocationContext.Context);
                using var lease = limiter.AttemptAcquire(who);
                if (!lease.IsAcquired)
                {
                    _logger.LogWarning("[HubRate] {Method} refused for {User}: over the limit", name, who);
                    throw new HubException(refusal);
                }
            }
        }
        return await next(invocationContext);
    }

    /// <summary>The signed-in person (their token's <c>sub</c>); the connection when there is none.</summary>
    internal static string Who(HubCallerContext context) =>
        context.User?.FindFirst("sub")?.Value
        ?? context.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value
        ?? $"connection:{context.ConnectionId}";

    public void Dispose()
    {
        _edits.Dispose();
        _joins.Dispose();
    }
}

public static class HubRateFilterRegistration
{
    /// <summary>One <see cref="HubRateFilter"/> (it holds the counts), on every hub.</summary>
    public static IServiceCollection AddHubRateFilter(this IServiceCollection services)
    {
        services.AddSingleton<HubRateFilter>();
        services.Configure<HubOptions>(o => o.AddFilter<HubRateFilter>());
        return services;
    }
}
