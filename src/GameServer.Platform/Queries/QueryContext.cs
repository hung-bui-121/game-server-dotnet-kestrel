using System.Collections.Concurrent;
using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Queries;

namespace GameServer.Platform.Queries;

/// <summary>The status of a well-formed player id other than the caller's (<see cref="IPlayerStatusSource"/>).</summary>
internal delegate ValueTask<PlayerStatus> QueryStatusReader(string playerId, CancellationToken cancellationToken);

/// <summary>
/// One aggregate of a player, loaded by key; <paramref name="otherPlayer"/> asks for a client-visible read (FR-051). Throws the typed
/// read failure of a broken aggregate.
/// </summary>
internal delegate Task<LoadedAggregate> QueryAggregateReader(
    string playerId, PlayerAggregateDescriptor descriptor, bool otherPlayer, CancellationToken cancellationToken);

/// <summary>
/// <see cref="IQueryContext"/> of one query (slice 020, FR-020..FR-023): the declared-reads rule, the target rule and the player status
/// rule, over readers the runner (store) or the test kit's double (seeds) gives. Each (player, aggregate) is read once per query and
/// each other player's status asked once; every read returns a fresh copy of the state, and another player's state comes without
/// its hidden members (FG-027, review r1 M1) and through the host's client state filters (027 review r1 M2). One request reads at most
/// <see cref="QueryDescriptor.MaxOtherPlayers"/> distinct other players: the next one is refused <c>BAD_REQUEST</c> before its lookup.
/// Safe for parallel calls of one handler.
/// </summary>
internal sealed class QueryContext : IQueryContext
{
    /// <summary>The platform's id shape (as the GM API's): longer ids or other characters are never looked up (no key is built).</summary>
    internal const int MaxPlayerIdLength = 64;

    /// <summary><see cref="Exception.Data"/> key of the marker <see cref="IsOtherPlayerLimit"/> reads.</summary>
    private const string OtherPlayerLimitKey = "GameServer.Query.OtherPlayerLimit";

    private readonly QueryDescriptor _descriptor;
    private readonly IReadOnlyDictionary<string, PlayerAggregateDescriptor> _reads;
    private readonly QueryStatusReader _status;
    private readonly QueryAggregateReader _read;
    private readonly ConcurrentDictionary<string, PlayerStatus> _statuses = new(StringComparer.Ordinal);
    private readonly IHiddenStateMembers _hidden;
    private readonly ClientStateFilters _filters;

    // The state JSON the handler may see: another player's without its hidden members (review r1 M1).
    private readonly ConcurrentDictionary<(string PlayerId, string AggregateId), byte[]> _loaded = new();

    // The distinct well-formed other players this request asked for (QueryDescriptor.MaxOtherPlayers); created on the first one.
    private readonly Lock _othersLock = new();
    private HashSet<string>? _others;

    /// <param name="reads">The descriptors of <see cref="QueryDescriptor.Reads"/>, by aggregate id.</param>
    /// <param name="hidden">Members removed from another player's state before the handler sees it (FG-027, review r1 M1).</param>
    /// <param name="filters">Applied to another player's state after its hidden members are removed (027 review r1 M2).</param>
    public QueryContext(
        ActorContext actor,
        DateTimeOffset now,
        IGameConfig config,
        QueryDescriptor descriptor,
        IReadOnlyDictionary<string, PlayerAggregateDescriptor> reads,
        QueryStatusReader status,
        QueryAggregateReader read,
        IHiddenStateMembers hidden,
        ClientStateFilters filters)
    {
        Actor = actor;
        Now = now;
        Config = config;
        _descriptor = descriptor;
        _reads = reads;
        _status = status;
        _read = read;
        _hidden = hidden;
        _filters = filters;
    }

    public ActorContext Actor { get; }

    public DateTimeOffset Now { get; }

    public IGameConfig Config { get; }

