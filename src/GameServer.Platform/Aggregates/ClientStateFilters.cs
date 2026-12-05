using GameServer.Aggregates;
using GameServer.Platform.Config;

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

    /// <summary>The state type the filter takes; the startup validation requires the aggregate's state type (027 review r2 m1).</summary>
    Type StateType { get; }

    /// <summary>The state without what the client must not see: a new instance, or <paramref name="state"/> itself when nothing goes.</summary>
    object Filter(object state);
}

/// <summary>A filter whose function is created on demand; the startup validation creates it after the config phase (027 review r2 m1).</summary>
internal interface IDeferredClientStateFilter
{
    void Create();
}

/// <summary>A typed <see cref="IClientStateFilter"/>; the filter function must not change the state it is given.</summary>
public sealed class ClientStateFilter<TState> : IClientStateFilter, IDeferredClientStateFilter
    where TState : class
{
    private readonly Lazy<Func<TState, TState>> _filter;

    public ClientStateFilter(string aggregateId, Func<TState, TState> filter)
    {
        ArgumentNullException.ThrowIfNull(filter);
        AggregateId = aggregateId ?? throw new ArgumentNullException(nameof(aggregateId));
        _filter = new(filter);
    }

    /// <summary>
    /// A filter whose function <paramref name="create"/> makes on the first <see cref="Filter"/> or at the startup validation, whichever
    /// comes first. A failure is kept: a started host already created every filter, so a response never runs a failing factory again.
    /// </summary>
    internal ClientStateFilter(string aggregateId, Func<Func<TState, TState>> create)
    {
        ArgumentNullException.ThrowIfNull(create);
        AggregateId = aggregateId ?? throw new ArgumentNullException(nameof(aggregateId));
        _filter = new(() => create() ?? throw new InvalidOperationException(
            $"The client state filter factory of aggregate '{aggregateId}' returned null. Fix: return the filter function."));
    }

    public string AggregateId { get; }

    public Type StateType => typeof(TState);

    public object Filter(object state) => state is TState typed
        ? _filter.Value(typed)
        : throw new InvalidOperationException(
            $"The client state filter of aggregate '{AggregateId}' filters {typeof(TState).Name}, but the state is {state?.GetType().Name ?? "null"}. " +
            "Fix: register the filter with the aggregate's state type (AddClientStateFilter<TState>).");

    void IDeferredClientStateFilter.Create() => _ = _filter.Value;
}

/// <summary>
/// The <see cref="IClientStateFilter"/>s of a host by aggregate id, in registration order. Resolved on the first <see cref="Apply"/> or
/// <see cref="Check"/>, not when the host is built: a filter may need a declared config catalog, which exists only once the config phase
/// ran (provision mode never builds one, and maps no state). Resolving them creates no filter function: an aggregate without filters is
/// never affected by another aggregate's failing factory (027 review r2 m1).
/// </summary>
public sealed class ClientStateFilters
{
    private readonly Lazy<Dictionary<string, IClientStateFilter[]>> _byAggregate;

    public ClientStateFilters(Func<IEnumerable<IClientStateFilter>> filters)
    {
        ArgumentNullException.ThrowIfNull(filters);

        // PublicationOnly: a failing IClientStateFilter registration is not kept; Check reports it at startup.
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

    /// <summary>
    /// The startup lines of the filters (027 review r2 m1), run after the config phase: one per filter whose id is not a client-visible
    /// aggregate of <paramref name="aggregates"/> (its data would reach the client unfiltered), whose state type is not the aggregate's,
    /// or whose function could not be created. With <paramref name="createFilters"/> (false when the config phase already failed the start)
    /// it creates every filter function. A filter that needs config or a catalog that is unavailable gives no line: the config phase
    /// reported the cause. Never throws.
    /// </summary>
    public IReadOnlyList<string> Check(IReadOnlyDictionary<string, PlayerAggregateDescriptor> aggregates, bool createFilters = true)
    {
        ArgumentNullException.ThrowIfNull(aggregates);
        Dictionary<string, IClientStateFilter[]> byAggregate;
        try
        {
            byAggregate = _byAggregate.Value;
        }
        catch (Exception ex) when (Unavailable.Find(ex) is not null)
        {
            return [];
        }
        catch (Exception ex)
        {
            return ex is GameServerStartupException startup ? startup.Violations : [RegistrationFailed(ex)];
        }

        var lines = new List<string>();
        foreach (var (aggregateId, filters) in byAggregate.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!aggregates.TryGetValue(aggregateId, out var aggregate) || !aggregate.ClientVisible)
            {
                lines.AddRange(filters.Select(_ => UnknownAggregate(aggregateId)));
                continue;
            }

            foreach (var filter in filters)
            {
                if (filter.StateType != aggregate.StateType)
                {
                    lines.Add(WrongStateType(aggregateId, filter.StateType, aggregate.StateType));
                    continue;
                }

                if (createFilters)
                {
                    lines.AddRange(Create(filter));
                }
            }
        }

        return lines;
    }

