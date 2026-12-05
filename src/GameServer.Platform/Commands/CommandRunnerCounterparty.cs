using System.Text.RegularExpressions;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Commands;

/// <summary>
/// The counterparty of a command (slice 028, FG-047 a): resolved once per execution beside the scope, read in the same bundle read as the
/// actor's aggregates (after them, before the receipt), written with the same rules right after the actor's writes. The receipt stores no
/// counterparty id and no counterparty aggregate; the counterparty is not leased and not checked by the command guards.
/// </summary>
public sealed partial class CommandRunner
{
    /// <summary>
    /// The counterparty of this execution (slice 028 FR-003): the resolver is created from DI and called with the request, outside any
    /// transaction. A <see cref="GameServerException"/> it throws is answered as is; any other exception, the actor's own player id or a value
    /// that is not a player id is a module bug: one Error line here and <c>INTERNAL</c> marked as reported, before anything is read.
    /// </summary>
    private ResolvedCounterparty ResolveCounterparty(GameServer.Commands.CommandRegistration registration, CommandInvocation invocation, string playerId)
    {
        var resolverType = registration.CounterpartyResolverType!;
        var operation = registration.Descriptor.Operation;
        string? counterpartyId;
        try
        {
            var resolver = ActivatorUtilities.CreateInstance(services, resolverType);
            counterpartyId = registration.ResolveCounterparty(resolver, invocation.Request);
        }
        catch (Exception ex) when (ex is not GameServerException and not OperationCanceledException)
        {
            // The exception type only: a message may carry request content (API-04).
            throw CounterpartyFault(operation, resolverType, $"threw {ex.GetType().FullName}");
        }

        if (counterpartyId is null)
        {
            return ResolvedCounterparty.None;
        }

        if (string.Equals(counterpartyId, playerId, StringComparison.Ordinal))
        {
            throw CounterpartyFault(operation, resolverType, "named the actor's own player");
        }

        return CounterpartyIds.IsPlayerId(counterpartyId)
            ? new ResolvedCounterparty(counterpartyId)
            : throw CounterpartyFault(operation, resolverType, "returned a value that is not a player id");
    }

    private GameServerException CounterpartyFault(string operation, Type resolverType, string problem)
    {
        _commandLog.LogError(
            "Command {Operation} refused with INTERNAL: counterparty resolver {Resolver} {Problem}. Nothing was read or written. " +
            "Fix: return the other player's id or null from ICounterpartyResolver.Resolve (slice 028 FR-003).",
            operation,
            resolverType.FullName,
            problem);
        return ReportedFailure.Mark(new GameServerException(
            CoreErrorCodes.Internal,
            $"Counterparty resolver {resolverType.Name} of {operation} {problem}."));
    }

    /// <summary>
    /// The counterparty's read set: its <see cref="GameServer.Commands.CommandDescriptor.CounterpartyTouches"/> (never split targets, a startup
    /// rule) and the probes of the split sources among them, so a written source keeps the carry rule of slice 026.
    /// </summary>
    private AggregateReadSet CounterpartySet(GameServer.Commands.CommandDescriptor bound, string counterpartyId) =>
        AggregateReadSet.Create(registry.Splits, [.. bound.CounterpartyTouches.Select(registry.GetAggregate)], counterpartyId, bound.CounterpartyTouches);

    /// <summary>The counterparty part of an attempt's bundle read (after the actor's keys) loaded into its own dictionary (FR-004).</summary>
    private LoadedCounterparty LoadCounterparty(
        GameServer.Commands.CommandDescriptor bound,
        AggregateReadSet actorSet,
        AggregateReadSet counterpartySet,
        IReadOnlyList<StoredDocument?> documents)
    {
        StoredDocument?[] own = [.. documents.Skip(actorSet.Keys.Count).Take(counterpartySet.Keys.Count)];
        var loaded = counterpartySet.Load(serializer, own).ToDictionary(a => a.Descriptor.AggregateId, StringComparer.Ordinal);
        var probed = counterpartySet.Probes.ToDictionary(
            p => p.AggregateId,
            p => counterpartySet.DocumentOf(p.AggregateId, own) is not null,
            StringComparer.Ordinal);
        return new LoadedCounterparty(new CounterpartyView(counterpartySet.PlayerId, bound.CounterpartyTouches, loaded), probed);
    }

    /// <summary>The counterparty of one execution: its player id, or none.</summary>
    private sealed record ResolvedCounterparty(string? PlayerId)
    {
        public static ResolvedCounterparty None { get; } = new((string?)null);
    }

    /// <summary>The counterparty as loaded by one attempt, with the probes of its split sources.</summary>
    private sealed record LoadedCounterparty(CounterpartyView View, IReadOnlyDictionary<string, bool> Probed)
    {
        /// <summary>The write planner's input for the counterparty's changes (the handler's <c>SetCounterparty</c> states).</summary>
        public AggregateWriteInput WriteInput(CommandContext context, AggregateSplits splits, AggregateDocumentSerializer serializer, DateTimeOffset now) =>
            new(View.Touches, View.Loaded, Probed, id => context.TryGetCounterpartyState(id, out var json) ? json : null, splits, serializer, now);
    }
}

/// <summary>The player id shape a counterparty resolver must return (the GM route rule, <c>^[A-Za-z0-9_-]{1,64}$</c>).</summary>
internal static partial class CounterpartyIds
{
    public static bool IsPlayerId(string value) => PlayerIdPattern().IsMatch(value);

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex PlayerIdPattern();
}
