using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Platform.Commands;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using GameServer.Time;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Outbox;

/// <summary>
/// Background sweeper (OPS-05): every 30 s relays receipts still marked <c>outboxPending</c>
/// after the inline relay window. Safe on many instances because consumers are idempotent.
/// A run drains a backlog batch by batch within <c>GameServer:Outbox:SweepBudgetSeconds</c>, and a receipt it cannot read is
/// retried with backoff and dead-lettered like a failed relay, so it never keeps the receipts behind it from being relayed.
/// </summary>
/// <param name="time">Measures the budget of a run (real elapsed time; <see cref="IClock"/> is the business clock). Null = the system's.</param>
public sealed class OutboxSweeper(
    ITransactionalDocumentStore store,
    IOutboxRelay relay,
    IClock clock,
    GameServerOptions options,
    PlatformMetrics metrics,
    ILogger<OutboxSweeper> logger,
    TimeProvider? time = null) : BackgroundService
{
    /// <summary>Most keys <see cref="_unrecorded"/> holds; past it an unreadable receipt is met (and logged) again by every sweep.</summary>
    internal const int MaxUnrecordedReceipts = 1024;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// Unreadable receipts whose failure could not be recorded in the store, so the pending query keeps returning them: this
    /// instance skips them and asks for that many more rows, which keeps them from filling every batch.
    /// </summary>
    private readonly ConcurrentDictionary<DocumentKey, bool> _unrecorded = new();

    /// <summary>
    /// Runs one sweep; returns the number of receipts fully relayed. Fetches a further batch only while the last one came back
    /// full, relayed at least one receipt (a store or consumer outage must not spin), and the budget is not spent.
    /// </summary>
    public async Task<int> SweepOnceAsync(CancellationToken cancellationToken)
    {
        var started = _time.GetTimestamp();
        var budget = TimeSpan.FromSeconds(options.Outbox.SweepBudgetSeconds);
        var relayed = 0;
        while (true)
        {
            var now = clock.UtcNow;
            var cutoff = now - TimeSpan.FromSeconds(options.Outbox.MinAgeSeconds);
            var limit = options.Outbox.BatchSize + _unrecorded.Count;
            var pending = await store.QueryPendingOutboxAsync(cutoff, now, limit, cancellationToken);
            var relayedOfBatch = 0;
            foreach (var document in pending)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return relayed + relayedOfBatch;
                }

                if (!TryRead(document, out var receipt, out var failure) && _unrecorded.ContainsKey(document.Key))
                {
                    // Met before, and its failure could not be recorded: skipped without a second line or count.
                    continue;
                }

                if (receipt is not null)
                {
                    if (!_unrecorded.IsEmpty)
                    {
                        // A remembered receipt that reads again was repaired: it is relayed like any other.
                        _unrecorded.TryRemove(document.Key, out _);
                    }

                    metrics.OutboxPendingAge(now - receipt.CommittedAt);
                    if (await relay.TryRelayAsync(document.Key, receipt, cancellationToken))
                    {
                        relayedOfBatch++;
                    }
                }
                else
                {
                    await RecordUnreadableAsync(document, failure!, cancellationToken);
                }
            }

            relayed += relayedOfBatch;
            if (pending.Count < limit)
            {
                // The store returned every due receipt: a remembered key that is not among them is gone, finished or dead-lettered.
                Forget(pending);
                return relayed;
            }

            if (relayedOfBatch == 0 || _time.GetElapsedTime(started) >= budget || cancellationToken.IsCancellationRequested)
            {
                return relayed;
            }
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Outbox.SweeperEnabled)
        {
            return;
        }

        var interval = TimeSpan.FromSeconds(options.Outbox.SweepIntervalSeconds);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                // ±20 % jitter so instances do not sweep the same batch in lockstep.
                await Task.Delay(interval * (0.8 + (0.4 * Random.Shared.NextDouble())), stoppingToken);
                await SweepOnceAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Outbox sweep failed.");
            }
        }
    }

    /// <summary>The receipt of a pending document with a commit time that parses; false with the exception when either fails.</summary>
    private static bool TryRead(StoredDocument document, out ReceiptDocument? receipt, out Exception? failure)
    {
        try
        {
            receipt = ReceiptDocument.FromStored(document);
            _ = receipt.CommittedAt;
            failure = null;
            return true;
        }
        catch (Exception ex)
        {
            receipt = null;
            failure = ex;
            return false;
        }
    }

    /// <summary>
    /// A pending receipt that cannot be read gets the bookkeeping of a failed relay (attempts, next attempt time, dead letter at
    /// <c>MaxRelayAttempts</c>), from the two fields of the raw document it needs: the pending query then leaves it out until it
    /// is due again, and for good once it is dead-lettered. When that cannot be recorded, this instance remembers the key.
    /// The log lines carry the key and the exception type only, never the document or the exception message (it may quote the body).
    /// </summary>
    private async Task RecordUnreadableAsync(StoredDocument document, Exception failure, CancellationToken cancellationToken)
    {
        metrics.OutboxUnreadableReceipt();
        var key = document.Key;
        var reason = failure.GetType().Name;
        if (!TryReadCommittedAt(document.Content, out var committedAt))
        {
            Remember(key, reason, "it has no commit time that parses, which the store needs to record the failure");
            return;
        }

        var attempts = Math.Min(ReadAttempts(document.Content), options.Outbox.MaxRelayAttempts) + 1;
        var deadLetter = attempts >= options.Outbox.MaxRelayAttempts;
        ReceiptMarkOutcome outcome;
        try
        {
            outcome = await store.MarkOutboxFailedAsync(
                key, committedAt, attempts, clock.UtcNow + options.Outbox.RetryDelay(attempts), deadLetter, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            Remember(key, reason, $"recording the failure threw {ex.GetType().Name}");
            return;
        }

        switch (outcome)
        {
            case ReceiptMarkOutcome.Applied when deadLetter:
                metrics.OutboxDeadLettered();
                logger.LogError(
                    "Pending receipt {ReceiptKey} cannot be read ({Reason}); dead-lettered after {Attempts} attempts. Fix: repair or remove the document.",
                    key,
                    reason,
                    attempts);
                break;
            case ReceiptMarkOutcome.Applied:
                logger.LogError(
                    "Pending receipt {ReceiptKey} cannot be read ({Reason}); attempt {Attempts} of {MaxAttempts}, the sweeper retries it with backoff.",
                    key,
                    reason,
                    attempts,
                    options.Outbox.MaxRelayAttempts);
                break;
            case ReceiptMarkOutcome.Missing:
                logger.LogDebug("Unreadable pending receipt {ReceiptKey} was gone before its failure was recorded.", key);
                break;
            default:
                Remember(key, reason, $"recording the failure answered {outcome}");
                break;
        }
    }

    /// <summary>One Error line when the key is first remembered; later sweeps skip it silently.</summary>
    private void Remember(DocumentKey key, string reason, string why)
    {
        if (_unrecorded.Count < MaxUnrecordedReceipts)
        {
            if (_unrecorded.TryAdd(key, true))
            {
                logger.LogError(
                    "Pending receipt {ReceiptKey} cannot be read ({Reason}) and {Why}; this instance skips it from now on. " +
                    "Fix: repair or remove the document.",
                    key,
                    reason,
                    why);
            }

            return;
        }

        // Full: nothing more is remembered, so the next sweep meets this receipt again and writes this line again.
        logger.LogError(
            "Pending receipt {ReceiptKey} cannot be read ({Reason}) and {Why}; {Limit} such receipts are already skipped by this instance. " +
            "Fix: repair or remove the documents.",
            key,
            reason,
            why,
            MaxUnrecordedReceipts);
    }

    private void Forget(IReadOnlyList<StoredDocument> everyDueReceipt)
    {
        if (_unrecorded.IsEmpty)
        {
            return;
        }

        var due = everyDueReceipt.Select(d => d.Key).ToHashSet();
        foreach (var key in _unrecorded.Keys)
        {
            if (!due.Contains(key))
            {
                _unrecorded.TryRemove(key, out _);
            }
        }
    }

    /// <summary>The commit time as the stores compare it (<see cref="ReceiptDocument.IsCommittedAt"/>).</summary>
    private static bool TryReadCommittedAt(JsonObject content, out DateTimeOffset committedAt)
    {
        committedAt = default;
        return content["committedAtUtc"] is JsonValue value
               && value.GetValueKind() == JsonValueKind.String
               && DateTimeOffset.TryParse(
                   value.GetValue<string>(),
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                   out committedAt);
    }

    /// <summary>The stored attempt count, 0 when it is missing or no whole number (the receipt is unreadable, so nothing is assumed).</summary>
    private static int ReadAttempts(JsonObject content) =>
        content["outboxAttempts"] is JsonValue value
        && value.GetValueKind() == JsonValueKind.Number
        && int.TryParse(value.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out var attempts)
            ? attempts
            : 0;
}
