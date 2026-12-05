using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;

namespace GameServer.TestKit;

/// <summary>A claim marker the handler reassigned (<c>ReassignClaimAsync</c> answered <see cref="ClaimReassignment.Reassigned"/>).</summary>
public sealed record RecordedReassignment(string Collection, string Key, string FromPlayerId, string ToPlayerId);

/// <summary>
/// The counterparty of the double (slice 028 FR-016): <see cref="WithCounterparty"/> plays the counterparty resolver's answer,
/// <see cref="SeedCounterparty{TState}"/> the counterparty's stored documents. The runner's context enforces every rule with the runner's
/// messages (declared counterparty touches, no document created, owners of a reassign, outbox players); the commit preview measures the
/// counterparty's writes like the runner (same size rule, never in the receipt).
/// </summary>
public sealed partial class CommandContextDouble
{
    private readonly Dictionary<string, object> _counterpartySeeds = new(StringComparer.Ordinal);
    private readonly List<RecordedWrite> _counterpartyWrites = [];
    private readonly List<RecordedReassignment> _reassignedClaims = [];
    private string? _counterpartyId;
    private CounterpartyView? _counterpartyView;
    private IReadOnlyDictionary<string, bool> _counterpartyProbed = NoProbes;

    /// <summary>
    /// The counterparty the command's resolver would name for this request (slice 028). The command must declare
    /// <see cref="CommandDescriptor.CounterpartyTouches"/>; the actor's own player is refused like the runner refuses it (<c>INTERNAL</c>).
    /// Without it the double runs like a request whose resolver answered null.
    /// </summary>
    public CommandContextDouble WithCounterparty(string playerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        if (_descriptor.CounterpartyTouches.Count == 0)
        {
            throw new ArgumentException(
                $"Command '{_descriptor.Operation}' declares no counterpartyTouches: it has no counterparty.", nameof(playerId));
        }

        return Configure(() => _counterpartyId = playerId);
    }

    /// <summary>
    /// The counterparty's stored state of an aggregate of <see cref="CommandDescriptor.CounterpartyTouches"/> (rev 1). An aggregate that is not
    /// seeded does not exist: <c>GetCounterparty</c> answers null and <c>SetCounterparty</c> throws the runner's message.
    /// </summary>
    public CommandContextDouble SeedCounterparty<TState>(string aggregateId, TState state)
        where TState : class
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentNullException.ThrowIfNull(state);
        var aggregate = CounterpartyAggregate(aggregateId);
        if (!aggregate.StateType.IsInstanceOfType(state))
        {
            throw new ArgumentException($"Aggregate '{aggregateId}' has state type {aggregate.StateType.Name}, not {state.GetType().Name}.", nameof(state));
        }

