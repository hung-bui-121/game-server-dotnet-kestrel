using System.Diagnostics.CodeAnalysis;
using GameServer.Actors;
using GameServer.Config;

namespace GameServer.Queries;

/// <summary>Whether a player's data may be shown to another player (FR-023).</summary>
public enum PlayerStatus
{
    Active,

    /// <summary>
    /// Deleted, purge pending or done, no profile, or a malformed id: one value for all of them, so a query never tells whether an
    /// account exists.
    /// </summary>
    Unavailable,
}

/// <summary>
/// One read of <see cref="IQueryContext.ReadAsync{TState}"/>: the state (the aggregate's default when the player never wrote it), or
/// <see cref="PlayerStatus.Unavailable"/> and no state.
/// </summary>
public readonly struct QueryRead<TState>
    where TState : class
{
    private QueryRead(PlayerStatus status, TState? state)
    {
        Status = status;
        State = state;
    }

    public PlayerStatus Status { get; }

    /// <summary>A fresh copy of the stored state; null when <see cref="IsAvailable"/> is false.</summary>
    public TState? State { get; }

    [MemberNotNullWhen(true, nameof(State))]
    public bool IsAvailable => Status == PlayerStatus.Active && State is not null;

    public static QueryRead<TState> Available(TState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        return new(PlayerStatus.Active, state);
    }

    public static QueryRead<TState> Unavailable() => new(PlayerStatus.Unavailable, null);
}

/// <summary>
/// Everything a query handler may use (FR-020). Reads are key-value reads outside any transaction: each aggregate is consistent at
/// its own revision, with no cross-aggregate consistency (API-10). Nothing can be written.
/// </summary>
public interface IQueryContext
{
    /// <summary>The caller; <see cref="ActorContext.PlayerId"/> is the caller's own player id.</summary>
    ActorContext Actor { get; }

    /// <summary>Server time fixed for this query.</summary>
    DateTimeOffset Now { get; }

    IGameConfig Config { get; }

    /// <summary>
    /// Reads <paramref name="aggregateId"/> of <paramref name="playerId"/> (the caller's own id or, with
    /// <see cref="QueryTarget.AnyPlayer"/>, any player's). For another player whose status is <see cref="PlayerStatus.Unavailable"/>
    /// the read returns that status and no state. The aggregate must be declared in <see cref="QueryDescriptor.Reads"/> with this state
    /// type, and another player may be read only with <see cref="QueryTarget.AnyPlayer"/>: anything else is a module bug (INTERNAL).
    /// A stored aggregate that cannot be read throws <c>GameServerException</c> with <c>AGGREGATE_UNREADABLE</c> (or
    /// <c>AGGREGATE_VERSION_AHEAD</c>, retryable) and details <c>aggregate</c>; catch it to answer a code of the game.
    /// </summary>
    ValueTask<QueryRead<TState>> ReadAsync<TState>(string playerId, string aggregateId, CancellationToken cancellationToken = default)
        where TState : class;

    /// <summary>
    /// <see cref="PlayerStatus.Active"/> for the caller; for another player (only with <see cref="QueryTarget.AnyPlayer"/>) the status
    /// from the account module, cached per instance for up to its cache time.
    /// </summary>
    ValueTask<PlayerStatus> GetPlayerStatusAsync(string playerId, CancellationToken cancellationToken = default);
}
