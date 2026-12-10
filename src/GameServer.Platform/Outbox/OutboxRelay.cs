using System.Text.Json.Nodes;
using GameServer.Platform.Commands;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Time;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Outbox;

/// <summary>Default consumer: inserts <c>&lt;kind&gt;::&lt;entryId&gt;</c> into a collection if absent.</summary>
public sealed class ProjectionOutboxConsumer(string kind, string collection, ITransactionalDocumentStore store, GameServerOptions options)
    : IOutboxConsumer
{
    public string Kind { get; } = kind;

    public string Collection { get; } = collection;

    public Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        var document = new JsonObject
        {
            ["entryId"] = delivery.Entry.EntryId,
            ["kind"] = delivery.Entry.Kind,
            ["gameId"] = options.GameId,
            ["environmentId"] = options.EnvironmentId,
            ["receiptId"] = delivery.ReceiptId,
            ["playerId"] = delivery.PlayerId,
            ["actorId"] = delivery.ActorId,
            ["operation"] = delivery.Operation,
            ["committedAtUtc"] = delivery.CommittedAtUtc,
            ["payload"] = delivery.Entry.Payload?.DeepClone(),
        };
        return store.InsertIfAbsentAsync(new DocumentKey(Collection, $"{Kind}::{delivery.Entry.EntryId}"), document, cancellationToken);
    }
}

/// <summary>
/// Relays the outbox of a committed receipt (JOB-02) and finishes the receipt (slice 019 FR-003): with every entry delivered it
/// drops the outbox and sets the receipt expiry. Best effort: failures leave the receipt pending for the sweeper.
/// </summary>
public interface IOutboxRelay
{
    /// <summary>Returns true when every entry was delivered (none is fine) and the receipt was marked relayed.</summary>
    Task<bool> TryRelayAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken);

    /// <summary>
    /// <see cref="TryRelayAsync"/> for a receipt without outbox entries, from the two facts finishing it needs (the finish queue
    /// keeps these instead of the whole receipt): marks the receipt committed at <paramref name="committedAt"/> relayed and sets
    /// its expiry. Returns true when it was marked, or superseded by a later commit.
    /// </summary>
    Task<bool> TryFinishAsync(DocumentKey receiptKey, string receiptId, DateTimeOffset committedAt, CancellationToken cancellationToken);

    /// <summary>
    /// Finishes an already relayed receipt again without delivering anything: a transactional rewrite (the account purge's
    /// anonymization) drops the document expiry, and a <c>v0.7.0</c> receipt still holds its delivered outbox. Best effort:
    /// returns false and logs when the store refused.
    /// </summary>
    Task<bool> TryRefinishAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken);

    /// <summary>
    /// Clears any expiry of a just committed receipt that replaced an older, finished receipt under the same key (a resend after
    /// the replay window): the transactional replace may keep the old document expiry, and the new receipt must stay until its
    /// relay finishes it (slice 019 review r1 M2). Best effort: logs when the store refused.
    /// </summary>
    Task KeepPendingAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken);
}

public sealed class OutboxRelay : IOutboxRelay
{
    /// <summary>Smallest expiry the stores are given (Couchbase counts expiry in whole seconds; 0 would mean "never").</summary>
    private static readonly TimeSpan MinimumExpiry = TimeSpan.FromSeconds(1);

    private readonly Dictionary<string, IOutboxConsumer> _consumers = new(StringComparer.Ordinal);
    private readonly ITransactionalDocumentStore _store;
    private readonly IClock _clock;
    private readonly OutboxSettings _settings;
    private readonly TimeSpan _retention;
    private readonly PlatformMetrics _metrics;
    private readonly ILogger<OutboxRelay> _logger;

    public OutboxRelay(
        IEnumerable<IOutboxConsumer> consumers,
        ModuleRegistry registry,
        ITransactionalDocumentStore store,
        IClock clock,
        GameServerOptions options,
        PlatformMetrics metrics,
        ILogger<OutboxRelay> logger)
    {
        _store = store;
        _clock = clock;
        _settings = options.Outbox;
        _retention = TimeSpan.FromHours(options.Commands.EffectiveReceiptRetentionHours);
        _metrics = metrics;
        _logger = logger;
        foreach (var projection in registry.OutboxProjections)
        {
            _consumers[projection.Kind] = new ProjectionOutboxConsumer(projection.Kind, projection.Collection, store, options);
        }

        foreach (var consumer in consumers)
        {
            if (!_consumers.TryAdd(consumer.Kind, consumer))
            {
                throw new GameServerStartupException(
                    $"[outbox] two consumers handle kind '{consumer.Kind}'. Fix: keep one projection or IOutboxConsumer per kind.");
            }
        }
    }

