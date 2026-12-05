using GameServer.Aggregates;
using GameServer.Platform.Aggregates;

namespace GameServer.Platform.Registry;

/// <summary>Aggregate split declarations (slice 026, FG-062): startup rules and the resolved plan.</summary>
public sealed partial class ModuleRegistry
{
    private AggregateSplits? _splits;

    /// <summary>The split plan (target → source, source → targets); empty for a game without <c>SplitFrom</c>. Valid after startup validation.</summary>
    internal AggregateSplits Splits => _splits ??= AggregateSplits.Build(_modules.SelectMany(m => m.Descriptor.Aggregates));

    /// <summary>The startup lines of the split declarations alone (FR-003, FR-004), for the kit's split preview (FR-072).</summary>
    internal IReadOnlyList<string> SplitErrors()
    {
        var errors = new List<string>();
        ValidateSplits(errors);
        return errors;
    }

    /// <summary>
    /// FR-003, FR-004: one line per problem of a <see cref="PlayerAggregateDescriptor.SplitFrom"/> declaration. Runs after the per-aggregate
    /// rules, on the first registration of each id.
    /// </summary>
    private void ValidateSplits(List<string> errors)
    {
        var byId = new Dictionary<string, (PlayerAggregateDescriptor Aggregate, string Owner)>(StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            foreach (var aggregate in module.Descriptor.Aggregates)
            {
                byId.TryAdd(aggregate.AggregateId, (aggregate, module.Descriptor.Name));
            }
        }

        foreach (var (target, owner) in byId.Values)
        {
            if (target.SplitFrom is not { } split)
            {
                continue;
            }

            foreach (var problem in SplitProblems(target, split, byId))
            {
                errors.Add($"[module {owner}] aggregate '{target.AggregateId}' split from '{split.SourceAggregateId}' {problem} (FG-062).");
            }
        }
    }

    private static IEnumerable<string> SplitProblems(
        PlayerAggregateDescriptor target,
        AggregateSplit split,
        Dictionary<string, (PlayerAggregateDescriptor Aggregate, string Owner)> byId)
    {
        if (split.InitialState is null)
        {
            yield return "has no InitialState. Fix: pass the function that builds the target state from the source state";
        }

        if (split.InitialSchemaVersion < 1 || split.InitialSchemaVersion > target.SchemaVersion)
        {
            yield return $"has InitialSchemaVersion {split.InitialSchemaVersion}; it must be between 1 and the target's schemaVersion " +
                         $"{target.SchemaVersion}. Fix: set the target version InitialState returns";
        }

        if (string.Equals(target.AggregateId, RequiredProfileAggregate, StringComparison.Ordinal))
        {
            yield return $"is on the required '{RequiredProfileAggregate}' aggregate, which the login and the purge read alone. " +
                         $"Fix: keep that data in '{RequiredProfileAggregate}' or split another aggregate";
            yield break;
        }

        if (string.Equals(split.SourceAggregateId, target.AggregateId, StringComparison.Ordinal))
        {
            yield return "is split from itself. Fix: name the aggregate the moved part comes from";
            yield break;
        }

        if (!byId.TryGetValue(split.SourceAggregateId ?? string.Empty, out var source))
        {
            yield return "names a source that is not registered. Fix: register the source aggregate or correct SplitFrom.SourceAggregateId";
            yield break;
        }

        if (string.Equals(split.SourceAggregateId, RequiredProfileAggregate, StringComparison.Ordinal))
        {
            yield return $"uses the required '{RequiredProfileAggregate}' aggregate as source, which the login and the purge read alone. " +
                         $"Fix: keep that data in '{RequiredProfileAggregate}' or split another aggregate";
            yield break;
        }

        if (split.SourceSchemaVersion < 1 || split.SourceSchemaVersion >= source.Aggregate.SchemaVersion)
        {
            yield return $"has SourceSchemaVersion {split.SourceSchemaVersion}; it must be at least 1 and below the source's schemaVersion " +
                         $"{source.Aggregate.SchemaVersion}. Fix: set the last source version that still holds the moved part and bump the " +
                         "source past it with an upgrader that drops the part";
        }

        // One line per chain, on the downstream declaration: its source is itself a split target.
        if (source.Aggregate.SplitFrom is { } upstream)
        {
            yield return $"is chained: '{split.SourceAggregateId}' is itself split from '{upstream.SourceAggregateId}'. " +
                         "Fix: split from the original aggregate; chained splits are not supported";
        }
    }
}
