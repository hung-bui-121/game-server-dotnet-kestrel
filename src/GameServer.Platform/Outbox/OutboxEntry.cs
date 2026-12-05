using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace GameServer.Platform.Outbox;

/// <summary>Outbox entry committed inside a receipt (JOB-02). <c>EntryId</c> is <c>&lt;receiptId&gt;:&lt;index&gt;</c>.</summary>
public sealed record OutboxEntry(string EntryId, string Kind, JsonNode? Payload)
{
    /// <summary>
    /// The player this entry is about when it is not the receipt's player (slice 028, FG-047 d): the counterparty of a command, written by
    /// <c>AddOutbox(kind, payload, forPlayerId)</c>. Null (and not stored) for every other entry, so receipts without it keep their bytes.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PlayerId { get; init; }
}

/// <summary>An entry plus the receipt facts a consumer may need.</summary>
/// <param name="Entry">The entry.</param>
/// <param name="ReceiptId">The receipt that carries it.</param>
/// <param name="PlayerId">
/// The player the entry is about: <see cref="OutboxEntry.PlayerId"/> when the entry names one (slice 028), else the receipt's player.
/// </param>
/// <param name="ActorId">The actor that ran the command.</param>
/// <param name="Operation">The command's operation.</param>
/// <param name="CommittedAtUtc">The receipt's commit time.</param>
public sealed record OutboxDelivery(
    OutboxEntry Entry,
    string ReceiptId,
    string PlayerId,
    string ActorId,
    string Operation,
    string CommittedAtUtc)
{
    /// <summary>True when the entry names its own player (<see cref="OutboxEntry.PlayerId"/>, slice 028): not the receipt's player.</summary>
    public bool NamesOwnPlayer => Entry.PlayerId is not null;
}

/// <summary>
/// Moves outbox entries of one kind to their destination. Must be idempotent by <see cref="OutboxEntry.EntryId"/>
/// because delivery is at-least-once (inline relay + sweeper). Entries of one receipt are handed over concurrently and in no
/// order; a consumer may be called concurrently, also for the same entry (inline relay + sweeper).
/// </summary>
public interface IOutboxConsumer
{
    string Kind { get; }

    Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken);
}
