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
        DocumentKey[] missing = [.. counterpartySet.Keys.Where((_, index) => own[index] is null)];
        return new LoadedCounterparty(new CounterpartyView(counterpartySet.PlayerId, bound.CounterpartyTouches, loaded), probed, missing);
    }

    /// <summary>
    /// Review r2 C1: a commit that moves a claim re-reads the counterparty documents its bundle read found missing, after it staged the
    /// move, and re-runs the command (<see cref="StaleReadException"/>, the runner's re-run signal) when one exists now.
    /// <para>
    /// Why. A handler may decide on the absence of a counterparty document (the identity take-over of an orphan mapping: the holder has
    /// no profile). A command never creates another player's document, so it cannot write the missing one, and neither store validates
    /// a read at commit: nothing of the commit conflicts with a writer that created the document after the bundle read. The claim marker
    /// is the only document both write, and it was read after the bundle read, so a creation that committed between the two reads left
    /// the marker as the claim read saw it.
    /// </para>
    /// <para>
    /// Guarantee. For a writer W that creates a missing counterparty document and writes the moved marker in the same transaction (the
    /// account creation: it rewrites its anchor mapping and inserts the profile), this commit and W are serialized. Call t2 the marker
    /// read, t4 the staging of its replace, t5 this re-read (t2 &lt; t4 &lt; t5).
    /// In memory and on the File store (a commit is atomic and checks the version of every written document): W committed before t2 →
    /// the re-read at t5 sees the document → re-run; W commits between t2 and this commit → the marker's version is not the one read at
    /// t2 → this commit conflicts and re-runs; W commits later → W conflicts on the marker and re-runs on the moved claim.
    /// On Couchbase (a staged write locks its document for other transactions; a transactional replace checks the CAS of its read;
    /// a transactional read returns the staged content of a transaction whose attempt record is committed, also before that
    /// transaction unstaged the document): staging at t4 succeeded, so the marker carried no write of W then. Either W staged the
    /// marker earlier and was past its commit point before t4 → the re-read at t5 returns W's document → re-run (with a read by
    /// <c>GetMulti</c> the replace takes its CAS at t4 and not at t2, which is why the re-read is after the staging and not after the
    /// marker read); or W stages the marker after t4 → W meets this transaction's staged write, waits, and re-runs on the moved claim.
    /// </para>
    /// <para>
    /// Not covered: a writer that creates the document without writing the marker (no document serializes the two), and a counterparty
    /// document that existed at the bundle read (the handler serializes on it by writing it, as the take-over writes the holder's
    /// profile). A commit without a claim move, and one whose counterparty documents all exist, read nothing more.
    /// </para>
    /// </summary>
    private static async Task EnsureMissingCounterpartyDocumentsAsync(ITransactionContext tx, LoadedCounterparty counterparty)
    {
        if (counterparty.Missing.Count == 0)
        {
            return;
        }

        var documents = await tx.GetManyAsync(counterparty.Missing);
        for (var i = 0; i < documents.Count; i++)
        {
            if (documents[i] is not null)
            {
                throw new StaleReadException(counterparty.Missing[i]);
            }
        }
    }

    /// <summary>The counterparty of one execution: its player id, or none.</summary>
    private sealed record ResolvedCounterparty(string? PlayerId)
    {
        public static ResolvedCounterparty None { get; } = new((string?)null);
    }

    /// <summary>
    /// The counterparty as loaded by one attempt, with the probes of its split sources and the keys of its read set the bundle read
    /// found missing.
    /// </summary>
    private sealed record LoadedCounterparty(CounterpartyView View, IReadOnlyDictionary<string, bool> Probed, IReadOnlyList<DocumentKey> Missing)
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
