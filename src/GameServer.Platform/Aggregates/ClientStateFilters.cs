namespace GameServer.Platform.Aggregates;

/// <summary>
/// Removes what the client must not see from a state when that depends on runtime data, not on the member (027 review r1 M2): e.g. the
/// economy drops the resources its catalog marks hidden, wherever they are stored. The platform applies it before every wire mapper —
/// a <c>ReplaceWireMapper</c> override included — so it covers the sections at login and snapshot, command updates and replays, and to
/// another player's state in a query. The player's own state in a query and the GM view are not filtered. A declared hidden member
/// (<c>o.Hidden(…)</c> next to the wire mapper) is the static, member-level rule; a filter removes values inside the members.
/// </summary>
public interface IClientStateFilter
{
    string AggregateId { get; }

    /// <summary>The state without what the client must not see: a new instance, or <paramref name="state"/> itself when nothing goes.</summary>
    object Filter(object state);
}

/// <summary>A typed <see cref="IClientStateFilter"/>; <paramref name="filter"/> must not change the state it is given.</summary>
public sealed class ClientStateFilter<TState>(string aggregateId, Func<TState, TState> filter) : IClientStateFilter
    where TState : class
{
    public string AggregateId { get; } = aggregateId ?? throw new ArgumentNullException(nameof(aggregateId));

    public object Filter(object state) => state is TState typed
        ? filter(typed)
        : throw new InvalidOperationException(
            $"The client state filter of aggregate '{AggregateId}' filters {typeof(TState).Name}, but the state is {state?.GetType().Name ?? "null"}. " +
            "Fix: register the filter with the aggregate's state type (AddClientStateFilter<TState>).");
}

/// <summary>
/// The <see cref="IClientStateFilter"/>s of a host by aggregate id, in registration order. Resolved on the first <see cref="Apply"/>, not
/// when the host is built: a filter may need a declared config catalog, which exists only once the config phase ran (provision mode never
/// builds one, and maps no state).
/// </summary>
public sealed class ClientStateFilters
{
    private readonly Lazy<Dictionary<string, IClientStateFilter[]>> _byAggregate;

    public ClientStateFilters(Func<IEnumerable<IClientStateFilter>> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);

        // PublicationOnly: a failure (a catalog asked for before the config phase built it) is not kept; the next call tries again.
        _byAggregate = new(
            () => filters()
                .GroupBy(f => f.AggregateId, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal),
            LazyThreadSafetyMode.PublicationOnly);
    }

    /// <summary>No filter: a registry or query context built outside a host (test kit, unit tests).</summary>
    public static ClientStateFilters None { get; } = new(() => []);

    /// <summary><paramref name="state"/> through every filter of <paramref name="aggregateId"/>; itself when the aggregate has none.</summary>
    public object Apply(string aggregateId, object state)
    {
        ArgumentNullException.ThrowIfNull(aggregateId);
        ArgumentNullException.ThrowIfNull(state);
        if (!_byAggregate.Value.TryGetValue(aggregateId, out var filters))
        {
            return state;
        }

        foreach (var filter in filters)
        {
            state = filter.Filter(state);
        }

        return state;
    }
}