    /// <summary>
    /// r3 close review M2: one startup line per aggregate whose <see cref="PlayerAggregateDescriptor.SplitFrom"/> names a source with a
    /// client state filter (the economy's <c>wallet</c> and <c>inventory</c>). The split state is built from the source's whole stored
    /// state, the part the filter keeps off the client included, and the target's own filters do not know that part. Creates no filter
    /// function, so it runs in every host mode. r3 close verify n1: when a registration cannot be resolved and some aggregate is split,
    /// it gives one line saying the rule could not be checked (a store host mode runs no <see cref="Check"/> that would report it).
    /// </summary>
    public IReadOnlyList<string> CheckSplitSources(IReadOnlyDictionary<string, PlayerAggregateDescriptor> aggregates)
    {
        ArgumentNullException.ThrowIfNull(aggregates);
        Dictionary<string, IClientStateFilter[]> byAggregate;
        try
        {
            byAggregate = _byAggregate.Value;
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            return aggregates.Values.Any(a => a.SplitFrom?.SourceAggregateId is not null) ? [SplitRuleNotChecked(ex)] : [];
        }

        return
        [
            .. aggregates.Values
                .Where(a => a.SplitFrom?.SourceAggregateId is { } source && byAggregate.ContainsKey(source))
                .OrderBy(a => a.AggregateId, StringComparer.Ordinal)
                .Select(a => FilteredSplitSource(a.AggregateId, a.SplitFrom!.SourceAggregateId!)),
        ];
    }

    private static IEnumerable<string> Create(IClientStateFilter filter)
    {
        try
        {
            (filter as IDeferredClientStateFilter)?.Create();
            return [];
        }
        catch (Exception ex) when (Unavailable.Find(ex) is not null)
        {
            return [];
        }
        catch (GameServerStartupException ex)
        {
            return ex.Violations;
        }
        catch (Exception ex)
        {
            return [NotCreated(filter.AggregateId, ex)];
        }
    }

    private static string UnknownAggregate(string aggregateId) =>
        $"[aggregate {aggregateId}] has a client state filter, but no client-visible aggregate has this id, so the filter never runs. " +
        "Fix: register the filter with the id of the client-visible aggregate it filters (AddClientStateFilter<TState>(aggregateId, …)).";

    private static string WrongStateType(string aggregateId, Type filterState, Type aggregateState) =>
        $"[aggregate {aggregateId}] its client state filter filters {filterState.Name}, but the aggregate's state is {aggregateState.Name}. " +
        $"Fix: register the filter with the aggregate's state type (AddClientStateFilter<{aggregateState.Name}>).";

    private static string NotCreated(string aggregateId, Exception exception) =>
        $"[aggregate {aggregateId}] its client state filter could not be created: {exception.GetType().Name}: {exception.Message.TrimEnd('.')}. " +
        "Fix: correct the factory given to AddClientStateFilter; it runs once at startup, after the config phase.";

    private static string FilteredSplitSource(string target, string source) =>
        $"[aggregate {target}] is split from '{source}', which has a client state filter: the split state would copy what that filter keeps " +
        $"off the client into '{target}', which the filter does not cover (FG-062). Fix: keep that data in '{source}', or split an " +
        "aggregate without a client state filter.";

    private static string SplitRuleNotChecked(Exception exception) =>
        "[client state filters] the split rule (FG-062: no split from an aggregate with a client state filter) could not be checked: an " +
        $"IClientStateFilter registration could not be resolved: {Reason(exception)}. Fix: correct that registration, or register the " +
        "filter with AddClientStateFilter<TState>, whose registration resolves without game config or a catalog.";

    private static string Reason(Exception exception) => exception is GameServerStartupException startup
        ? string.Join("; ", startup.Violations).TrimEnd('.')
        : $"{exception.GetType().Name}: {exception.Message.TrimEnd('.')}";

    private static string RegistrationFailed(Exception exception) =>
        "[client state filters] an IClientStateFilter registration could not be resolved: " +
        $"{exception.GetType().Name}: {exception.Message.TrimEnd('.')}. " +
        "Fix: correct that registration, or register the filter with AddClientStateFilter<TState>.";
}
