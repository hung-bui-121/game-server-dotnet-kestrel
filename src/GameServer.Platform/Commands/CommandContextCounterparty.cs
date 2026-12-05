using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Commands;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Commands;

/// <summary>The counterparty of one execution as loaded for an attempt (slice 028 FR-004): its id, declared aggregates and loaded documents.</summary>
/// <param name="PlayerId">The player the counterparty resolver named.</param>
/// <param name="Touches">The command's <see cref="CommandDescriptor.CounterpartyTouches"/>.</param>
/// <param name="Loaded">The counterparty's loaded aggregates (never the actor's dictionary).</param>
internal sealed record CounterpartyView(string PlayerId, IReadOnlyList<string> Touches, IReadOnlyDictionary<string, LoadedAggregate> Loaded);

/// <summary>A claim marker replace staged by <see cref="CommandContext.ReassignClaimAsync"/>: the marker read in the attempt and its new content.</summary>
internal sealed record StagedReassignment(StoredDocument Existing, JsonObject Replacement, string FromPlayerId, string ToPlayerId);

/// <summary>
/// The counterparty surface of <see cref="CommandContext"/> (slice 028, FG-047 a, b, d): the counterparty's aggregates, claim reassign and
/// outbox entries about the counterparty. The runner reads the counterparty's documents with the actor's and stages what this records
/// right after the actor's writes.
/// </summary>
internal sealed partial class CommandContext
{
    private readonly CounterpartyView? _counterparty;
    // Created on first use (review r1 nit): a one-player command allocates nothing for the counterparty surface.
    private Dictionary<string, byte[]>? _counterpartyStates;
    private Dictionary<DocumentKey, StagedReassignment>? _reassigned;

    public string? CounterpartyPlayerId => _counterparty?.PlayerId;

    /// <summary>The marker replaces staged by <see cref="ReassignClaimAsync"/>, in call order.</summary>
    public IReadOnlyCollection<StagedReassignment> Reassignments => _reassigned is null ? [] : _reassigned.Values;

    /// <summary>The claim keys a receipt lists: the inserted markers, then the reassigned ones (the runner and the test kit alike).</summary>
    public IEnumerable<DocumentKey> ReceiptClaimKeys => _reassigned is null ? _claims.Keys : _claims.Keys.Concat(_reassigned.Keys);

    public TState? GetCounterparty<TState>(string aggregateId)
        where TState : class
    {
        var loaded = GetCounterpartyLoaded<TState>(aggregateId, "accessed", "DAT-11");
        if (!loaded.Exists)
        {
            return null;
        }

        var json = _counterpartyStates is not null && _counterpartyStates.TryGetValue(aggregateId, out var changed) ? changed : loaded.StateJson;
        return (TState)AggregateDocumentSerializer.DeserializeState(json, loaded.Descriptor);
    }

    public void SetCounterparty<TState>(string aggregateId, TState state)
        where TState : class
    {
        ArgumentNullException.ThrowIfNull(state);
        var loaded = GetCounterpartyLoaded<TState>(aggregateId, "wrote", "DAT-09");
        if (!loaded.Exists)
        {
            throw new InvalidOperationException(
                $"Command '{_descriptor.Operation}' wrote counterparty aggregate '{aggregateId}', which does not exist for the counterparty: a command " +
                "never creates another player's data. Fix: write it only when GetCounterparty returned a state (slice 028 FR-005).");
        }

        _counterpartyStates ??= new Dictionary<string, byte[]>(StringComparer.Ordinal);
        _counterpartyStates[aggregateId] = AggregateDocumentSerializer.SerializeState(state, loaded.Descriptor);
    }

    /// <summary>New serialized state of a counterparty aggregate if the handler called <see cref="SetCounterparty{TState}"/>.</summary>
    public bool TryGetCounterpartyState(string aggregateId, out byte[] json)
    {
        json = null!;
        return _counterpartyStates is not null && _counterpartyStates.TryGetValue(aggregateId, out json!);
    }

