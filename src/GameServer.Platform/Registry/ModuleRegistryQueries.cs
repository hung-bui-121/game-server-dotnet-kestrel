using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Errors;
using GameServer.Platform.Queries;
using GameServer.Queries;

namespace GameServer.Platform.Registry;

/// <summary>Read-only queries (slice 020, FG-048): the lookup by operation and the startup rules (FR-001, FR-021).</summary>
public sealed partial class ModuleRegistry
{
    private Dictionary<string, QueryRegistration>? _queries;

    public IReadOnlyDictionary<string, QueryRegistration> Queries => _queries ??= BuildQueries();

    public QueryRegistration GetQuery(string operation) =>
        Queries.TryGetValue(operation, out var registration)
            ? registration
            : throw new GameServerException(CoreErrorCodes.NotFound, $"Unknown query '{operation}'.");

    /// <summary>
    /// One line per fault: operation name, unique across commands and queries, profile Player, 1..<see cref="QueryDescriptor.MaxReads"/>
    /// distinct registered aggregates, only client-visible ones and 1..<see cref="QueryDescriptor.MaxOtherPlayersLimit"/> other players
    /// when another player may be read (FR-021), and a handler constructor that cannot reach the store (review r1 M2).
    /// </summary>
    private void ValidateQueries(List<string> errors)
    {
        var aggregates = _modules.SelectMany(m => m.Descriptor.Aggregates)
            .GroupBy(a => a.AggregateId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var commands = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            foreach (var command in module.Descriptor.Commands)
            {
                commands.TryAdd(command.Descriptor.Operation, module.Descriptor.Name);
            }
        }

        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var module in _modules)
        {
            var owner = module.Descriptor.Name;
            foreach (var query in module.Descriptor.Queries)
            {
                var d = query.Descriptor;
                if (!OperationPattern().IsMatch(d.Operation))
                {
                    errors.Add($"[module {owner}] query '{d.Operation}' has an invalid name. Fix: use '<module>.<query>' in lowercase.");
                }

                if (commands.TryGetValue(d.Operation, out var commandOwner))
                {
                    errors.Add(
                        $"[module {owner}] query '{d.Operation}' has the name of a command of module '{commandOwner}'. " +
                        "Fix: commands and queries share one operation namespace; rename the query (FR-001).");
                }

                if (!seen.TryAdd(d.Operation, owner))
                {
                    errors.Add($"[module {owner}] query '{d.Operation}' is already registered by module '{seen[d.Operation]}'. Fix: register each query once.");
                }

                errors.AddRange(QueryFaults(owner, query, aggregates));
            }
        }
    }

    /// <summary>
    /// The rules of one query on its own (shared with the test kit's double): profile Player, 1..<see cref="QueryDescriptor.MaxReads"/>
    /// distinct registered aggregates, only client-visible ones and 1..<see cref="QueryDescriptor.MaxOtherPlayersLimit"/> other players
    /// when another player may be read (FR-021), and a handler constructor that cannot reach the store (review r1 M2).
    /// </summary>
    internal static IEnumerable<string> QueryFaults(string owner, QueryRegistration query, IReadOnlyDictionary<string, PlayerAggregateDescriptor> aggregates)
    {
        var d = query.Descriptor;
        if (d.Profile != SecurityProfile.Player)
        {
            yield return $"[module {owner}] query '{d.Operation}' uses profile {d.Profile}. Fix: queries are Player only; GM reads use the GM API (FR-001).";
        }

        if (d.Reads.Count is < 1 or > QueryDescriptor.MaxReads || d.Reads.Distinct(StringComparer.Ordinal).Count() != d.Reads.Count)
        {
            yield return
                $"[module {owner}] query '{d.Operation}' reads {d.Reads.Count} aggregates. " +
                $"Fix: declare 1..{QueryDescriptor.MaxReads} distinct aggregates in Reads (FR-001).";
        }

        if (d.Target == QueryTarget.AnyPlayer && d.MaxOtherPlayers is < 1 or > QueryDescriptor.MaxOtherPlayersLimit)
        {
            yield return
                $"[module {owner}] query '{d.Operation}' may read {d.MaxOtherPlayers} other players per request. " +
                $"Fix: set maxOtherPlayers on the QueryDescriptor to 1..{QueryDescriptor.MaxOtherPlayersLimit}.";
        }

        foreach (var id in d.Reads.Distinct(StringComparer.Ordinal))
        {
            if (!aggregates.TryGetValue(id, out var aggregate))
            {
                yield return $"[module {owner}] query '{d.Operation}' reads unknown aggregate '{id}'. Fix: register the aggregate or fix Reads.";
            }
            else if (d.Target == QueryTarget.AnyPlayer && !aggregate.ClientVisible)
            {
                yield return
                    $"[module {owner}] query '{d.Operation}' may read any player but declares server-only aggregate '{id}'. " +
                    "Fix: read only client-visible aggregates of other players, or use QueryTarget.Self (FR-021).";
            }
        }

        foreach (var fault in QueryHandlerDependencies.Faults(owner, query))
        {
            yield return fault;
        }
    }

    private Dictionary<string, QueryRegistration> BuildQueries()
    {
        var result = new Dictionary<string, QueryRegistration>(StringComparer.Ordinal);
        foreach (var query in _modules.SelectMany(m => m.Descriptor.Queries))
        {
            result.TryAdd(query.Descriptor.Operation, query);
        }

        return result;
    }
}
