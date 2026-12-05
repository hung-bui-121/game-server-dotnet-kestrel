using GameServer.Platform.Persistence;

namespace GameServer.Platform.Commands;

/// <summary>
/// A returning login with <see cref="AccountLoginWrite{TProfile}.VerifyAnchorOnUpdate"/> found its identity mapping missing or naming
/// another player (slice 028 FR-050): the identity moved after the caller read it. Nothing was written; a retry reads the mapping again.
/// </summary>
public sealed class AggregateAnchorMovedException(DocumentKey anchor, string playerId)
    : Exception($"Login anchor {anchor} no longer names player {playerId}.")
{
    public DocumentKey Anchor { get; } = anchor;

    public string PlayerId { get; } = playerId;
}
