using System.Text.Json.Serialization;
using GameServer.Actors;

namespace GameServer.Analytics;

/// <summary>
/// Audit of Dev-profile (cheat) commands as an analytics stream (slice 021 FR-006, FG-039): the command runner adds one
/// <c>dev_command</c> record to every committed Dev command, in every deployment environment, through the outbox (at least once,
/// same pipeline and files as <c>ledger</c>). The envelope gives the target player (<c>userID</c>), the commit time
/// (<c>commandTime</c>), the deployment (<c>gameId</c>, <c>environmentId</c>), the receipt id, the command's <c>operation</c> and —
/// when a GM or the system ran it for the player — <c>actorId</c> (slice 025); the fields carry the actor type.
/// </summary>
public static class DevCommandAnalytics
{
    /// <summary><c>("dev_command", 1, "commandTime")</c>.</summary>
    public static AnalyticsEventType DevCommand { get; } = new("dev_command", 1, "commandTime");

    /// <summary>
    /// Fields of one committed Dev command: the actor type. The operation and the actor id are not fields: the envelope writes
    /// <c>operation</c> and <c>actorId</c> from the receipt (slice 025), so the line keeps the keys and values of v0.8.0.
    /// </summary>
    public static DevCommandFields Fields(ActorType actorType) =>
        new(actorType switch
        {
            ActorType.Player => "player",
            ActorType.Gm => "gm",
            _ => "system",
        });
}

/// <summary>Fields of <c>dev_command</c> v1 (<c>operation</c> and <c>actorId</c> come from the envelope since slice 025).</summary>
public sealed record DevCommandFields([property: JsonPropertyName("actorType")] string ActorType);
