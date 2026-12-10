using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Config;
using GameServer.Modules;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Queries;
using GameServer.Platform.Registry;
using GameServer.Queries;

namespace GameServer.TestKit;

/// <summary>One aggregate the query read from the (seeded) store: each (player, aggregate) once per query, like the runner.</summary>
public sealed record RecordedRead(string PlayerId, string AggregateId);

/// <summary>
/// <see cref="IQueryContext"/> for query handler unit tests without host, store or DI (slice 020, FR-050). Wraps the runner's own
/// context, so the declared-reads rule, the target rule, the malformed-id rule, the limit on other players per request
/// (<see cref="QueryDescriptor.MaxOtherPlayers"/>: one more throws the runner's <c>BAD_REQUEST</c>) and their messages are the runner's.
/// Configure first; the first <see cref="IQueryContext"/> call freezes the configuration.
/// <para>
/// Players: seed aggregates of any player with <see cref="Seed{TState}"/> (an aggregate not seeded reads as its default state) and
/// break one with <see cref="Break"/>. Another player's state comes without the members its wire mapper declares hidden, as in a host
/// (review r1 M1). The double has no services, so it applies no client state filter (<c>AddClientStateFilter</c>, 027 review r1 M2:
/// e.g. the economy's catalog-hidden resources left in a visible member by a <c>clientVisible</c> flip); test those over a host. The status of another player is the one given to <see cref="WithStatus"/>, else
/// <see cref="PlayerStatus.Active"/> when the player has a seed or a broken aggregate and <see cref="PlayerStatus.Unavailable"/>
/// otherwise (an unknown player). The caller is always <see cref="PlayerStatus.Active"/>, as in a host.
/// </para>
/// </summary>
public sealed class QueryContextDouble : IQueryContext
{
    private const string DefaultPlayerId = "p_test";
    private const string DefaultCorrelationId = "00000000-0000-4000-8000-000000000001";
    private const string TestScope = "test";

    private static readonly DateTimeOffset DefaultNow = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Dictionary<string, PlayerAggregateDescriptor> _aggregates;
    private readonly HiddenMembers _hidden;
    private readonly Dictionary<(string PlayerId, string AggregateId), object> _seeds = [];
    private readonly Dictionary<(string PlayerId, string AggregateId), AggregateReadFailureReason> _broken = [];
    private readonly Dictionary<string, PlayerStatus> _statuses = new(StringComparer.Ordinal);
    private readonly List<RecordedRead> _reads = [];
    private readonly List<string> _violations = [];
    private readonly Lock _lock = new();
    private ActorContext _actor = PlayerActor(DefaultPlayerId);
    private DateTimeOffset _now = DefaultNow;
    private IGameConfig _config = TestGameConfig.Empty;
    private QueryContext? _inner;

    private QueryContextDouble(
        QueryRegistration registration, Dictionary<string, PlayerAggregateDescriptor> aggregates, Dictionary<string, IReadOnlyList<string>> hidden)
    {
        Registration = registration;
        _aggregates = aggregates;
        _hidden = new HiddenMembers(hidden);
    }

    /// <summary>
    /// Builds the double for <paramref name="operation"/> from the modules' descriptors and wire mappers (<c>Describe()</c>, and
    /// <c>ConfigureServices</c> against a bare collection). Throws <see cref="ArgumentException"/> when no given module registers the
    /// query or an aggregate of its Reads, or when the query would fail host startup (FR-021, handler constructor, hidden members).
    /// </summary>
    public static QueryContextDouble Create(string operation, params IGameModule[] modules)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(operation);
        ArgumentNullException.ThrowIfNull(modules);
        var registry = new ModuleRegistry();
        foreach (var module in modules)
        {
            ArgumentNullException.ThrowIfNull(module, nameof(modules));
            registry.Add(module, serviceOnly: false);
        }

        if (!registry.Queries.TryGetValue(operation, out var registration))
        {
            var registered = registry.Queries.Count == 0 ? "none" : string.Join(", ", registry.Queries.Keys.Order(StringComparer.Ordinal));
            throw new ArgumentException(
                $"Query '{operation}' is not registered by the given modules. Registered queries: {registered}. Fix: pass the module that registers the query.",
                nameof(operation));
        }

        var aggregates = new Dictionary<string, PlayerAggregateDescriptor>(StringComparer.Ordinal);
        foreach (var aggregateId in registration.Descriptor.Reads)
        {
            aggregates[aggregateId] = registry.Aggregates.TryGetValue(aggregateId, out var aggregate)
                ? aggregate
                : throw new ArgumentException(
                    $"Query '{operation}' declares aggregate '{aggregateId}' in Reads, but no given module registers it. Fix: pass the module that registers it.",
                    nameof(modules));
        }