    public async ValueTask<ClaimReassignment> ReassignClaimAsync(string collection, string claimKey, string expectedOwnerPlayerId, string newOwnerPlayerId)
    {
        var key = ClaimKeyFor(collection, claimKey);
        if (!IsParty(expectedOwnerPlayerId) || !IsParty(newOwnerPlayerId) || string.Equals(expectedOwnerPlayerId, newOwnerPlayerId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Command '{_descriptor.Operation}' reassigned claim '{key}': the expected and the new owner must be the actor's player and the " +
                "counterparty, one each (slice 028 FR-010).");
        }

        EnsureOneOperation(key);
        EnsureMarkerBudget();
        if (await ReadMarkerAsync(key) is not { } marker)
        {
            return ClaimReassignment.Missing;
        }

        var owner = marker.Content["playerId"] is JsonValue value && value.TryGetValue<string>(out var playerId) ? playerId : null;
        if (!string.Equals(owner, expectedOwnerPlayerId, StringComparison.Ordinal))
        {
            return string.Equals(owner, newOwnerPlayerId, StringComparison.Ordinal) ? ClaimReassignment.AlreadyNewOwner : ClaimReassignment.OtherOwner;
        }

        // Every other field stays (attributes, a login mapping's linkedAtUtc): only the owner, the receipt and the time of the move change.
        var replacement = (JsonObject)marker.Content.DeepClone();
        replacement["playerId"] = newOwnerPlayerId;
        replacement["receiptId"] = _receiptId;
        replacement["reassignedAtUtc"] = AggregateDocumentSerializer.FormatTime(Now);
        (_reassigned ??= [])[key] = new StagedReassignment(marker, replacement, expectedOwnerPlayerId, newOwnerPlayerId);
        return ClaimReassignment.Reassigned;
    }

    public void AddOutbox(string kind, object payload, string forPlayerId)
    {
        if (string.Equals(forPlayerId, Actor.PlayerId, StringComparison.Ordinal))
        {
            // The actor's own player: the entry is the one AddOutbox(kind, payload) adds (receipts keep their bytes).
            AddOutbox(kind, payload);
            return;
        }

        if (_counterparty is null || !string.Equals(forPlayerId, _counterparty.PlayerId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Command '{_descriptor.Operation}' added an outbox entry of kind '{kind}' for a player that is neither the actor's player nor the " +
                "command's counterparty (slice 028 FR-014).");
        }

        var node = JsonSerializer.SerializeToNode(payload, payload.GetType(), GameServerJson.Options);
        _outbox.Add(new OutboxEntry($"{_receiptId}:{_outbox.Count}", kind, node) { PlayerId = forPlayerId });
    }

    /// <summary>One claim operation (insert or reassign) per key per command (slice 028 edge case).</summary>
    private void EnsureOneOperation(DocumentKey key)
    {
        if ((_reassigned is not null && _reassigned.ContainsKey(key)) || _claims.ContainsKey(key))
        {
            throw new InvalidOperationException(
                $"Command '{_descriptor.Operation}' used claim '{key}' twice: one claim operation (TryClaimAsync or ReassignClaimAsync) per key per command.");
        }
    }

    private bool IsParty(string? playerId) =>
        !string.IsNullOrEmpty(playerId)
        && (string.Equals(playerId, Actor.PlayerId, StringComparison.Ordinal) || string.Equals(playerId, _counterparty?.PlayerId, StringComparison.Ordinal));

    private LoadedAggregate GetCounterpartyLoaded<TState>(string aggregateId, string verb, string rule)
    {
        if (_counterparty is null)
        {
            throw new InvalidOperationException(
                $"Command '{_descriptor.Operation}' {verb} counterparty aggregate '{aggregateId}' in an execution without a counterparty: its counterparty " +
                "resolver named no player. Fix: check CounterpartyPlayerId before using the counterparty (slice 028).");
        }

        if (!_counterparty.Loaded.TryGetValue(aggregateId, out var loaded))
        {
            throw new InvalidOperationException(
                $"Command '{_descriptor.Operation}' {verb} counterparty aggregate '{aggregateId}' which is not declared in CounterpartyTouches ({rule}).");
        }

        if (!typeof(TState).IsAssignableFrom(loaded.Descriptor.StateType))
        {
            throw new InvalidOperationException(
                $"Aggregate '{aggregateId}' has state type {loaded.Descriptor.StateType.Name}, not {typeof(TState).Name}.");
        }

        return loaded;
    }
}
