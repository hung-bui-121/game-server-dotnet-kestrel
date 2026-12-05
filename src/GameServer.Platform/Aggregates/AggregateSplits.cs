using GameServer.Aggregates;

namespace GameServer.Platform.Aggregates;

/// <summary>
/// The resolved split plan of a game (slice 026 FR-005): split target → its source descriptor, and source → its targets in registration
/// order. Built by the registry from the validated aggregates (<see cref="Registry.ModuleRegistry.Splits"/>); empty for a game without
/// <see cref="PlayerAggregateDescriptor.SplitFrom"/>, in which case every reader and writer takes its pre-026 path.
/// </summary>
internal sealed class AggregateSplits
{
    private readonly Dictionary<string, PlayerAggregateDescriptor> _sources;
    private readonly Dictionary<string, PlayerAggregateDescriptor[]> _targets;

    private AggregateSplits(Dictionary<string, PlayerAggregateDescriptor> sources, Dictionary<string, PlayerAggregateDescriptor[]> targets)
    {
        _sources = sources;
        _targets = targets;
    }

    public bool IsEmpty => _sources.Count == 0;

    /// <summary>
    /// Builds the plan from <paramref name="aggregates"/> in registration order (first registration of an id wins). A declaration whose
    /// source is not registered or is the target itself is left out: startup validation refuses it before any reader uses the plan.
    /// </summary>
    public static AggregateSplits Build(IEnumerable<PlayerAggregateDescriptor> aggregates)
    {
        ArgumentNullException.ThrowIfNull(aggregates);
        var byId = new Dictionary<string, PlayerAggregateDescriptor>(StringComparer.Ordinal);
        foreach (var aggregate in aggregates)
        {
            byId.TryAdd(aggregate.AggregateId, aggregate);
        }

        var sources = new Dictionary<string, PlayerAggregateDescriptor>(StringComparer.Ordinal);
        var targets = new Dictionary<string, List<PlayerAggregateDescriptor>>(StringComparer.Ordinal);
        foreach (var target in byId.Values)
        {
            if (target.SplitFrom is not { } split
                || string.Equals(split.SourceAggregateId, target.AggregateId, StringComparison.Ordinal)
                || !byId.TryGetValue(split.SourceAggregateId, out var source))
            {
                continue;
            }

            sources[target.AggregateId] = source;
            if (!targets.TryGetValue(source.AggregateId, out var list))
            {
                targets[source.AggregateId] = list = [];
            }

            list.Add(target);
        }

        return new AggregateSplits(sources, targets.ToDictionary(t => t.Key, t => t.Value.ToArray(), StringComparer.Ordinal));
    }

    /// <summary>The source of split target <paramref name="targetId"/>; null when it is not a split target.</summary>
    public PlayerAggregateDescriptor? SourceOf(string targetId) => _sources.GetValueOrDefault(targetId);

    /// <summary>The split targets of <paramref name="sourceId"/> in registration order; empty when it is not a split source.</summary>
    public IReadOnlyList<PlayerAggregateDescriptor> TargetsOf(string sourceId) =>
        _targets.TryGetValue(sourceId, out var targets) ? targets : [];
}
