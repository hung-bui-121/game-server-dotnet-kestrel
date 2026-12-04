using GameServer.Commands;

namespace GameServer.Platform.Registry;

/// <summary>Startup rules of command scope resolvers (slice 024 FR-009, FR-010).</summary>
public sealed partial class ModuleRegistry
{
    /// <summary>
    /// The lines of a scoped command's <see cref="CommandRegistration.ScopeResolverType"/>: a non-abstract class implementing
    /// <c>ICommandScopeResolver&lt;RequestType&gt;</c>, whose constructor takes nothing that reaches the store (the query-handler rule:
    /// a scope is pure over the request and the config). A <c>ReplaceHandler</c> copy keeps the module's scope type, so checking the
    /// module's registration covers the replacement too.
    /// </summary>
    private static IEnumerable<string> ScopeResolverFaults(string owner, CommandRegistration command)
    {
        if (command.ScopeResolverType is not { } type)
        {
            yield break;
        }

        var operation = command.Descriptor.Operation;
        var expected = typeof(ICommandScopeResolver<>).MakeGenericType(command.RequestType);
        if (!type.IsClass || type.IsAbstract || !expected.IsAssignableFrom(type))
        {
            yield return
                $"[module {owner}] command '{operation}' is scoped by {type.FullName}, which does not implement " +
                $"ICommandScopeResolver<{command.RequestType.Name}> as a non-abstract class. Fix: scope the command with a class implementing " +
                $"ICommandScopeResolver<{command.RequestType.Name}> (.ScopedBy<T>(), slice 024).";
            yield break;
        }

        foreach (var (parameter, how) in ConstructorDependencies.Refused(type))
        {
            yield return
                $"[module {owner}] command '{operation}' scope resolver {type.Name} takes {ConstructorDependencies.Display(parameter.ParameterType)} " +
                $"'{parameter.Name}'{how}: a scope is computed from the request and the game config only, before the transaction. " +
                "Fix: inject only services that never reach the store (slice 024 FR-009).";
        }
    }
}
