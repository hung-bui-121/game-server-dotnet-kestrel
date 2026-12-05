using System.Diagnostics.CodeAnalysis;
using GameServer.Aggregates;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Aggregates;

/// <summary>
/// The documents one read of a player's aggregates needs (slice 026 FR-013, FR-020), and their load: the requested aggregates' keys in
/// request order, then the source key of each requested split target whose source is not requested (a hidden read: loaded for the split
/// only, never returned), then the probe keys (split targets of the given sources that are not requested: existence only, for the carry
/// rule of a writer). Every reader of player aggregates loads through it, so a split target is never read without its source. For a game
/// without a split the keys are exactly the requested ones.
/// </summary>
internal sealed class AggregateReadSet
{
    /// <summary>
    /// Expiration of the read-only transaction of <see cref="ReadAsync"/> (026 review r1 M1). It stages nothing, so it never waits on a
    /// write-write conflict; the bound only stops a store that keeps failing the attempt.
    /// </summary>
    private static readonly TransactionRunOptions ConsistentRead = new(TimeSpan.FromSeconds(10));

    private readonly AggregateSplits _splits;
    private readonly PlayerAggregateDescriptor[] _requested;
    private readonly Dictionary<string, int> _positions;
    private readonly SplitPair[] _splitPairs;

    private AggregateReadSet(
        AggregateSplits splits,
        PlayerAggregateDescriptor[] requested,
        string playerId,
        DocumentKey[] keys,
        Dictionary<string, int> positions,
        PlayerAggregateDescriptor[] probes,
        SplitPair[] splitPairs)
    {
        _splits = splits;
        _requested = requested;
        PlayerId = playerId;
        Keys = keys;
        _positions = positions;
        Probes = probes;
        _splitPairs = splitPairs;
    }

    public string PlayerId { get; }

    public IReadOnlyList<PlayerAggregateDescriptor> Requested => _requested;

    /// <summary>The keys to read in one call, in order: requested, hidden sources, probes. A caller may append its own keys after them.</summary>
    public IReadOnlyList<DocumentKey> Keys { get; }

    /// <summary>Split targets read for existence only (FR-020).</summary>
    public IReadOnlyList<PlayerAggregateDescriptor> Probes { get; }

    /// <param name="splits">The game's split plan.</param>
    /// <param name="requested">The aggregates to load, in the order the caller wants them back; duplicates are not allowed.</param>
    /// <param name="playerId">The player.</param>
    /// <param name="probeTargetsOf">Split sources the caller may write: their targets that are not requested are probed (the runner's Touches).</param>
    public static AggregateReadSet Create(
        AggregateSplits splits,
        IReadOnlyList<PlayerAggregateDescriptor> requested,
        string playerId,
        IEnumerable<string>? probeTargetsOf = null)
    {
        ArgumentNullException.ThrowIfNull(splits);
        ArgumentNullException.ThrowIfNull(requested);
        var aggregates = requested.ToArray();
        var keys = new List<DocumentKey>(aggregates.Length);
        var positions = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var aggregate in aggregates)
        {
            positions.Add(aggregate.AggregateId, keys.Count);
            keys.Add(AggregateDocumentSerializer.KeyFor(aggregate, playerId));
        }

        PlayerAggregateDescriptor[] probes = [];
        SplitPair[] pairs = [];
        if (!splits.IsEmpty)
        {
            var requestedPairs = new List<SplitPair>();
            foreach (var aggregate in aggregates)
            {
                if (splits.SourceOf(aggregate.AggregateId) is not { } source)
                {
                    continue;
                }

                if (positions.TryAdd(source.AggregateId, keys.Count))
                {
                    keys.Add(AggregateDocumentSerializer.KeyFor(source, playerId));
                }

                requestedPairs.Add(new SplitPair(aggregate, source, positions[aggregate.AggregateId], positions[source.AggregateId]));
            }

            pairs = [.. requestedPairs];
            var probed = new List<PlayerAggregateDescriptor>();
            foreach (var sourceId in probeTargetsOf ?? [])
            {
                foreach (var target in splits.TargetsOf(sourceId))
                {
                    if (positions.TryAdd(target.AggregateId, keys.Count))
                    {
                        keys.Add(AggregateDocumentSerializer.KeyFor(target, playerId));
                        probed.Add(target);
                    }
                }
            }

            probes = [.. probed];
        }

