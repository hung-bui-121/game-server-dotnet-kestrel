using GameServer.Platform.Aggregates;
using GameServer.Platform.Analytics;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Privacy;
using GameServer.Queries;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.Platform.Queries;

/// <summary>
/// Startup rule on query handler constructors (slice 020 review r1 M2): a handler is created from the root provider, so a store,
/// reader, writer, runner or the provider itself in its constructor would bypass the declared reads, the target rule, the hidden
/// members and "no writes". A parameter whose concrete class reaches one through its own constructors is refused too; an interface the
/// module implements itself cannot be followed before DI exists (documented).
/// </summary>
internal static class QueryHandlerDependencies
{
    /// <summary>How deep concrete constructor parameters are followed.</summary>
    private const int MaxDepth = 4;

    /// <summary>Services that reach the store, write, or resolve anything else: a parameter assignable to one is refused.</summary>
    private static readonly Type[] Forbidden =
    [
        typeof(ITransactionalDocumentStore),
        typeof(IKeyValueStore),
        typeof(IPagedQueryStore),
        typeof(IMaintenanceQueryStore),
        typeof(IAuditedStore),
        typeof(IStoreProvisioner),
        typeof(ClaimStore),
        typeof(ReceiptReader),
        typeof(PlayerSnapshotReader),
        typeof(IPlayerAggregateWriter),
        typeof(IAccountWriter),
        typeof(IAccountPurgeWriter),
        typeof(ICommandRunner),
        typeof(IQueryRunner),
        typeof(IOutboxRelay),
        typeof(IAnalyticsSink),
        typeof(IAnalyticsEmitter),
        typeof(IServiceProvider),
        typeof(IServiceScopeFactory),
    ];

    /// <summary>One line per refused constructor parameter of the handler of <paramref name="query"/>.</summary>
    public static IEnumerable<string> Faults(string owner, QueryRegistration query)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(query);
        var handler = query.HandlerType;
        foreach (var parameter in handler.GetConstructors().SelectMany(c => c.GetParameters()))
        {
            var reached = Reaches(parameter.ParameterType, 0, []);
            if (reached is null)
            {
                continue;
            }

            var how = reached == parameter.ParameterType ? string.Empty : $", which reaches {reached.Name} through its constructor";
            yield return
                $"[module {owner}] query '{query.Descriptor.Operation}' handler {handler.Name} takes {parameter.ParameterType.Name} " +
                $"'{parameter.Name}'{how}: a query reads only through IQueryContext (declared reads, target rule, hidden members, no writes). " +
                "Fix: read through the context; inject only services that never reach the store (review r1 M2).";
        }
    }

    /// <summary>The forbidden type <paramref name="type"/> is or reaches through concrete constructor parameters; null when none.</summary>
    private static Type? Reaches(Type type, int depth, HashSet<Type> visited)
    {
        if (Forbidden.FirstOrDefault(f => f.IsAssignableFrom(type)) is { } direct)
        {
            return depth == 0 ? type : direct;
        }

        if (depth >= MaxDepth || !type.IsClass || type.IsAbstract || IsRuntimeType(type) || !visited.Add(type))
        {
            return null;
        }

        return type.GetConstructors()
            .SelectMany(c => c.GetParameters())
            .Select(p => Reaches(p.ParameterType, depth + 1, visited))
            .FirstOrDefault(found => found is not null);
    }

    /// <summary>BCL and Microsoft.Extensions types are not followed (options, loggers, clocks).</summary>
    private static bool IsRuntimeType(Type type) =>
        type.Assembly.GetName().Name is { } name &&
        (name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft", StringComparison.Ordinal) || name == "mscorlib");
}
