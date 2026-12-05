using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Analytics;
using GameServer.Platform.Commands;

namespace GameServer.Platform.Outbox;

/// <summary>
/// The outbox entries a transaction adapter commits with its own transaction (slice 028 FR-060, FG-064 c): staged by
/// <see cref="AdapterOutbox.StageAsync"/>, delivered at least once by the relay and the sweeper like a command's entries. Every entry is
/// about <see cref="PlayerId"/>: an adapter has no counterparty (only a command run by the runner names another player).
/// </summary>
public sealed class AdapterOutboxBatch
{
    private readonly List<PendingEntry> _entries = [];

    /// <param name="playerId">
    /// The player every entry is about (a player id, <c>^[A-Za-z0-9_-]{1,64}$</c>; anything else throws <see cref="ArgumentException"/>);
    /// the carrier is purged with this player.
    /// </param>
    /// <param name="operation">
    /// <c>&lt;module&gt;.&lt;name&gt;</c> of the adapter's action, not a registered command; the analytics records carry it as <c>operation</c>.
    /// </param>
    /// <param name="batchId">
    /// Stable for the action (the adapter's own request id, a ticket id): an attempt re-run or a retried action with the same id writes
    /// one carrier.
    /// </param>
    public AdapterOutboxBatch(string playerId, string operation, string batchId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentException.ThrowIfNullOrWhiteSpace(batchId);
        if (!CounterpartyIds.IsPlayerId(playerId))
        {
            // Review r1 m7: the carrier's playerId drives delivery, purge and analytics userID; a malformed id would orphan it.
            throw new ArgumentException(
                $"Adapter outbox batch '{operation}' names '{playerId}' as its player, which is not a player id (^[A-Za-z0-9_-]{{1,64}}$). " +
                "Fix: pass the id of the player the entries are about (slice 028 FR-061).",
                nameof(playerId));
        }

        PlayerId = playerId;
        Operation = operation;
        BatchId = batchId;
    }

    public string PlayerId { get; }

    public string Operation { get; }

    public string BatchId { get; }

    /// <summary>Kinds of the entries added so far, in order.</summary>
    public IReadOnlyList<string> Kinds => [.. _entries.Select(e => e.Kind)];

    internal IReadOnlyList<PendingEntry> Entries => _entries;

    /// <summary>
    /// Adds an entry of a kind the relay delivers (a projection or an <see cref="IOutboxConsumer"/>). <paramref name="forPlayerId"/>, when
    /// given, must be <see cref="PlayerId"/>; another player throws <see cref="InvalidOperationException"/>.
    /// </summary>
    public void AddOutbox(string kind, object payload, string? forPlayerId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(payload);
        EnsureBatchPlayer(kind, forPlayerId);
        _entries.Add(new PendingEntry(kind, JsonSerializer.SerializeToNode(payload, payload.GetType(), GameServerJson.Options)));
    }

    /// <summary>
    /// Adds an analytics event about <see cref="PlayerId"/> with the field rules of
    /// <see cref="AnalyticsOutbox.AddAnalyticsEvent(GameServer.Commands.ICommandContext, AnalyticsEventType, object)"/> (an invalid type or
    /// fields throw <see cref="ArgumentException"/>). The record has <c>userID</c> = <see cref="PlayerId"/>, the carrier's commit time,
    /// <c>operation</c> = <see cref="Operation"/> and <c>actorId</c> = <see cref="AdapterOutbox.ActorId"/>.
    /// </summary>
    public void AddAnalyticsEvent(AnalyticsEventType type, object fields, string? forPlayerId = null)
    {
        EnsureBatchPlayer(AnalyticsOutbox.Kind, forPlayerId);
        AddOutbox(AnalyticsOutbox.Kind, AnalyticsOutbox.Build(type, fields));
    }

    private void EnsureBatchPlayer(string kind, string? forPlayerId)
    {
        if (forPlayerId is not null && !string.Equals(forPlayerId, PlayerId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Adapter outbox batch '{Operation}' added an entry of kind '{kind}' for a player other than the batch player: an adapter entry is " +
                "about the batch player only. Fix: use one batch per player, or a command with a counterparty (slice 028 FR-061).");
        }
    }

    internal readonly record struct PendingEntry(string Kind, JsonNode? Payload);
}
