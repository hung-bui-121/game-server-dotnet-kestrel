using GameServer.Commands;

namespace GameServer.Platform.Registry;

/// <summary>Startup rules of commands with a counterparty (slice 028 FR-001, FR-002).</summary>
public sealed partial class ModuleRegistry
{
    /// <summary>The most aggregates of the counterparty a command may declare (FR-001).</summary>
    private const int MaxCounterpartyTouches = 2;

    /// <summary>
    /// One line per problem of a command's <see cref="CommandDescriptor.CounterpartyTouches"/> and
    /// <see cref="CommandRegistration.CounterpartyResolverType"/>: 0..2 distinct registered ids, Touches + counterparty touches within
    /// <see cref="CommandDescriptor.MaxTouches"/>, touches set exactly when a resolver is, not also scoped, no split target, a resolver class
    /// implementing <c>ICounterpartyResolver&lt;RequestType&gt;</c> whose constructor takes nothing that reaches the store. A
    /// <c>ReplaceHandler</c> copy keeps the module's resolver, so checking the module's registration covers the replacement too.
    /// </summary>
    private IEnumerable<string> CounterpartyFaults(string owner, CommandRegistration command, HashSet<string> aggregates)
    {
        var d = command.Descriptor;
        var touches = d.CounterpartyTouches;
        var resolver = command.CounterpartyResolverType;
        if (touches.Count == 0 && resolver is null)
        {
            yield break;
        }

        var prefix = $"[module {owner}] command '{d.Operation}'";
        if (touches.Count > MaxCounterpartyTouches || touches.Distinct(StringComparer.Ordinal).Count() != touches.Count)
        {
            yield return $"{prefix} declares {touches.Count} counterparty touches. Fix: declare 0..{MaxCounterpartyTouches} distinct aggregates in " +
                         "counterpartyTouches (slice 028 FR-001).";
        }

        if (d.Touches.Count + touches.Count > CommandDescriptor.MaxTouches)
        {
            yield return $"{prefix} touches {d.Touches.Count} aggregates and {touches.Count} of its counterparty. Fix: keep Touches + " +
                         $"counterpartyTouches within {CommandDescriptor.MaxTouches} (DAT-04, slice 028 FR-001).";
        }

        foreach (var id in touches.Where(id => !aggregates.Contains(id)))
        {
            yield return $"{prefix} references unknown counterparty aggregate '{id}'. Fix: register the aggregate or fix counterpartyTouches.";
        }

        foreach (var id in touches.Where(id => Splits.SourceOf(id) is not null))
        {
            yield return $"{prefix} declares counterparty aggregate '{id}', which is split from '{Splits.SourceOf(id)!.AggregateId}': a counterparty " +
                         "is never seeded from another aggregate. Fix: declare an aggregate that is not a split target (slice 028 FR-001).";
        }

        if (touches.Count > 0 && resolver is null)
        {
            yield return $"{prefix} declares counterpartyTouches without a counterparty resolver. Fix: register it with " +
                         ".WithCounterparty<TResolver>() or remove counterpartyTouches (slice 028 FR-001).";
        }

        if (resolver is null)
        {
            yield break;
        }

        if (touches.Count == 0)
        {
            yield return $"{prefix} has counterparty resolver {resolver.Name} but no counterpartyTouches. Fix: declare the counterparty's " +
                         "aggregates in the descriptor or remove .WithCounterparty (slice 028 FR-001).";
        }

        if (command.ScopeResolverType is not null)
        {
            yield return $"{prefix} is scoped by {command.ScopeResolverType.Name} and has counterparty resolver {resolver.Name}. Fix: a command is " +
                         "scoped (.ScopedBy) or has a counterparty (.WithCounterparty), not both (slice 028 FR-001).";
        }

        var expected = typeof(ICounterpartyResolver<>).MakeGenericType(command.RequestType);
        if (!resolver.IsClass || resolver.IsAbstract || !expected.IsAssignableFrom(resolver))
        {
            yield return $"{prefix} has counterparty resolver {resolver.FullName}, which does not implement " +
                         $"ICounterpartyResolver<{command.RequestType.Name}> as a non-abstract class. Fix: register a class implementing " +
                         $"ICounterpartyResolver<{command.RequestType.Name}> (.WithCounterparty<T>(), slice 028 FR-002).";
            yield break;
        }

        foreach (var (parameter, how) in ConstructorDependencies.Refused(resolver))
        {
            yield return $"{prefix} counterparty resolver {resolver.Name} takes {ConstructorDependencies.Display(parameter.ParameterType)} " +
                         $"'{parameter.Name}'{how}: a counterparty is named from the request only, before the transaction. " +
                         "Fix: inject only services that never reach the store (slice 028 FR-002).";
        }
    }
}
