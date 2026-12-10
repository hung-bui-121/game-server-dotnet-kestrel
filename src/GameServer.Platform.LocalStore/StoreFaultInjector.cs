using GameServer.Platform.Persistence;

namespace GameServer.Platform.LocalStore;

public enum StoreFault
{
    /// <summary>Attempt fails before commit; nothing is written (TransactionFailedException).</summary>
    FailBeforeCommit,

    /// <summary>Ambiguous error reported but the commit did NOT happen.</summary>
    AmbiguousBeforeCommit,

    /// <summary>Commit happened, then an ambiguous error is reported (CMD-04).</summary>
    AmbiguousAfterCommit,

    /// <summary>The attempt hits a write conflict and is retried.</summary>
    ConflictOnce,

    /// <summary>Commit is delayed by <see cref="StoreFaultInjector.CommitDelay"/>.</summary>
    DelayCommit,
}

/// <summary>
/// Queue of faults consumed by the next transactions of <see cref="InMemoryDocumentStore"/> that stage a write (a read-only transaction
/// takes none, 026 review r2 m2), and of interleaved reads consumed by
/// its next non-transactional multi-key reads (<see cref="InterleaveNextGetMany"/>).
/// </summary>
public sealed class StoreFaultInjector
{
    private readonly Queue<StoreFault> _faults = new();
    private readonly Queue<InterleavedRead> _interleavedReads = new();
    private readonly Lock _lock = new();

    public TimeSpan CommitDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>When true, every read and transaction fails as if the store were unreachable (health tests).</summary>
    public bool Unavailable { get; set; }

    /// <summary>
    /// When true, every read outside a transaction (<c>GetAsync</c>, <c>GetManyAsync</c>) fails as a read the store did not answer in
    /// time (<see cref="TransientStoreException"/>, what the Couchbase store throws for a key-value timeout or temporary failure), until
    /// it is set back. Transactions and their reads are not affected: the Couchbase store never reports a transaction's failure as this
    /// exception. <see cref="Unavailable"/> wins when both are set.
    /// </summary>
    public bool TransientReads { get; set; }

    internal void ThrowIfUnavailable()
    {
        if (Unavailable)
        {
            throw new InvalidOperationException("Store unavailable (injected fault).");
        }
    }

    /// <summary><see cref="ThrowIfUnavailable"/>, then <see cref="TransientReads"/>: the check of a read outside a transaction.</summary>
    internal void ThrowIfReadFails()
    {
        ThrowIfUnavailable();
        if (TransientReads)
        {
            throw new TransientStoreException("Store read timed out (injected fault).");
        }
    }

    /// <summary>When set, only transactions that write a key in this collection consume faults.</summary>
    public string? OnlyWhenWritingCollection { get; set; }

    public void Enqueue(StoreFault fault, int times = 1)
    {
        lock (_lock)
        {
            for (var i = 0; i < times; i++)
            {
                _faults.Enqueue(fault);
            }
        }
    }

    /// <summary>
    /// Slice 022 (FG-031, FR-040): the next non-transactional <see cref="ITransactionalDocumentStore.GetManyAsync"/> of more than
    /// <paramref name="afterKeys"/> keys (with a key in <paramref name="collection"/> when it is set) reads its first
    /// <paramref name="afterKeys"/> keys, releases the store, awaits <paramref name="action"/> (e.g. a command that commits), then
    /// reads the remaining keys — the answer mixes the state before and after <paramref name="action"/>, as Couchbase's parallel
    /// key reads can. Without an entry the local store reads every key of one call atomically. Entries are one-shot and taken in
    /// order: only the oldest is checked; one that does not match stays queued. Transactional reads and
    /// <see cref="ITransactionalDocumentStore.GetAsync"/> never take one; a read inside <paramref name="action"/> does not take the same entry
    /// (it is removed before <paramref name="action"/> runs).
    /// </summary>
    public void InterleaveNextGetMany(int afterKeys, Func<Task> action, string? collection = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(afterKeys);
        ArgumentNullException.ThrowIfNull(action);
        lock (_lock)
        {
            _interleavedReads.Enqueue(new InterleavedRead(afterKeys, action, collection));
        }
    }

    /// <summary>Drops every queued fault and interleaved read.</summary>
    public void Clear()
    {
        lock (_lock)
        {
            _faults.Clear();
            _interleavedReads.Clear();
        }
    }

    /// <summary>Queued faults plus queued interleaved reads.</summary>
    public int Pending
    {
        get
        {
            lock (_lock)
            {
                return _faults.Count + _interleavedReads.Count;
            }
        }
    }

    /// <summary>Removes and returns the oldest interleaved read when it matches this read, else null (it stays queued).</summary>
    internal InterleavedRead? TakeInterleavedRead(IReadOnlyList<DocumentKey> keys)
    {
        lock (_lock)
        {
            if (!_interleavedReads.TryPeek(out var next) || keys.Count <= next.AfterKeys)
            {
                return null;
            }

            if (next.Collection is { } collection && !keys.Any(k => string.Equals(k.Collection, collection, StringComparison.Ordinal)))
            {
                return null;
            }

            return _interleavedReads.Dequeue();
        }
    }

    internal StoreFault? Next(IEnumerable<string> writtenCollections)
    {
        lock (_lock)
        {
            if (_faults.Count == 0)
            {
                return null;
            }

            if (OnlyWhenWritingCollection is { } only && !writtenCollections.Contains(only, StringComparer.Ordinal))
            {
                return null;
            }

            return _faults.Dequeue();
        }
    }
}

/// <summary>One queued <see cref="StoreFaultInjector.InterleaveNextGetMany"/> entry.</summary>
internal sealed record InterleavedRead(int AfterKeys, Func<Task> Action, string? Collection);