    public async ValueTask<QueryRead<TState>> ReadAsync<TState>(string playerId, string aggregateId, CancellationToken cancellationToken = default)
        where TState : class
    {
        ArgumentNullException.ThrowIfNull(playerId);
        ArgumentNullException.ThrowIfNull(aggregateId);
        var descriptor = Declared<TState>(aggregateId);
        var other = IsOther(playerId);
        if (other && await GetOtherStatusAsync(playerId, cancellationToken) == PlayerStatus.Unavailable)
        {
            return QueryRead<TState>.Unavailable();
        }

        var key = (playerId, aggregateId);
        if (!_loaded.TryGetValue(key, out var json))
        {
            var loaded = await _read(playerId, descriptor, other, cancellationToken);
            json = other ? HiddenStateStripper.Strip(loaded.StateJson, descriptor.StateType, _hidden.For(aggregateId)) : loaded.StateJson;
            json = _loaded.GetOrAdd(key, json);
        }

        var state = AggregateDocumentSerializer.DeserializeState(json, descriptor);
        return QueryRead<TState>.Available((TState)(other ? _filters.Apply(aggregateId, state) : state));
    }

    public async ValueTask<PlayerStatus> GetPlayerStatusAsync(string playerId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(playerId);
        return IsOther(playerId) ? await GetOtherStatusAsync(playerId, cancellationToken) : PlayerStatus.Active;
    }

    /// <summary>True when the id is the shape every stored player id has: 1..64 of <c>[A-Za-z0-9_-]</c>.</summary>
    internal static bool IsWellFormedId(string playerId)
    {
        if (playerId.Length is 0 or > MaxPlayerIdLength)
        {
            return false;
        }

        foreach (var c in playerId)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c != '_' && c != '-')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>The caller reads itself (status Active: it passed authentication) or, only with AnyPlayer, another player (FR-022).</summary>
    private bool IsOther(string playerId)
    {
        if (string.Equals(playerId, Actor.PlayerId, StringComparison.Ordinal))
        {
            return false;
        }

        if (_descriptor.Target != QueryTarget.AnyPlayer)
        {
            throw new InvalidOperationException(
                $"Query '{_descriptor.Operation}' read player {playerId}, not the caller, but its target is {_descriptor.Target} (FR-022). " +
                "Fix: declare QueryTarget.AnyPlayer (client-visible reads only) or read the caller's own player id.");
        }

        return true;
    }

    /// <summary>True for the <c>BAD_REQUEST</c> this context throws when a request asks for more other players than the query allows.</summary>
    internal static bool IsOtherPlayerLimit(GameServerException exception) => exception.Data[OtherPlayerLimitKey] is true;

    private async ValueTask<PlayerStatus> GetOtherStatusAsync(string playerId, CancellationToken cancellationToken)
    {
        if (!IsWellFormedId(playerId))
        {
            return PlayerStatus.Unavailable;
        }

        CountOther(playerId);
        if (_statuses.TryGetValue(playerId, out var known))
        {
            return known;
        }

        var status = await _status(playerId, cancellationToken);
        return _statuses.GetOrAdd(playerId, status);
    }

    /// <summary>
    /// Counts <paramref name="playerId"/> among the distinct other players of this request, once, before it is looked up; the one over
    /// <see cref="QueryDescriptor.MaxOtherPlayers"/> is refused. Under the lock, so parallel calls never look up more than the limit.
    /// </summary>
    private void CountOther(string playerId)
    {
        lock (_othersLock)
        {
            _others ??= new HashSet<string>(StringComparer.Ordinal);
            if (_others.Contains(playerId))
            {
                return;
            }

            if (_others.Count < _descriptor.MaxOtherPlayers)
            {
                _others.Add(playerId);
                return;
            }
        }

        var refused = new GameServerException(
            CoreErrorCodes.BadRequest,
            $"Query '{_descriptor.Operation}' asked for more than {_descriptor.MaxOtherPlayers} other players in one request. " +
            $"Fix: raise maxOtherPlayers on the QueryDescriptor (at most {QueryDescriptor.MaxOtherPlayersLimit}) or send fewer player ids.");
        refused.Data[OtherPlayerLimitKey] = true;
        throw refused;
    }

    private PlayerAggregateDescriptor Declared<TState>(string aggregateId)
    {
        if (!_reads.TryGetValue(aggregateId, out var descriptor))
        {
            throw new InvalidOperationException(
                $"Query '{_descriptor.Operation}' read aggregate '{aggregateId}' which is not declared in Reads (FR-022). " +
                "Fix: add it to the QueryDescriptor's Reads.");
        }

        if (!typeof(TState).IsAssignableFrom(descriptor.StateType))
        {
            throw new InvalidOperationException(
                $"Aggregate '{aggregateId}' has state type {descriptor.StateType.Name}, not {typeof(TState).Name}.");
        }

        return descriptor;
    }
}