        // The host's startup rules of this query (FR-021, handler constructor) and of the hidden members it removes (review r1 m2, M1).
        var owner = registry.Modules.First(m => m.Descriptor.Queries.Contains(registration)).Descriptor.Name;
        var hidden = HiddenMembersOf(modules, registration.Descriptor);
        var faults = ModuleRegistry.QueryFaults(owner, registration, registry.Aggregates)
            .Concat(UnstrippableHiddenMembers(registration.Descriptor, aggregates, hidden))
            .ToArray();
        if (faults.Length > 0)
        {
            throw new ArgumentException($"Query '{operation}' would fail host startup:{Environment.NewLine}{string.Join(Environment.NewLine, faults)}", nameof(operation));
        }

        return new QueryContextDouble(registration, aggregates, hidden);
    }

    public QueryRegistration Registration { get; }

    public QueryDescriptor Descriptor => Registration.Descriptor;

    /// <summary>Aggregates read from the seeded store, in call order (a repeated read of the same one is served by the context).</summary>
    public IReadOnlyList<RecordedRead> Reads
    {
        get
        {
            lock (_lock)
            {
                return _reads.ToArray();
            }
        }
    }

    /// <summary>
    /// Module bugs the runner answers INTERNAL (FR-022): reads outside <see cref="QueryDescriptor.Reads"/>, a wrong state type, another
    /// player read by a <see cref="QueryTarget.Self"/> query. The runner's messages, in call order; the call also throws as in a host.
    /// </summary>
    public IReadOnlyList<string> Violations
    {
        get
        {
            lock (_lock)
            {
                return _violations.ToArray();
            }
        }
    }

    public ActorContext Actor => Inner.Actor;

    public DateTimeOffset Now => Inner.Now;

    public IGameConfig Config => Inner.Config;

    public QueryContextDouble AsPlayer(string playerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        return Configure(() => _actor = PlayerActor(playerId));
    }

    public QueryContextDouble WithActor(ActorContext actor)
    {
        ArgumentNullException.ThrowIfNull(actor);
        return Configure(() => _actor = actor);
    }

    public QueryContextDouble At(DateTimeOffset now) => Configure(() => _now = now);

    public QueryContextDouble WithConfig(IGameConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Configure(() => _config = config);
    }

    /// <summary>Stored state of an aggregate of Reads for <paramref name="playerId"/>; the state must be of the aggregate's state type.</summary>
    public QueryContextDouble Seed<TState>(string playerId, string aggregateId, TState state)
        where TState : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        ArgumentNullException.ThrowIfNull(state);
        var aggregate = Declared(aggregateId);
        if (!aggregate.StateType.IsInstanceOfType(state))
        {
            throw new ArgumentException($"Aggregate '{aggregateId}' has state type {aggregate.StateType.Name}, not {state.GetType().Name}.", nameof(state));
        }

        return Configure(() => _seeds[(playerId, aggregateId)] = state);
    }

    /// <summary>
    /// A stored aggregate of <paramref name="playerId"/> that cannot be read: reading it throws the runner's typed failure
    /// (<c>AGGREGATE_UNREADABLE</c>, or <c>AGGREGATE_VERSION_AHEAD</c> for <see cref="AggregateReadFailureReason.VersionAhead"/>).
    /// </summary>
    public QueryContextDouble Break(string playerId, string aggregateId, AggregateReadFailureReason reason = AggregateReadFailureReason.Unreadable)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        Declared(aggregateId);
        return Configure(() => _broken[(playerId, aggregateId)] = reason);
    }

    /// <summary>The status the account module reports for another player (deleted or purged players: <see cref="PlayerStatus.Unavailable"/>).</summary>
    public QueryContextDouble WithStatus(string playerId, PlayerStatus status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        return Configure(() => _statuses[playerId] = status);
    }

    public async ValueTask<QueryRead<TState>> ReadAsync<TState>(string playerId, string aggregateId, CancellationToken cancellationToken = default)
        where TState : class
    {
        try
        {
            return await Inner.ReadAsync<TState>(playerId, aggregateId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            Violated(ex);
            throw;
        }
    }

    public async ValueTask<PlayerStatus> GetPlayerStatusAsync(string playerId, CancellationToken cancellationToken = default)
    {
        try
        {
            return await Inner.GetPlayerStatusAsync(playerId, cancellationToken);
        }
        catch (InvalidOperationException ex)
        {
            Violated(ex);
            throw;
        }
    }

    private QueryContext Inner => _inner ??= new QueryContext(_actor, _now, _config, Descriptor, _aggregates, StatusOf, LoadAsync, _hidden, ClientStateFilters.None);

    private void Violated(InvalidOperationException exception)
    {
        lock (_lock)
        {
            _violations.Add(exception.Message);
        }
    }

    private ValueTask<PlayerStatus> StatusOf(string playerId, CancellationToken cancellationToken) =>
        ValueTask.FromResult(
            _statuses.TryGetValue(playerId, out var status) ? status
            : _seeds.Keys.Any(k => k.PlayerId == playerId) || _broken.Keys.Any(k => k.PlayerId == playerId) ? PlayerStatus.Active
            : PlayerStatus.Unavailable);

    private Task<LoadedAggregate> LoadAsync(string playerId, PlayerAggregateDescriptor descriptor, bool otherPlayer, CancellationToken cancellationToken)
    {
        // As the runner's ReadClientVisibleAsync: before any read (review r1 m2).
        if (otherPlayer && !descriptor.ClientVisible)
        {
            return Task.FromException<LoadedAggregate>(new InvalidOperationException(PlayerSnapshotReader.ServerOnlyMessage(descriptor.AggregateId)));
        }

        lock (_lock)
        {
            _reads.Add(new RecordedRead(playerId, descriptor.AggregateId));
        }

        if (_broken.TryGetValue((playerId, descriptor.AggregateId), out var reason))
        {
            var failure = new AggregateReadFailure(
                descriptor.AggregateId,
                playerId,
                reason,
                reason == AggregateReadFailureReason.VersionAhead ? string.Empty : typeof(InvalidOperationException).FullName!,
                reason == AggregateReadFailureReason.VersionAhead ? descriptor.SchemaVersion + 1 : descriptor.SchemaVersion,
                descriptor.SchemaVersion);
            return Task.FromException<LoadedAggregate>(failure.ToException());
        }

        var seeded = _seeds.TryGetValue((playerId, descriptor.AggregateId), out var state);
        state ??= descriptor.CreateDefault();
        var json = AggregateDocumentSerializer.SerializeState(state, descriptor);
        return Task.FromResult(new LoadedAggregate(
            descriptor,
            playerId,
            document: null,
            rev: seeded ? 1 : 0,
            descriptor.SchemaVersion,
            upgraded: false,
            AggregateDocumentSerializer.DeserializeState(json, descriptor),
            json));
    }

    private PlayerAggregateDescriptor Declared(string aggregateId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        return _aggregates.TryGetValue(aggregateId, out var aggregate)
            ? aggregate
            : throw new ArgumentException(
                $"Aggregate '{aggregateId}' is not declared in Reads of '{Descriptor.Operation}' ({string.Join(", ", _aggregates.Keys)}).",
                nameof(aggregateId));
    }

    private QueryContextDouble Configure(Action change)
    {
        if (_inner is not null)
        {
            throw new InvalidOperationException(
                $"QueryContextDouble for '{Descriptor.Operation}' is already in use: configure the double before running the handler.");
        }

        change();
        return this;
    }

    private static ActorContext PlayerActor(string playerId) =>
        new(playerId, ActorType.Player, playerId, TestScope, TestScope, new HashSet<string>(StringComparer.Ordinal), DefaultCorrelationId);

    /// <summary>The hidden members the modules' wire mappers declare for the aggregates of Reads.</summary>
    private static Dictionary<string, IReadOnlyList<string>> HiddenMembersOf(IEnumerable<IGameModule> modules, QueryDescriptor descriptor)
    {
        var mappers = WireConformance.MappersOf(modules);
        return descriptor.Reads.Distinct(StringComparer.Ordinal).ToDictionary(
            id => id,
            id => mappers.TryGetContract(id, out var contract) ? contract.HiddenMembers : (IReadOnlyList<string>)[],
            StringComparer.Ordinal);
    }

    /// <summary>The host's startup rule for hidden members of aggregates read for other players (review r1 M1), as lines.</summary>
    private static IEnumerable<string> UnstrippableHiddenMembers(
        QueryDescriptor descriptor, Dictionary<string, PlayerAggregateDescriptor> aggregates, Dictionary<string, IReadOnlyList<string>> hidden)
    {
        if (descriptor.Target != QueryTarget.AnyPlayer)
        {
            yield break;
        }

        foreach (var (id, paths) in hidden)
        {
            foreach (var path in paths)
            {
                if (aggregates.TryGetValue(id, out var aggregate) && HiddenStateStripper.Unstrippable(aggregate.StateType, path) is { } reason)
                {
                    yield return
                        $"[aggregate {id}] hidden member '{path}' {reason}, and query '{descriptor.Operation}' reads the aggregate of other players " +
                        "without its hidden members. Fix: give the member a default, or read the aggregate with QueryTarget.Self (FG-027, review r1 M1).";
                }
            }
        }
    }

    private sealed class HiddenMembers(Dictionary<string, IReadOnlyList<string>> byAggregate) : IHiddenStateMembers
    {
        public IReadOnlyList<string> For(string aggregateId) => byAggregate.GetValueOrDefault(aggregateId) ?? [];
    }
}
