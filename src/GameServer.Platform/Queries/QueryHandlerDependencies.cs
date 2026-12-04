using GameServer.Platform.Registry;
using GameServer.Queries;

namespace GameServer.Platform.Queries;

/// <summary>
/// Startup rule on query handler constructors (slice 020 review r1 M2): a handler is created from the root provider, so a store,
/// reader, writer, runner or the provider itself in its constructor would bypass the declared reads, the target rule, the hidden
/// members and "no writes". The walk (wrappers, concrete constructor parameters; review r2 m2) is <see cref="ConstructorDependencies"/>,
/// shared with the command scope resolvers of slice 024.
/// </summary>
internal static class QueryHandlerDependencies
{
    /// <summary>One line per refused constructor parameter of the handler of <paramref name="query"/>.</summary>
    public static IEnumerable<string> Faults(string owner, QueryRegistration query)
    {
        ArgumentNullException.ThrowIfNull(owner);
        ArgumentNullException.ThrowIfNull(query);
        var handler = query.HandlerType;
        foreach (var (parameter, how) in ConstructorDependencies.Refused(handler))
        {
            yield return
                $"[module {owner}] query '{query.Descriptor.Operation}' handler {handler.Name} takes " +
                $"{ConstructorDependencies.Display(parameter.ParameterType)} '{parameter.Name}'{how}: a query reads only through IQueryContext " +
                "(declared reads, target rule, hidden members, no writes). Fix: read through the context; inject only services that never " +
                "reach the store (review r1 M2).";
        }
    }
}