        return Configure(() => _counterpartySeeds[aggregateId] = state);
    }

    /// <summary>The counterparty's write buffer (first-<c>SetCounterparty</c> order, latest state); an unchanged state is no write.</summary>
    public IReadOnlyList<RecordedWrite> CounterpartyWrites => _counterpartyWrites;

    /// <summary>The claim markers the handler reassigned in this attempt, in call order.</summary>
    public IReadOnlyList<RecordedReassignment> ReassignedClaims => _reassignedClaims;

    public string? CounterpartyPlayerId => Inner.CounterpartyPlayerId;

    /// <summary>The latest state the handler set for the counterparty's <paramref name="aggregateId"/>, or null when it never set it.</summary>
    public TState? WrittenCounterparty<TState>(string aggregateId)
        where TState : class => (TState?)_counterpartyWrites.Find(w => w.AggregateId == aggregateId)?.State;

    public TState? GetCounterparty<TState>(string aggregateId)
        where TState : class => Surface.GetCounterparty<TState>(aggregateId);

    public void SetCounterparty<TState>(string aggregateId, TState state)
        where TState : class
    {
        var inner = Inner;
        Surface.SetCounterparty(aggregateId, state);
        if (!inner.TryGetCounterpartyState(aggregateId, out var json))
        {
            return;
        }

        var loaded = _counterpartyView!.Loaded[aggregateId];
        var index = _counterpartyWrites.FindIndex(w => w.AggregateId == aggregateId);
        if (!CommitRules.ChangesState(loaded, json))
        {
            if (index >= 0)
            {
                _counterpartyWrites.RemoveAt(index);
            }

            return;
        }

        var write = new RecordedWrite(aggregateId, AggregateDocumentSerializer.DeserializeState(json, loaded.Descriptor));
        if (index < 0)
        {
            _counterpartyWrites.Add(write);
        }
        else
        {
            _counterpartyWrites[index] = write;
        }
    }

    public async ValueTask<ClaimReassignment> ReassignClaimAsync(string collection, string claimKey, string expectedOwnerPlayerId, string newOwnerPlayerId)
    {
        var answer = await Surface.ReassignClaimAsync(collection, claimKey, expectedOwnerPlayerId, newOwnerPlayerId);
        if (answer == ClaimReassignment.Reassigned)
        {
            _reassignedClaims.Add(new RecordedReassignment(collection, claimKey, expectedOwnerPlayerId, newOwnerPlayerId));
        }

        return answer;
    }

    public void AddOutbox(string kind, object payload, string forPlayerId) => Surface.AddOutbox(kind, payload, forPlayerId);

    /// <summary>The counterparty view the runner would give this attempt: seeded documents at the code version, the rest absent.</summary>
    private CounterpartyView? CreateCounterpartyView(string actorPlayerId)
    {
        if (_counterpartyId is not { } counterpartyId)
        {
            return null;
        }

        if (string.Equals(counterpartyId, actorPlayerId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"The counterparty of '{_descriptor.Operation}' is the actor's own player: the runner refuses it with INTERNAL (slice 028 FR-003).");
        }

        var touches = _descriptor.CounterpartyTouches;
        var set = AggregateReadSet.Create(_registry.Splits, [.. touches.Select(CounterpartyAggregate)], counterpartyId, touches);
        var stored = new Dictionary<DocumentKey, StoredDocument>();
        foreach (var (aggregateId, state) in _counterpartySeeds)
        {
            var aggregate = _registry.Aggregates[aggregateId];
            var json = AggregateDocumentSerializer.SerializeState(state, aggregate);
            Add(stored, aggregate, counterpartyId, new SeededDocument(aggregate.SchemaVersion, SeededRev, (JsonObject)JsonNode.Parse(json)!, null));
        }

        StoredDocument?[] documents = [.. set.Keys.Select(key => stored.GetValueOrDefault(key))];
        _counterpartyProbed = set.Probes.ToDictionary(p => p.AggregateId, p => set.DocumentOf(p.AggregateId, documents) is not null, StringComparer.Ordinal);
        var loaded = set.Load(DocumentSerializer, documents).ToDictionary(a => a.Descriptor.AggregateId, StringComparer.Ordinal);
        _counterpartyView = new CounterpartyView(counterpartyId, touches, loaded);
        return _counterpartyView;
    }

    /// <summary>The runner's counterparty writes for the run so far (none without a counterparty).</summary>
    private IReadOnlyList<PlannedWrite> CounterpartyChanges()
    {
        var inner = Inner;
        if (_counterpartyView is not { } view)
        {
            return [];
        }

        return AggregateWritePlanner.Changes(new AggregateWriteInput(
            view.Touches,
            view.Loaded,
            _counterpartyProbed,
            id => inner.TryGetCounterpartyState(id, out var json) ? json : null,
            _registry.Splits,
            DocumentSerializer,
            _now));
    }

    private PlayerAggregateDescriptor CounterpartyAggregate(string aggregateId)
    {
        if (!_descriptor.CounterpartyTouches.Contains(aggregateId, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                $"Aggregate '{aggregateId}' is not declared in counterpartyTouches of '{_descriptor.Operation}' " +
                $"({string.Join(", ", _descriptor.CounterpartyTouches)}).",
                nameof(aggregateId));
        }

        return _registry.Aggregates.TryGetValue(aggregateId, out var aggregate)
            ? aggregate
            : throw new ArgumentException(
                $"Command '{_descriptor.Operation}' declares counterparty aggregate '{aggregateId}', but no given module registers it. " +
                "Fix: pass the module that registers it.",
                nameof(aggregateId));
    }
}
