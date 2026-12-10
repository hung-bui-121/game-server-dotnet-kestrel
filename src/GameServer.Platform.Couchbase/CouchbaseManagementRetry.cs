using System.Diagnostics;
using System.Net;
using Couchbase;
using Couchbase.Core.Exceptions;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Couchbase;

/// <summary>
/// Retry of the provisioner's cluster-manager calls (scope listing, scope and collection creation). The cluster manager answers
/// 503 "Service is temporarily unavailable" while it is busy with other manifest changes, for creates and reads alike: measured
/// on EE 7.6.12 under full-suite load (2026-10-30), <c>CreateCollectionAsync</c> with several scopes provisioned at once, and
/// <c>GetAllScopesAsync</c> after 6.5 s. Only that answer is retried; every other error propagates at once.
/// The provisioner's catalog read (a query, not a cluster-manager call) has its own rule: <see cref="RunReadAsync"/>.
/// </summary>
internal static class CouchbaseManagementRetry
{
    /// <summary>Attempts of one call (also of an index statement); with <see cref="Backoff"/> about 22 s of waiting in total.</summary>
    public const int Attempts = 8;

    public static readonly TimeSpan InitialBackoff = TimeSpan.FromMilliseconds(500);

    public static readonly TimeSpan MaxBackoff = TimeSpan.FromSeconds(5);

    /// <summary>Shortest timeout of one attempt of <see cref="RunReadAsync"/>, also when less of its budget is left.</summary>
    public static readonly TimeSpan MinReadAttemptTimeout = TimeSpan.FromSeconds(1);

    /// <summary>Wait before attempt <paramref name="attempt"/> + 1: doubles from <paramref name="initial"/>, capped at <see cref="MaxBackoff"/>.</summary>
    public static TimeSpan Backoff(int attempt, TimeSpan initial)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(attempt, 1);
        var doublings = Math.Min(attempt - 1, 30);
        var delay = initial * Math.Pow(2, doublings);
        return delay < MaxBackoff ? delay : MaxBackoff;
    }

    public static bool IsServiceUnavailable(Exception exception) =>
        exception is CouchbaseException { Context: ManagementErrorContext { HttpStatus: HttpStatusCode.ServiceUnavailable } };

    /// <summary>
    /// Runs <paramref name="call"/>, retrying a 503 of the cluster manager up to <see cref="Attempts"/> times. The last 503 and any
    /// other exception propagate unchanged. <paramref name="initialBackoff"/> defaults to <see cref="InitialBackoff"/> (tests shorten it).
    /// </summary>
    public static async Task<T> RunAsync<T>(Func<Task<T>> call, ILogger logger, CancellationToken cancellationToken, TimeSpan? initialBackoff = null)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(logger);
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await call();
            }
            catch (CouchbaseException ex) when (attempt < Attempts && IsServiceUnavailable(ex))
            {
                var delay = Backoff(attempt, initialBackoff ?? InitialBackoff);
                logger.LogWarning(
                    "Cluster manager temporarily unavailable (HTTP 503, attempt {Attempt} of {Attempts}); retrying in {DelayMs} ms.",
                    attempt,
                    Attempts,
                    (long)delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Runs the read-only query <paramref name="read"/> (the provisioner's read of <c>system:indexes</c>), retrying a failure that
    /// passes on its own (<see cref="CouchbaseErrors.IsTransientRead"/>: a timeout, a temporary failure, a request the SDK gave up)
    /// up to <see cref="Attempts"/> times. Observed with many scopes provisioned at once on a one-node cluster: the catalog read timed
    /// out while the query and index services were busy, and the run failed although nothing was wrong.
    /// <para>
    /// The whole call stays within <paramref name="budget"/>: <paramref name="read"/> receives the timeout of its attempt
    /// (<paramref name="attemptTimeout"/>, less when less of the budget is left, never under <see cref="MinReadAttemptTimeout"/>), and no
    /// retry starts when its backoff would end after the budget. The last failure, any other exception (authentication, syntax) and
    /// a failure after <paramref name="cancellationToken"/> was cancelled propagate unchanged.
    /// </para>
    /// </summary>
    public static async Task<T> RunReadAsync<T>(
        Func<TimeSpan, Task<T>> read,
        TimeSpan budget,
        TimeSpan attemptTimeout,
        ILogger logger,
        CancellationToken cancellationToken,
        TimeSpan? initialBackoff = null)
    {
        ArgumentNullException.ThrowIfNull(read);
        ArgumentNullException.ThrowIfNull(logger);
        var watch = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await read(ReadAttemptTimeout(budget - watch.Elapsed, attemptTimeout));
            }
            catch (Exception ex) when (attempt < Attempts && CouchbaseErrors.IsTransientRead(ex, cancellationToken))
            {
                var delay = Backoff(attempt, initialBackoff ?? InitialBackoff);
                if (watch.Elapsed + delay >= budget)
                {
                    throw;
                }

                logger.LogWarning(
                    ex,
                    "Catalog read failed ({Failure}, attempt {Attempt} of {Attempts}); retrying in {DelayMs} ms.",
                    ex.GetType().Name,
                    attempt,
                    Attempts,
                    (long)delay.TotalMilliseconds);
                await Task.Delay(delay, cancellationToken);
            }
        }
    }

    /// <summary>
    /// Timeout of one attempt of <see cref="RunReadAsync"/>: <paramref name="attemptTimeout"/>, or what is left of the budget when
    /// that is less. Never under <see cref="MinReadAttemptTimeout"/>: a caller that polls may start a read with its budget just used up,
    /// and a zero timeout would fail that read before the server saw it.
    /// </summary>
    public static TimeSpan ReadAttemptTimeout(TimeSpan remaining, TimeSpan attemptTimeout)
    {
        var timeout = remaining < attemptTimeout ? remaining : attemptTimeout;
        return timeout > MinReadAttemptTimeout ? timeout : MinReadAttemptTimeout;
    }
}
