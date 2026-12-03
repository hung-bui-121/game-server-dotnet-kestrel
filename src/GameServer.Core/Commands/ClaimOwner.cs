namespace GameServer.Commands;

/// <summary>
/// The answer of <see cref="ICommandContext.TryClaimWithOwnerAsync"/> (slice 023 FR-050): the marker was reserved by this command,
/// or it already exists and is held by this actor's player, by another player, or by an owner the context cannot tell.
/// </summary>
public enum ClaimOwner
{
    /// <summary>Reserved by this command: inserted if the command commits (same as <c>TryClaimAsync</c> returning true).</summary>
    Claimed,

    /// <summary>The marker exists and records this actor's player (an earlier command of the same player, or this command).</summary>
    ThisPlayer,

    /// <summary>The marker exists and records another player (a deleted account's anonymized marker included).</summary>
    OtherPlayer,

    /// <summary>The marker exists; its owner is not known (a context that cannot read markers, or a marker without a player).</summary>
    Unknown,
}