    public IReadOnlyCollection<string> Kinds => _consumers.Keys;

    public async Task<bool> TryRelayAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken)
    {
        // Every entry is handed to its consumer before any is awaited (gate G9): the analytics entries of one receipt reach the
        // dispatcher together and normally share one batch (the dispatcher may wake between two enqueues), with one disk flush per event file the receipt touches (buy/end: one; purchase:
        // ledger + payment = two), all within one DeliveryTimeoutMs instead of one per entry. Consumers get no order within a
        // receipt (a retry repeats delivered entries anyway); each is already called concurrently for different receipts.
        var deliveries = new Task<bool>[receipt.Outbox.Count];
        for (var i = 0; i < deliveries.Length; i++)
        {
            deliveries[i] = DeliverAsync(receipt.Outbox[i], receipt, cancellationToken);
        }

        var allDelivered = true;
        foreach (var delivered in await Task.WhenAll(deliveries))
        {
            allDelivered &= delivered;
        }

        if (!allDelivered)
        {
            // A relay cut short by shutdown is no failed attempt: nothing is recorded, the sweeper relays the receipt again.
            if (!cancellationToken.IsCancellationRequested)
            {
                await RecordFailureAsync(receiptKey, receipt, cancellationToken);
            }

            return false;
        }

        return await TryFinishAsync(receiptKey, receipt.ReceiptId, receipt.CommittedAt, cancellationToken);
    }

    public async Task<bool> TryFinishAsync(DocumentKey receiptKey, string receiptId, DateTimeOffset committedAt, CancellationToken cancellationToken)
    {
        ReceiptMarkOutcome outcome;
        try
        {
            outcome = await _store.MarkOutboxRelayedAsync(receiptKey, committedAt, RemainingRetention(committedAt), cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown: the receipt stays pending for the sweeper of another instance or of the next start.
            return false;
        }
        catch (Exception ex)
        {
            _metrics.OutboxRelayFailed("mark_relayed");
            _logger.LogWarning(ex, "Could not mark receipt {ReceiptId} relayed; the sweeper will retry.", receiptId);
            return false;
        }

        switch (outcome)
        {
            case ReceiptMarkOutcome.Applied:
                return true;
            case ReceiptMarkOutcome.Skipped:
                // Every entry was delivered; the receipt under the key now belongs to a later commit, which its own relay finishes.
                _logger.LogDebug("Receipt {ReceiptId} was superseded by a later commit before it was marked relayed.", receiptId);
                return true;
            case ReceiptMarkOutcome.Missing:
                _logger.LogDebug("Receipt {ReceiptId} was not found when marked relayed (expired, purged or not visible yet).", receiptId);
                return false;
            default:
                _metrics.OutboxRelayFailed("mark_relayed");
                _logger.LogWarning("Receipt {ReceiptId} kept changing while it was marked relayed; the sweeper will retry.", receiptId);
                return false;
        }
    }

    public async Task<bool> TryRefinishAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken)
    {
        ReceiptMarkOutcome outcome;
        try
        {
            outcome = await _store.MarkOutboxRelayedAsync(receiptKey, receipt.CommittedAt, RemainingRetention(receipt.CommittedAt), cancellationToken);
        }
        catch (Exception ex)
        {
            _metrics.OutboxRelayFailed("mark_relayed");
            _logger.LogError(
                ex,
                "Could not set the expiry of rewritten receipt {ReceiptId} again; it may stay without one until removed by hand.",
                receipt.ReceiptId);
            return false;
        }

        switch (outcome)
        {
            case ReceiptMarkOutcome.Applied:
                return true;
            case ReceiptMarkOutcome.Missing:
                // Expired (or removed) since the rewrite: nothing is left to expire.
                _logger.LogDebug("Rewritten receipt {ReceiptId} was gone before its expiry was set again.", receipt.ReceiptId);
                return true;
            case ReceiptMarkOutcome.Skipped:
                _logger.LogDebug("Rewritten receipt {ReceiptId} was superseded by a later commit; that receipt's relay sets its expiry.", receipt.ReceiptId);
                return true;
            default:
                _metrics.OutboxRelayFailed("mark_relayed");
                _logger.LogError(
                    "Rewritten receipt {ReceiptId} kept changing while its expiry was set again; it may stay without one until removed by hand.",
                    receipt.ReceiptId);
                return false;
        }
    }

    public async Task KeepPendingAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken)
    {
        ReceiptMarkOutcome outcome;
        try
        {
            outcome = await _store.ClearPendingReceiptExpiryAsync(receiptKey, receipt.CommittedAt, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Could not clear the expiry receipt {ReceiptId} may have kept from the receipt it superseded; it may expire before its relay.",
                receipt.ReceiptId);
            return;
        }

        switch (outcome)
        {
            case ReceiptMarkOutcome.Conflict:
                _logger.LogError(
                    "Receipt {ReceiptId} kept changing while the expiry it may have kept from the receipt it superseded was cleared; it may expire before its relay.",
                    receipt.ReceiptId);
                break;
            case ReceiptMarkOutcome.Missing:
                // Right after its commit the receipt is gone most likely through the expiry it kept from the receipt it superseded
                // (the crash-free form of the residual window, review r2 m3): its pending outbox entries went with it.
                _logger.LogWarning(
                    "Receipt {ReceiptId} was gone when the expiry it may have kept from the receipt it superseded was cleared; it most likely expired before its relay, and its outbox entries were not delivered.",
                    receipt.ReceiptId);
                break;
        }
    }

    /// <summary>
    /// One entry to its consumer; false (logged, counted) when no consumer handles the kind or the consumer threw. A delivery
    /// cancelled by <paramref name="cancellationToken"/> (shutdown) is false too, without a metric or a log line.
    /// </summary>
    private async Task<bool> DeliverAsync(OutboxEntry entry, ReceiptDocument receipt, CancellationToken cancellationToken)
    {
        if (!_consumers.TryGetValue(entry.Kind, out var consumer))
        {
            _metrics.OutboxRelayFailed(entry.Kind);
            _logger.LogError("No outbox consumer for kind {Kind} (entry {EntryId}).", entry.Kind, entry.EntryId);
            return false;
        }

        try
        {
            // Slice 028 FR-013: an entry about the command's counterparty is delivered for that player.
            var delivery = new OutboxDelivery(entry, receipt.ReceiptId, entry.PlayerId ?? receipt.PlayerId, receipt.ActorId, receipt.Operation, receipt.CommittedAtUtc);
            await consumer.HandleAsync(delivery, cancellationToken);
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            _metrics.OutboxRelayFailed(entry.Kind);
            _logger.LogWarning(ex, "Outbox relay failed for entry {EntryId} of kind {Kind}; the sweeper will retry.", entry.EntryId, entry.Kind);
            return false;
        }
    }

    /// <summary>
    /// Expiry of a finished receipt: <c>committedAt + ReceiptRetentionHours</c>, as the time left from now (FR-001). A receipt
    /// relayed after its retention (sweeper after an outage) still gets <see cref="MinimumExpiry"/>, never "no expiry".
    /// </summary>
    private TimeSpan RemainingRetention(DateTimeOffset committedAt)
    {
        var remaining = committedAt + _retention - _clock.UtcNow;
        return remaining < MinimumExpiry ? MinimumExpiry : remaining;
    }

    /// <summary>
    /// Exponential backoff per receipt so failing receipts never block newer ones (review M1). Recorded only while the receipt is
    /// still pending (slice 019 review r1 M1): the inline relay and the sweeper can relay one receipt at the same time, and a
    /// late failure must not put attempts, a next attempt time or a dead-letter flag on a receipt the other one finished.
    /// </summary>
    private async Task RecordFailureAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken)
    {
        var attempts = receipt.OutboxAttempts + 1;
        var deadLetter = attempts >= _settings.MaxRelayAttempts;
        ReceiptMarkOutcome outcome;
        try
        {
            outcome = await _store.MarkOutboxFailedAsync(
                receiptKey, receipt.CommittedAt, attempts, _clock.UtcNow + _settings.RetryDelay(attempts), deadLetter, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record relay failure of receipt {ReceiptId}.", receipt.ReceiptId);
            return;
        }

        switch (outcome)
        {
            case ReceiptMarkOutcome.Applied when deadLetter:
                _metrics.OutboxDeadLettered();
                _logger.LogError("Receipt {ReceiptId} dead-lettered after {Attempts} relay attempts.", receipt.ReceiptId, attempts);
                break;
            case ReceiptMarkOutcome.Skipped or ReceiptMarkOutcome.Missing:
                _logger.LogDebug("Relay failure of receipt {ReceiptId} not recorded: it was finished, superseded or removed meanwhile.", receipt.ReceiptId);
                break;
            case ReceiptMarkOutcome.Conflict:
                _logger.LogWarning("Could not record relay failure of receipt {ReceiptId}: it kept changing.", receipt.ReceiptId);
                break;
        }
    }
}
