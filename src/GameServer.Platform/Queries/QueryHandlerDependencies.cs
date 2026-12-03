using GameServer.Platform.Aggregates;
using GameServer.Platform.Analytics;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Privacy;
using GameServer.Queries;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Queries;

/// <summary>
/// Startup rule on query handler constructors (slice 020 review r1 M2): a handler is created from the root provider, so a store,
/// reader, writer, runner or the provider itself in its constructor would bypass the declared reads, the target rule, the hidden
/// members and "no writes". A parameter whose concrete class reaches one through its own constructors is refused too, and so is a
/// wrapper whose type argument or element type reaches one (<c>IEnumerable&lt;T&gt;</c>, <c>Lazy&lt;T&gt;</c>, <c>Func&lt;T&gt;</c>, arrays:
/// review r2 m2); an interface the module implements itself cannot be followed before DI exists (documented).
/// </summary>
internal static class QueryHandlerDependencies
{
    /// <summary>How deep concrete constructor parameters are followed.</summary>
    private const int MaxDepth = 4;

    /// <summary>Generic types whose type argument is a name, not a resolved service: <c>ILogger&lt;THandler&gt;</c> is not followed.</summary>
    private static readonly Type[] CategoryOnly = [typeof(ILogger<>)];

    /// <summary>Services that reach the store, write, or resolve anything else: a parameter assignable to one is refused.</summary>
    private static readonly Type[] Forbidden =
    [
        typeof(ITransactionalDocumentStore),
        typeof(IKeyValueStore),
        typeof(IPagedQueryStore),
        typeof(IMaintenanceQueryStore),
        typeof(IAuditedStore),
        typeof(IStoreProvisioner),
        typeof(IStoreInitializer),
        typeof(IRawStoreAccess),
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

            var how = reached == parameter.ParameterType
                ? string.Empty
                : TypeArguments(parameter.ParameterType).Any(argument => Reaches(argument, 1, []) is not null)
                    ? $", whose {(parameter.ParameterType.IsArray ? "element type" : "type argument")} reaches {Display(reached)}"
                    : $", which reaches {Display(reached)} through its constructor";
            yield return
                $"[module {owner}] query '{query.Descriptor.Operation}' handler {handler.Name} takes {Display(parameter.ParameterType)} " +
                $"'{parameter.Name}'{how}: a query reads only through IQueryContext (declared reads, target rule, hidden members, no writes). " +
                "Fix: read through the context; inject only services that never reach the store (review r1 M2).";
        }
    }

    /// <summary>
    /// The forbidden type <paramref name="type"/> is, or reaches through its type arguments, element type or concrete constructor
    /// parameters; null when none.
    /// </summary>
    private static Type? Reaches(Type type, int depth, HashSet<Type> visited)
    {
        if (Forbidden.FirstOrDefault(f => f.IsAssignableFrom(type)) is { } direct)
        {
            return depth == 0 ? type : direct;
        }

        if (depth >= MaxDepth || !visited.Add(type))
        {
            return null;
        }

        return TypeArguments(type).Concat(ConstructorParameters(type))
            .Select(next => Reaches(next, depth + 1, visited))
            .FirstOrDefault(found => found is not null);
    }

    /// <summary>What a wrapper resolves: the element type of an array, the type arguments of a generic type (not a logger category).</summary>
    private static Type[] TypeArguments(Type type)
    {
        if (type.IsArray)
        {
            return [type.GetElementType()!];
        }

        return type.IsGenericType && !CategoryOnly.Contains(type.GetGenericTypeDefinition()) ? type.GetGenericArguments() : [];
    }

    /// <summary>The constructor parameter types of a concrete class of the game or the framework; BCL and Microsoft types are not followed.</summary>
    private static IEnumerable<Type> ConstructorParameters(Type type) =>
        !type.IsClass || type.IsAbstract || IsRuntimeType(type)
            ? []
            : type.GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType);

    /// <summary>A type as C# writes it: <c>IEnumerable&lt;IKeyValueStore&gt;</c>, <c>IKeyValueStore[]</c>.</summary>
    private static string Display(Type type)
    {
        if (type.IsArray)
        {
            return $"{Display(type.GetElementType()!)}[]";
        }

        if (!type.IsGenericType)
        {
            return type.Name;
        }

        var tick = type.Name.IndexOf('`', StringComparison.Ordinal);
        var name = tick < 0 ? type.Name : type.Name[..tick];
        return $"{name}<{string.Join(", ", type.GetGenericArguments().Select(Display))}>";
    }

    /// <summary>BCL and Microsoft.Extensions types are not followed (options, loggers, clocks).</summary>
    private static bool IsRuntimeType(Type type) =>
        type.Assembly.GetName().Name is { } name &&
        (name.StartsWith("System", StringComparison.Ordinal) || name.StartsWith("Microsoft", StringComparison.Ordinal) || name == "mscorlib");
}
