using System.Threading.RateLimiting;
using GameServer.Errors;

namespace GameServer.Platform.Queries;

/// <summary>
/// Bounds the queries of one player inside an instance (slice 020, FR-030): <c>GameServer:Queries:PerPlayerConcurrency</c> at once,
/// <c>PerPlayerQueueLimit</c> waiting, the next one <c>RATE_LIMITED</c>. Separate from the command limiter, so queued commands never
/// block a query (FR-031).
/// </summary>
public sealed class PerPlayerQueryLimiter : IDisposable
{
    /// <summary>Retry hint of a full queue; the same as the command limiter's.</summary>
    internal const int RetryAfterMs = 500;

    private readonly PartitionedRateLimiter<string> _limiter;

    public PerPlayerQueryLimiter(GameServerOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var concurrency = options.Queries.PerPlayerConcurrency;
        var queue = options.Queries.PerPlayerQueueLimit;
        _limiter = PartitionedRateLimiter.Create<string, string>(playerId =>
            RateLimitPartition.GetConcurrencyLimiter(playerId, _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = concurrency,
                QueueLimit = queue,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            }));
    }

    public async ValueTask<RateLimitLease> AcquireAsync(string playerId, CancellationToken cancellationToken)
    {
        var lease = await _limiter.AcquireAsync(playerId, 1, cancellationToken);
        if (!lease.IsAcquired)
        {
            lease.Dispose();
            throw new GameServerException(CoreErrorCodes.RateLimited, $"Per-player query queue full for {playerId}.") { RetryAfterMs = RetryAfterMs };
        }

        return lease;
    }

    public void Dispose() => _limiter.Dispose();
}
