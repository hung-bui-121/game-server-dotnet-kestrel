using GameServer.Actors;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Time;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Outbox;

/// <summary>
/// At-least-once outbox entries from a transaction adapter's own transaction (slice 028 FR-060..FR-063, FG-064 c). Prefer a command:
/// its entries commit with its receipt. An adapter that writes in its own <see cref="ITransactionContext"/> stages a batch there; the
/// platform inserts a receipt-format carrier (no aggregates, empty result, <c>outboxPending = true</c>) in that transaction, so the
/// entries exist exactly when the adapter's writes committed, an ambiguous commit included. The relay and the sweeper deliver the carrier
/// like any receipt, finish it and set its expiry; the account purge treats it as a receipt of the batch player.
/// </summary>
public sealed class AdapterOutbox
{
    /// <summary>The carrier's <c>actorId</c> (with <c>actorType = system</c>): an analytics record of a batch carries it as <c>actorId</c>.</summary>
    public const string ActorId = "adapter";

    /// <summary>Most entries in one batch.</summary>
    public const int MaxEntries = 16;

    private readonly ModuleRegistry _registry;
    private readonly HashSet<string> _kinds;
    private readonly ITransactionalDocumentStore _store;
    private readonly IOutboxRelay _relay;
    private readonly IGameConfig _config;
    private readonly IClock _clock;
    private readonly GameServerOptions _options;
    private readonly ILogger<AdapterOutbox> _logger;

    public AdapterOutbox(
        ModuleRegistry registry,
        IEnumerable<IOutboxConsumer> consumers,
        ITransactionalDocumentStore store,
        IOutboxRelay relay,
        IGameConfig config,
        IClock clock,
        GameServerOptions options,
        ILogger<AdapterOutbox> logger)
    {
        _registry = registry;

        // The kinds the relay delivers: the module projections and the registered consumers (as OutboxRelay builds them).
        _kinds = new HashSet<string>(registry.OutboxProjections.Select(p => p.Kind).Concat(consumers.Select(c => c.Kind)), StringComparer.Ordinal);
        _store = store;
        _relay = relay;
        _config = config;
        _clock = clock;
        _options = options;
        _logger = logger;
    }

    /// <summary>The carrier key of <paramref name="batch"/>: <c>rcpt::</c> + <c>ReceiptIds.Compute("adapter", playerId, operation, batchId)</c>.</summary>
    public static DocumentKey CarrierKeyOf(AdapterOutboxBatch batch)
    {
        ArgumentNullException.ThrowIfNull(batch);
        return ReceiptDocument.KeyFor(ReceiptIds.Compute(ActorId, batch.PlayerId, batch.Operation, batch.BatchId));
    }

    /// <summary>
    /// Inserts the batch's carrier in <paramref name="tx"/> unless it exists (an attempt re-run or a retried batch id writes nothing new).
    /// Throws <see cref="InvalidOperationException"/> before any read or write when the operation is not <c>&lt;module&gt;.&lt;name&gt;</c>
    /// or is a registered command, the batch holds no entry or more than <see cref="MaxEntries"/>, a kind has no consumer, or the carrier
    /// exceeds <c>GameServer:Commands:ReceiptMaxBytes</c>. Call it inside the adapter's transaction body (it may run several times).
    /// </summary>
    public async Task StageAsync(ITransactionContext tx, AdapterOutboxBatch batch)
    {
        ArgumentNullException.ThrowIfNull(tx);
        ArgumentNullException.ThrowIfNull(batch);
        var key = CarrierKeyOf(batch);
        var carrier = Carrier(batch, key);
        if ((await tx.GetManyAsync([key]))[0] is not null)
        {
            return;
        }

        await tx.InsertAsync(key, carrier);
    }

    /// <summary>
    /// Inline relay of the batch's carrier after the adapter's transaction committed, when <c>GameServer:Outbox:InlineRelayEnabled</c>.
    /// Best effort: a missing carrier (the transaction did not commit) is nothing to do, and a failure leaves the carrier to the sweeper;
    /// it never throws for a relay or store failure.
    /// </summary>
    public async Task RelayAsync(AdapterOutboxBatch batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        if (!_options.Outbox.InlineRelayEnabled)
        {
            return;
        }

        var key = CarrierKeyOf(batch);
        try
        {
            var stored = await _store.GetAsync(key, cancellationToken);
            if (stored is null || !ReceiptDocument.IsPending(stored.Content))
            {
                return;
            }

            await _relay.TryRelayAsync(key, ReceiptDocument.FromStored(stored), cancellationToken);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning(ex, "Inline relay of adapter outbox carrier {Key} ({Operation}) failed; the sweeper will deliver it.", key, batch.Operation);
        }
    }

    private System.Text.Json.Nodes.JsonObject Carrier(AdapterOutboxBatch batch, DocumentKey key)
    {
        if (!ModuleRegistry.IsOperationName(batch.Operation))
        {
            throw Refused(batch, "has an operation that is not <module>.<name> (lower case, one dot)", "name the adapter action like a command operation");
        }

        if (_registry.Commands.ContainsKey(batch.Operation))
        {
            throw Refused(batch, "names a registered command", "use another operation name: a command's own entries commit with its receipt");
        }

        if (batch.Entries.Count is 0 or > MaxEntries)
        {
            throw Refused(batch, $"holds {batch.Entries.Count} entries", $"stage 1..{MaxEntries} entries per batch");
        }

        if (batch.Entries.FirstOrDefault(e => !_kinds.Contains(e.Kind)) is { Kind: { } unknown })
        {
            throw Refused(batch, $"has an entry of kind '{unknown}' that no consumer handles", "register a projection or an IOutboxConsumer for it");
        }

        var receiptId = key.Key[ReceiptDocument.KeyPrefix.Length..];
        var receipt = ReceiptBuilder.Build(new ReceiptInputs(
            receiptId,
            ActorId,
            ActorType.System,
            batch.PlayerId,
            batch.Operation,
            batch.BatchId,
            string.Empty,
            CoreErrorCodes.Ok,
            [],
            _config.ConfigVersion,
            [],
            [],
            [],
            batch.Entries.Select((e, i) => new OutboxEntry($"{receiptId}:{i}", e.Kind, e.Payload?.DeepClone())),
            batch.BatchId,
            _clock.UtcNow));
        var json = receipt.ToJson();
        var size = ReceiptDocument.SizeOf(json);
        if (size > _options.Commands.ReceiptMaxBytes)
        {
            throw Refused(batch, $"carrier would be {size} bytes; ReceiptMaxBytes is {_options.Commands.ReceiptMaxBytes}", "stage fewer or smaller entries");
        }

        return json;
    }

    private static InvalidOperationException Refused(AdapterOutboxBatch batch, string problem, string fix) =>
        new($"Adapter outbox batch '{batch.Operation}' (batch {batch.BatchId}) {problem}; nothing was staged. Fix: {fix} (slice 028 FR-061).");
}
