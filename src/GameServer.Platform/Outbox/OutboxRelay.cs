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
    /// Finishes an already relayed receipt again without delivering anything: a transactional rewrite (the account purge's
    /// anonymization) drops the document expiry, and a <c>v0.7.0</c> receipt still holds its delivered outbox. Best effort:
    /// returns false and logs when the store refused.
    /// </summary>
    Task<bool> TryRefinishAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken);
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
        var allDelivered = true;
        foreach (var entry in receipt.Outbox)
        {
            if (!_consumers.TryGetValue(entry.Kind, out var consumer))
            {
                allDelivered = false;
                _metrics.OutboxRelayFailed(entry.Kind);
                _logger.LogError("No outbox consumer for kind {Kind} (entry {EntryId}).", entry.Kind, entry.EntryId);
                continue;
            }

            try
            {
                var delivery = new OutboxDelivery(entry, receipt.ReceiptId, receipt.PlayerId, receipt.ActorId, receipt.Operation, receipt.CommittedAtUtc);
                await consumer.HandleAsync(delivery, cancellationToken);
            }
            catch (Exception ex)
            {
                allDelivered = false;
                _metrics.OutboxRelayFailed(entry.Kind);
                _logger.LogWarning(ex, "Outbox relay failed for entry {EntryId} of kind {Kind}; the sweeper will retry.", entry.EntryId, entry.Kind);
            }
        }

        if (!allDelivered)
        {
            await RecordFailureAsync(receiptKey, receipt, cancellationToken);
            return false;
        }

        try
        {
            await _store.MarkOutboxRelayedAsync(receiptKey, RemainingRetention(receipt), cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            _metrics.OutboxRelayFailed("mark_relayed");
            _logger.LogWarning(ex, "Could not mark receipt {ReceiptId} relayed; the sweeper will retry.", receipt.ReceiptId);
            return false;
        }
    }

    public async Task<bool> TryRefinishAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken)
    {
        try
        {
            await _store.MarkOutboxRelayedAsync(receiptKey, RemainingRetention(receipt), cancellationToken);
            return true;
        }
        catch (Exception ex)
        {
            _metrics.OutboxRelayFailed("mark_relayed");
            _logger.LogError(ex, "Could not set the expiry of rewritten receipt {ReceiptId} again; it stays until removed by hand.", receipt.ReceiptId);
            return false;
        }
    }

    /// <summary>
    /// Expiry of a finished receipt: <c>committedAt + ReceiptRetentionHours</c>, as the time left from now (FR-001). A receipt
    /// relayed after its retention (sweeper after an outage) still gets <see cref="MinimumExpiry"/>, never "no expiry".
    /// </summary>
    private TimeSpan RemainingRetention(ReceiptDocument receipt)
    {
        var remaining = receipt.CommittedAt + _retention - _clock.UtcNow;
        return remaining < MinimumExpiry ? MinimumExpiry : remaining;
    }

    /// <summary>Exponential backoff per receipt so failing receipts never block newer ones (review M1).</summary>
    private async Task RecordFailureAsync(DocumentKey receiptKey, ReceiptDocument receipt, CancellationToken cancellationToken)
    {
        var attempts = receipt.OutboxAttempts + 1;
        var delaySeconds = Math.Min(_settings.MaxRetryDelaySeconds, _settings.RetryDelaySeconds * Math.Pow(2, attempts - 1));
        var deadLetter = attempts >= _settings.MaxRelayAttempts;
        try
        {
            await _store.MarkOutboxFailedAsync(receiptKey, attempts, _clock.UtcNow.AddSeconds(delaySeconds), deadLetter, cancellationToken);
            if (deadLetter)
            {
                _metrics.OutboxDeadLettered();
                _logger.LogError("Receipt {ReceiptId} dead-lettered after {Attempts} relay attempts.", receipt.ReceiptId, attempts);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record relay failure of receipt {ReceiptId}.", receipt.ReceiptId);
        }
    }
}
