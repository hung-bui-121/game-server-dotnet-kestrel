using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Platform;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;

namespace GameServer.TestKit;

/// <summary>
/// Stored documents of the double (slice 026 FR-070, FR-071): <see cref="SeedDocument"/> seeds an envelope as the store holds it (an older
/// schema version, a split source with or without carried entries), and the double loads Touches ∪ Reads through the runner's read set
/// and real serializer, so <c>Get</c>, <see cref="Presence"/> and the read failures equal the host's. The commit preview plans the runner's
/// writes with its write planner: the handler's changes with the carry rule, then the upgrade write-backs.
/// </summary>
public sealed partial class CommandContextDouble
{
    /// <summary>The real serializer (its read counters go to a meter of the kit's own, never a host's).</summary>
    private static readonly AggregateDocumentSerializer DocumentSerializer = new(new PlatformMetrics());

    private static readonly IReadOnlyDictionary<string, bool> NoProbes = new Dictionary<string, bool>(StringComparer.Ordinal);

    private readonly Dictionary<string, SeededDocument> _documents = new(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, bool> _probed = NoProbes;
    private AggregateSettings _aggregateSettings = new();

    /// <summary>
    /// A stored document of <paramref name="aggregateId"/> at <paramref name="schemaVersion"/> and <paramref name="rev"/> (at least 1)
    /// holding <paramref name="state"/> as stored (before any upgrader), with the carried entries <paramref name="splits"/> of a split
    /// source (<c>{"target": {"schemaVersion": n, "state": {…}}}</c>). Allowed for an aggregate of Touches ∪ Reads, for the split source of
    /// one of them and for a split target of a Touches source (the runner probes it). Loaded at freeze like the runner loads it: an older
    /// version runs its upgraders, an absent split target gets its split state, a document the runner cannot read throws the runner's
    /// exception at the first context call. Replaces a <see cref="Seed{TState}(string, TState)"/> of the same aggregate.
    /// </summary>
    public CommandContextDouble SeedDocument(string aggregateId, int schemaVersion, JsonObject state, long rev = SeededRev, JsonObject? splits = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(aggregateId);
        ArgumentOutOfRangeException.ThrowIfLessThan(schemaVersion, 1);
        ArgumentNullException.ThrowIfNull(state);
        ArgumentOutOfRangeException.ThrowIfLessThan(rev, SeededRev);
        var allowed = DocumentIds();
        if (!allowed.Contains(aggregateId, StringComparer.Ordinal))
        {
            throw new ArgumentException(
                $"Aggregate '{aggregateId}' is not read by '{Descriptor.Operation}'. SeedDocument takes an aggregate of Touches or Reads, the split " +
                $"source of one of them or a split target of a Touches source ({string.Join(", ", allowed)}).",
                nameof(aggregateId));
        }

        var document = new SeededDocument(schemaVersion, rev, (JsonObject)state.DeepClone(), (JsonObject?)splits?.DeepClone());
        return Configure(() =>
        {
            _seeds.Remove(aggregateId);
            _documents[aggregateId] = document;
        });
    }

    /// <summary>
    /// Section <c>GameServer:Aggregates</c> of the host (default: write-back on), for the write-backs <see cref="PreviewCommit(ICommandOutcome)"/>
    /// plans (FR-040).
    /// </summary>
    public CommandContextDouble WithAggregateSettings(AggregateSettings aggregates)
    {
        ArgumentNullException.ThrowIfNull(aggregates);
        return Configure(() => _aggregateSettings = aggregates);
    }

    /// <summary>The runner's answer (FR-051): whether the loaded document exists, its rev, and whether an absent state came from a split.</summary>
    public AggregatePresence Presence(string aggregateId) => Surface.Presence(aggregateId);

    /// <summary>The documents <see cref="SeedDocument"/> takes: Touches ∪ Reads of the bound, their split sources, the targets of Touches sources.</summary>
    private string[] DocumentIds()
    {
        var splits = _registry.Splits;
        var ids = new List<string>(_aggregates.Keys);
        ids.AddRange(_aggregates.Keys.Select(id => splits.SourceOf(id)?.AggregateId).OfType<string>());
        ids.AddRange(_descriptor.Touches.SelectMany(id => splits.TargetsOf(id)).Select(t => t.AggregateId));
        return [.. ids.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Touches ∪ Reads of the effective descriptor loaded through the runner's read set (hidden split sources, probes of the Touches
    /// sources' targets): seeded states as documents at the code version, seeded documents as given, the rest absent.
    /// </summary>
    private Dictionary<string, LoadedAggregate> LoadAggregates(string playerId)
    {
        var requested = Descriptor.Touches.Concat(Descriptor.Reads).Distinct(StringComparer.Ordinal).Select(id => _aggregates[id]).ToArray();
        var set = AggregateReadSet.Create(_registry.Splits, requested, playerId, Descriptor.Touches);
        var stored = new Dictionary<DocumentKey, StoredDocument>();
        foreach (var (aggregateId, seeded) in _seeds)
        {
            var aggregate = _aggregates[aggregateId];
            var json = AggregateDocumentSerializer.SerializeState(seeded.State, aggregate);
            Add(stored, aggregate, playerId, new SeededDocument(aggregate.SchemaVersion, seeded.Rev, (JsonObject)JsonNode.Parse(json)!, null));
        }

        foreach (var (aggregateId, document) in _documents)
        {
            Add(stored, _registry.Aggregates[aggregateId], playerId, document);
        }

        StoredDocument?[] documents = [.. set.Keys.Select(key => stored.GetValueOrDefault(key))];
        _probed = set.Probes.ToDictionary(p => p.AggregateId, p => set.DocumentOf(p.AggregateId, documents) is not null, StringComparer.Ordinal);
        return set.Load(DocumentSerializer, documents).ToDictionary(a => a.Descriptor.AggregateId, StringComparer.Ordinal);
    }

    private void Add(Dictionary<DocumentKey, StoredDocument> stored, PlayerAggregateDescriptor aggregate, string playerId, SeededDocument seeded)
    {
        var key = AggregateDocumentSerializer.KeyFor(aggregate, playerId);
        var content = new JsonObject
        {
            ["schemaVersion"] = seeded.SchemaVersion,
            ["rev"] = seeded.Rev,
            ["updatedAtUtc"] = AggregateDocumentSerializer.FormatTime(_now),
            ["state"] = seeded.State.DeepClone(),
        };
        if (seeded.Splits is not null)
        {
            content["splits"] = seeded.Splits.DeepClone();
        }

        stored[key] = new StoredDocument(key, content, handle: null);
    }

    /// <summary>
    /// The runner's write input for the run so far (forces the freeze): the effective Touches, the loaded set, the probes of a command
    /// (<paramref name="probes"/>; the account writer does not probe) and the states the handler set.
    /// </summary>
    private AggregateWriteInput WriteInput(bool probes)
    {
        var inner = Inner;
        return new AggregateWriteInput(
            Descriptor.Touches,
            _loaded!,
            probes ? _probed : NoProbes,
            id => inner.TryGetNewState(id, out var json) ? json : null,
            _registry.Splits,
            DocumentSerializer,
            _now);
    }

    private sealed record SeededDocument(int SchemaVersion, long Rev, JsonObject State, JsonObject? Splits);
}
