using System.Text.Json.Serialization;
using GameServer.Actors;

namespace GameServer.Analytics;

/// <summary>
/// Audit of Dev-profile (cheat) commands as an analytics stream (slice 021 FR-006, FG-039): the command runner adds one
/// <c>dev_command</c> record to every committed Dev command, in every deployment environment, through the outbox (at least once,
/// same pipeline and files as <c>ledger</c>). The envelope gives the target player (<c>userID</c>), the commit time
/// (<c>commandTime</c>), the deployment (<c>gameId</c>, <c>environmentId</c>) and the receipt id; the fields carry the rest.
/// </summary>
public static class DevCommandAnalytics
{
    /// <summary><c>("dev_command", 1, "commandTime")</c>.</summary>
    public static AnalyticsEventType DevCommand { get; } = new("dev_command", 1, "commandTime");

    /// <summary>
    /// Fields of one committed Dev command; <paramref name="actorId"/> is kept only when another actor (a GM) ran it for the
    /// player, since the envelope already names the player.
    /// </summary>
    public static DevCommandFields Fields(string operation, ActorType actorType, string actorId, string? playerId) =>
        new(
            operation,
            actorType switch
            {
                ActorType.Player => "player",
                ActorType.Gm => "gm",
                _ => "system",
            },
            string.Equals(actorId, playerId, StringComparison.Ordinal) ? null : actorId);
}

/// <summary>Fields of <c>dev_command</c> v1, in contract order; an absent actor id is not stored (receipt size).</summary>
public sealed record DevCommandFields(
    [property: JsonPropertyName("operation")] string Operation,
    [property: JsonPropertyName("actorType")] string ActorType,
    [property: JsonPropertyName("actorId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActorId);
