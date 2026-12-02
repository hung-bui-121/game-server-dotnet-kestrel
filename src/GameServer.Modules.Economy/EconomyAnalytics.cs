using System.Text.Json.Serialization;
using GameServer.Analytics;

namespace GameServer.Modules.Economy;

/// <summary>
/// The money ledger as an analytics stream (ECO-06, slice 019 FR-010): one <c>ledger</c> record per resource change, committed
/// with the change as an outbox entry (at least once, same pipeline and files as <c>payment</c>). The envelope gives the player
/// (<c>userID</c>), the commit time (<c>changeTime</c>), the event id and the receipt id; the fields carry the rest. No ledger
/// document is stored. Core API only (ARC-01).
/// </summary>
public static class EconomyAnalytics
{
    /// <summary><c>("ledger", 1, "changeTime")</c>.</summary>
    public static AnalyticsEventType Ledger { get; } = new("ledger", 1, "changeTime");

    /// <summary>
    /// Fields of one change; <paramref name="actorId"/> is kept only when another actor (GM, system) changed the player's
    /// resources, since the envelope already names the player.
    /// </summary>
    public static LedgerFields Fields(string? playerId, string actorId, LedgerSource source, string resource, long delta, long balanceAfter)
    {
        ArgumentNullException.ThrowIfNull(source);
        return new LedgerFields(
            source.SourceType,
            resource,
            delta,
            balanceAfter,
            source.ExternalReference,
            source.OrderId,
            string.Equals(actorId, playerId, StringComparison.Ordinal) ? null : actorId);
    }
}

/// <summary>Fields of <c>ledger</c> v1, in contract order; absent optional values are not stored (receipt size).</summary>
public sealed record LedgerFields(
    [property: JsonPropertyName("sourceType")] string SourceType,
    [property: JsonPropertyName("resource")] string Resource,
    [property: JsonPropertyName("delta")] long Delta,
    [property: JsonPropertyName("balanceAfter")] long BalanceAfter,
    [property: JsonPropertyName("externalReference"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExternalReference,
    [property: JsonPropertyName("orderId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OrderId,
    [property: JsonPropertyName("actorId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActorId);
