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
    /// How long after a source document was written a read outside a transaction may still see that write's commit half visible (026
    /// review r2 M1). The source's <c>updatedAtUtc</c> is the time of the attempt that wrote it; its commit completes within the transaction
    /// expiration (<c>GameServer:Transactions:ExpirationSeconds</c>, default 10 s, at most 60 s by startup validation) plus the KV
    /// durable overtime of the commit step (5 s); a writer that dies mid-commit leaves the rest to Couchbase's lost-transaction cleanup,
    /// which finds the expired attempt within its cleanup window (60 s, SDK default) after that expiration. At the 60 s maximum that is
    /// 60 + 5 + 60 ≈ 125 s; the remaining ≈ 175 s cover the clock skew between the writing and the reading host (a writer clock more than
    /// that far behind the reader can skip a needed re-read; a writer clock ahead only causes extra re-reads).
    /// A source written longer ago has no commit in flight: an uncarried target then reads as its default without a transaction.
    /// </summary>
    internal static readonly TimeSpan TornWindow = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Expiration of the read-only transaction of <see cref="ReadAsync"/> (026 review r1 M1, r2 m1): about the key-value timeout
    /// (<c>Couchbase:KvTimeoutMs</c>, 2.5 s), the bound of the plain read it replaces. It stages nothing, so it never waits on a write-write
    /// conflict; the bound only stops a store that does not answer.
    /// </summary>
    private static readonly TransactionRunOptions ConsistentRead = new(TimeSpan.FromSeconds(3));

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
    /// for a requested split target that would read as its default that way (<see cref="AggregateDocumentSerializer.IsUncarriedSplit"/>), and whose source
    /// was written within <see cref="TornWindow"/> of <paramref name="now"/> (or has an unreadable <c>updatedAtUtc</c>; review r2 M1), is the
    /// source read again inside a read-only transaction with every requested target of it (review r2 M2: a carried target's entry may be gone
    /// from the newer source), which resolves a committed transaction's staged documents: the sources first, then the targets, so a source
    /// read after the commit point is never paired with a target read before it. A set without a requested split target (every game without
    /// a split) reads once, as before, and allocates nothing more. A failure of the read-only transaction is a failed read (review r2 m1,
    /// <see cref="ReadAgainFailed"/>).
    /// </remarks>
    /// <param name="store">The store.</param>
    /// <param name="now">The reader's clock (<c>IClock.UtcNow</c>), compared with a source's <c>updatedAtUtc</c>.</param>
    /// <param name="cancellationToken">The request's token, also checked at the start of the read-only transaction.</param>
    /// <param name="singleRead">Read a set of one key with <c>GetAsync</c>.</param>
    public async Task<IReadOnlyList<StoredDocument?>> ReadAsync(
        ITransactionalDocumentStore store,
        DateTimeOffset now,
        CancellationToken cancellationToken,
        bool singleRead = false)
    {
        ArgumentNullException.ThrowIfNull(store);
        var documents = singleRead && Keys.Count == 1 ? [await store.GetAsync(Keys[0], cancellationToken)] : await store.GetManyAsync(Keys, cancellationToken);
        return _splitPairs.Length == 0 ? documents : await ReadUncarriedAgainAsync(store, documents, now, cancellationToken);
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
    /// <paramref name="documents"/> with the sources of the uncarried split pairs written within <see cref="TornWindow"/> (r1 M1, r2 M1) and
    /// every requested target of those sources (r2 M2) read again in one read-only transaction; <paramref name="documents"/> itself when
    /// there is none.
    /// </summary>
    private async Task<IReadOnlyList<StoredDocument?>> ReadUncarriedAgainAsync(
        ITransactionalDocumentStore store,
        IReadOnlyList<StoredDocument?> documents,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        List<int>? sourcePositions = null;
        foreach (var pair in _splitPairs)
        {
            var source = documents[pair.SourcePosition];
            if (AggregateDocumentSerializer.IsUncarriedSplit(pair.Target, pair.Source, documents[pair.TargetPosition], source)
                && MayBeTorn(source!, now)
                && !(sourcePositions ??= []).Contains(pair.SourcePosition))
            {
                sourcePositions.Add(pair.SourcePosition);
            }
        }

        if (sourcePositions is null)
        {
            return documents;
        }

        var targetPositions = new List<int>(_splitPairs.Length);
        foreach (var pair in _splitPairs)
        {
            if (sourcePositions.Contains(pair.SourcePosition))
            {
                targetPositions.Add(pair.TargetPosition);
            }
        }

        var sourceKeys = KeysAt(sourcePositions);
        var targetKeys = KeysAt(targetPositions);
        IReadOnlyList<StoredDocument?> sources;
        IReadOnlyList<StoredDocument?> targets;
        try
        {
            (sources, targets) = await store.RunTransactionAsync(
                async tx =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var readSources = await tx.GetManyAsync(sourceKeys);
                    var readTargets = await tx.GetManyAsync(targetKeys);
                    return (readSources, readTargets);
                },
                ConsistentRead);
        }
        catch (Exception ex) when (ex is TransactionFailedException or TransactionConflictExpiredException)
        {
            throw ReadAgainFailed(ex, sourceKeys, targetKeys);
        }

        var result = documents.ToArray();
        for (var i = 0; i < sourcePositions.Count; i++)
        {
            result[sourcePositions[i]] = sources[i];
        }

        for (var i = 0; i < targetPositions.Count; i++)
        {
            result[targetPositions[i]] = targets[i];
        }

        return result;
    }

    /// <summary>
    /// 026 review r2 M1: true when <paramref name="source"/> may belong to a commit still becoming visible: written within
    /// <see cref="TornWindow"/> of <paramref name="now"/> (a time ahead of <paramref name="now"/> included), or its <c>updatedAtUtc</c>
    /// cannot be read.
    /// </summary>
    private static bool MayBeTorn(StoredDocument source, DateTimeOffset now) =>
        !AggregateDocumentSerializer.TryReadUpdatedAt(source, out var updatedAt) || now - updatedAt < TornWindow;

    /// <summary>
    /// 026 review r2 m1: the read-only transaction failed or did not finish within <see cref="ConsistentRead"/>. That is a store read that
    /// failed, not a command's conflict or failed commit, so it is thrown as an exception no caller maps as a transaction outcome (the
    /// transaction's exception inside). A cause that passes on its own (the transaction ran out of time on conflicts, or the store
    /// marked its failure <see cref="TransactionFailedException.IsTransient"/>) is the <see cref="TransientStoreException"/> of a read the
    /// store did not answer: one Warning and the retryable <c>REQUEST_TIMEOUT</c>, as for a failed plain read. Any other cause
    /// (permissions, an unknown collection) is a <see cref="TimeoutException"/>, which the error middleware logs once as an Error
    /// ("Unhandled exception.") and answers <c>INTERNAL</c>.
    /// </summary>
    private Exception ReadAgainFailed(Exception transactionFailure, DocumentKey[] sourceKeys, DocumentKey[] targetKeys)
    {
        var message =
            $"Reading split aggregates of player {PlayerId} again in a read-only transaction failed " +
            $"(sources {string.Join(", ", sourceKeys)}; targets {string.Join(", ", targetKeys)}; bound {ConsistentRead.Expiration.TotalSeconds:0} s): " +
            transactionFailure.Message;
        return transactionFailure is TransactionConflictExpiredException or TransactionFailedException { IsTransient: true }
            ? new TransientStoreException(message, transactionFailure)
            : new TimeoutException(message, transactionFailure);
    }

    private DocumentKey[] KeysAt(List<int> positions)
    {
        var keys = new DocumentKey[positions.Count];
        for (var i = 0; i < keys.Length; i++)
        {
            keys[i] = Keys[positions[i]];
        }

        return keys;
    }

    /// <summary>The split input of <paramref name="aggregate"/>: its source and the source's document; null when it is not a split target.</summary>
    private AggregateSplitInput? SplitInput(PlayerAggregateDescriptor aggregate, IReadOnlyList<StoredDocument?> documents) =>
        _splits.SourceOf(aggregate.AggregateId) is { } source ? new AggregateSplitInput(source, DocumentOf(source.AggregateId, documents)) : null;

    /// <summary>A requested split target and its source, with their positions in <see cref="Keys"/>.</summary>
    private readonly record struct SplitPair(PlayerAggregateDescriptor Target, PlayerAggregateDescriptor Source, int TargetPosition, int SourcePosition);
}