        return new AggregateReadSet(splits, aggregates, playerId, [.. keys], positions, probes, pairs);
    }

    /// <summary>
    /// Reads <see cref="Keys"/> outside a transaction in one <c>GetManyAsync</c>; with <paramref name="singleRead"/> a set of one key is read
    /// with <c>GetAsync</c> (the single-aggregate reads before slice 026, pinned by the snapshot read-key golden).
    /// </summary>
    /// <remarks>
    /// 026 review r1 M1: a Couchbase transaction's commit becomes visible document by document, so a read outside a transaction can see a
    /// source rewritten without its carried entry while the target it inserted is still absent, and would show the target's default. Only
    /// for a requested split target that would read as its default that way (<see cref="AggregateDocumentSerializer.IsUncarriedSplit"/>) are
    /// the pair's keys read again inside a read-only transaction, which resolves a committed transaction's staged documents: the sources first,
    /// then the targets, so a source read after the commit point is never paired with a target read before it. A set without a requested
    /// split target (every game without a split) reads once, as before.
    /// </remarks>
    public async Task<IReadOnlyList<StoredDocument?>> ReadAsync(ITransactionalDocumentStore store, CancellationToken cancellationToken, bool singleRead = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        var documents = singleRead && Keys.Count == 1 ? [await store.GetAsync(Keys[0], cancellationToken)] : await store.GetManyAsync(Keys, cancellationToken);
        return _splitPairs.Length == 0 ? documents : await ReadUncarriedAgainAsync(store, documents);
    }

    /// <summary>The requested aggregates in request order; throws the typed read failure of the first that cannot be read.</summary>
    public LoadedAggregate[] Load(AggregateDocumentSerializer serializer, IReadOnlyList<StoredDocument?> documents)
    {
        var loaded = new LoadedAggregate[_requested.Length];
        for (var i = 0; i < _requested.Length; i++)
        {
            loaded[i] = serializer.Load(_requested[i], PlayerId, documents[i], SplitInput(_requested[i], documents));
        }

        return loaded;
    }

    /// <summary>Loads requested aggregate <paramref name="index"/>, or its failure (reported once).</summary>
    public bool TryLoad(
        AggregateDocumentSerializer serializer,
        IReadOnlyList<StoredDocument?> documents,
        int index,
        [NotNullWhen(true)] out LoadedAggregate? loaded,
        [NotNullWhen(false)] out AggregateReadFailure? failure) =>
        serializer.TryLoad(_requested[index], PlayerId, documents[index], SplitInput(_requested[index], documents), out loaded, out failure);

    /// <summary>The document read for <paramref name="aggregateId"/> (requested, hidden source or probe).</summary>
    public StoredDocument? DocumentOf(string aggregateId, IReadOnlyList<StoredDocument?> documents) =>
        _positions.TryGetValue(aggregateId, out var position)
            ? documents[position]
            : throw new InvalidOperationException($"Aggregate '{aggregateId}' is not in this read set.");

    /// <summary>
    /// <paramref name="documents"/> with the uncarried split pairs (M1) read again in one read-only transaction; <paramref name="documents"/>
    /// itself when there is none.
    /// </summary>
    private async Task<IReadOnlyList<StoredDocument?>> ReadUncarriedAgainAsync(ITransactionalDocumentStore store, IReadOnlyList<StoredDocument?> documents)
    {
        List<SplitPair>? uncarried = null;
        foreach (var pair in _splitPairs)
        {
            if (AggregateDocumentSerializer.IsUncarriedSplit(pair.Target, pair.Source, documents[pair.TargetPosition], documents[pair.SourcePosition]))
            {
                (uncarried ??= []).Add(pair);
            }
        }

        if (uncarried is null)
        {
            return documents;
        }

        var sourcePositions = uncarried.Select(p => p.SourcePosition).Distinct().ToArray();
        var targetPositions = uncarried.Select(p => p.TargetPosition).ToArray();
        var (sources, targets) = await store.RunTransactionAsync(
            async tx =>
            {
                var readSources = await tx.GetManyAsync([.. sourcePositions.Select(i => Keys[i])]);
                var readTargets = await tx.GetManyAsync([.. targetPositions.Select(i => Keys[i])]);
                return (readSources, readTargets);
            },
            ConsistentRead);
        var result = documents.ToArray();
        for (var i = 0; i < sourcePositions.Length; i++)
        {
            result[sourcePositions[i]] = sources[i];
        }

        for (var i = 0; i < targetPositions.Length; i++)
        {
            result[targetPositions[i]] = targets[i];
        }

        return result;
    }

    /// <summary>The split input of <paramref name="aggregate"/>: its source and the source's document; null when it is not a split target.</summary>
    private AggregateSplitInput? SplitInput(PlayerAggregateDescriptor aggregate, IReadOnlyList<StoredDocument?> documents) =>
        _splits.SourceOf(aggregate.AggregateId) is { } source ? new AggregateSplitInput(source, DocumentOf(source.AggregateId, documents)) : null;

    /// <summary>A requested split target and its source, with their positions in <see cref="Keys"/>.</summary>
    private readonly record struct SplitPair(PlayerAggregateDescriptor Target, PlayerAggregateDescriptor Source, int TargetPosition, int SourcePosition);
}
