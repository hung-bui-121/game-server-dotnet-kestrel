using System.Diagnostics;
using System.Text.Json.Nodes;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Time;

namespace GameServer.Platform.Testing;

/// <summary>
/// In-process transactional store with optimistic concurrency (research R15). Reproduces the semantics the
/// command runner relies on: atomic multi-document commit, conflict retry until expiration, staged writes
/// invisible outside the transaction, and injectable ambiguous/failed commits. The file store (slice 011) is this
/// store with an internal persistence seam: every mutation is persisted before it becomes visible.
/// </summary>
public sealed class InMemoryDocumentStore(IClock? clock = null)
    : ITransactionalDocumentStore, IKeyValueStore, IPagedQueryStore, IMaintenanceQueryStore, ICollectionAwareStore, IDevelopmentOnlyStore,
        ITransactionOnlyAwareStore
{
    /// <summary>
    /// A store fed by <paramref name="persistence"/> (research R6): closed until <see cref="LoadCommitted"/>, except for the
    /// collection declarations <c>UseGameServer</c> makes before the store opens.
    /// </summary>
    internal InMemoryDocumentStore(IClock clock, IDocumentPersistence persistence)
        : this(clock)
    {
        _persistence = persistence;
        _open = false;
    }

    private readonly IDocumentPersistence? _persistence;
    private volatile bool _open = true;
    private IReadOnlySet<string> _transactionOnly = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Collections that refuse plain key-value writes (set at startup from the module registry).</summary>
    public void UseTransactionOnlyCollections(IReadOnlySet<string> collections) => _transactionOnly = collections;

    private readonly Dictionary<DocumentKey, Entry> _documents = [];
    private readonly Lock _lock = new();
    private readonly IClock _clock = clock ?? new SystemClock();
    private HashSet<string>? _collections;
    private long _versionSequence;

    public Task<Page> QueryPageAsync(PagedQuery query, CancellationToken cancellationToken)
    {
        EnsureOpen();
        query.Validate();
        var after = PageCursor.Decode(query.Cursor);
        lock (_lock)
        {
            var rows = _documents
                .Where(d => d.Key.Collection == query.Collection && Live(d.Key) is not null)
                .Select(d => (d.Key, Content: d.Value.Content, Order: PageCursor.StringAt(d.Value.Content, query.OrderByField)!))
                .Where(r => r.Order is not null && PageCursor.StringAt(r.Content, query.FilterField) == query.FilterValue);
            rows = query.Descending
                ? rows.OrderByDescending(r => r.Order, StringComparer.Ordinal).ThenByDescending(r => r.Key.Key, StringComparer.Ordinal)
                : rows.OrderBy(r => r.Order, StringComparer.Ordinal).ThenBy(r => r.Key.Key, StringComparer.Ordinal);
            if (after is not null)
            {
                rows = rows.Where(r =>
                {
                    var byOrder = string.CompareOrdinal(r.Order, after.Value);
                    var byKey = string.CompareOrdinal(r.Key.Key, after.Key);
                    return query.Descending ? byOrder < 0 || (byOrder == 0 && byKey < 0) : byOrder > 0 || (byOrder == 0 && byKey > 0);
                });
            }

            var page = rows.Take(query.PageSize + 1).ToArray();
            var items = page.Take(query.PageSize).Select(r => new StoredDocument(r.Key, Clone(r.Content), null)).ToArray();
            var next = page.Length > query.PageSize ? new PageCursor(page[query.PageSize - 1].Order, page[query.PageSize - 1].Key.Key).Encode() : null;
            return Task.FromResult(new Page(items, next));
        }
    }

    /// <summary>String comparison like N1QL: the due field is compared with the query value as written, oldest first.</summary>
    public Task<IReadOnlyList<StoredDocument>> QueryDueAsync(DueQuery query, CancellationToken cancellationToken)
    {
        EnsureOpen();
        query.Validate();
        var now = query.NowValue;
        lock (_lock)
        {
            EnsureCollection(new DocumentKey(query.Collection, string.Empty));
            IReadOnlyList<StoredDocument> result = _documents
                .Where(d => d.Key.Collection == query.Collection && IsLive(d.Value))
                .Select(d => (d.Key, d.Value.Content, Due: PageCursor.StringAt(d.Value.Content, query.DueField)))
                .Where(r => r.Due is not null
                            && string.CompareOrdinal(r.Due, now) <= 0
                            && (query.UnsetField is null || NodeAt(r.Content, query.UnsetField) is null))
                .OrderBy(r => r.Due, StringComparer.Ordinal)
                .ThenBy(r => r.Key.Key, StringComparer.Ordinal)
                .Take(query.Limit)
                .Select(r => new StoredDocument(r.Key, Clone(r.Content), null))
                .ToArray();
            return Task.FromResult(result);
        }
    }

    public Task<IReadOnlyList<DocumentKey>> QueryReferencesAsync(ReferenceQuery query, CancellationToken cancellationToken)
    {
        EnsureOpen();
        query.Validate();
        lock (_lock)
        {
            EnsureCollection(new DocumentKey(query.Collection, string.Empty));
            IReadOnlyList<DocumentKey> result = _documents
                .Where(d => d.Key.Collection == query.Collection
                            && IsLive(d.Value)
                            && PageCursor.StringAt(d.Value.Content, query.Field) == query.Value
                            && (query.AfterKey is null || string.CompareOrdinal(d.Key.Key, query.AfterKey) > 0))
                .Select(d => d.Key)
                .OrderBy(k => k.Key, StringComparer.Ordinal)
                .Take(query.Limit)
                .ToArray();
            return Task.FromResult(result);
        }
    }

    /// <summary>Restricts the store to provisioned collections, like Couchbase "collection not found" (review M4).</summary>
    public void UseCollections(IEnumerable<string> collections)
    {
        lock (_lock)
        {
            _collections = new HashSet<string>(collections, StringComparer.Ordinal);
        }
    }

    public Task MarkOutboxFailedAsync(DocumentKey receiptKey, int attempts, DateTimeOffset nextAttemptAt, bool deadLetter, CancellationToken cancellationToken)
    {
        EnsureOpen();
        lock (_lock)
        {
            if (Live(receiptKey) is { } entry)
            {
                var content = Clone(entry.Content);
                content["outboxAttempts"] = attempts;
                content["outboxNextAttemptAtUtc"] = AggregateDocumentSerializer.FormatTime(nextAttemptAt);
                content["outboxDeadLetter"] = deadLetter;
                PersistOne(receiptKey, content, entry.ExpiresAt);
                _documents[receiptKey] = new Entry(content, ++_versionSequence, entry.ExpiresAt);
            }

            return Task.CompletedTask;
        }
    }

    public StoreFaultInjector Faults { get; } = new();

    /// <summary>Number of transaction attempts started (including retries).</summary>
    public int TransactionAttempts { get; private set; }

    public async Task<T> RunTransactionAsync<T>(Func<ITransactionContext, Task<T>> body, TransactionRunOptions options)
    {
        EnsureOpen();
        Faults.ThrowIfUnavailable();
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            lock (_lock)
            {
                TransactionAttempts++;
            }

            var attempt = new Attempt(this);
            var result = await body(attempt);

            var fault = Faults.Next(attempt.Writes.Keys.Select(k => k.Collection));
            switch (fault)
            {
                case StoreFault.FailBeforeCommit:
                    throw new TransactionFailedException("Injected failure before commit.");
                case StoreFault.AmbiguousBeforeCommit:
                    throw new TransactionCommitAmbiguousException("Injected ambiguous commit (not committed).");
                case StoreFault.DelayCommit:
                    await Task.Delay(Faults.CommitDelay);
                    break;
            }

            var conflict = fault == StoreFault.ConflictOnce || !TryCommit(attempt);
            if (conflict)
            {
                if (stopwatch.Elapsed >= options.Expiration)
                {
                    throw new TransactionConflictExpiredException("Transaction expired after write conflicts.");
                }

                await Task.Yield();
                continue;
            }

            if (fault == StoreFault.AmbiguousAfterCommit)
            {
                throw new TransactionCommitAmbiguousException("Injected ambiguous commit (committed).");
            }

            return result;
        }
    }

    public Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken)
    {
        EnsureOpen();
        Faults.ThrowIfUnavailable();
        lock (_lock)
        {
            return Task.FromResult(ReadCommitted(key));
        }
    }

    Task<bool> IKeyValueStore.InsertAsync(DocumentKey key, JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken)
    {
        EnsureOpen();
        KeyValueCollections.EnsureWritable(key, _transactionOnly);
        lock (_lock)
        {
            if (Live(key) is not null)
            {
                return Task.FromResult(false);
            }

            var stored = Clone(content);
            var expiresAt = ExpiresAt(expiry);
            PersistOne(key, stored, expiresAt);
            _documents[key] = new Entry(stored, ++_versionSequence, expiresAt);
            return Task.FromResult(true);
        }
    }

    Task<bool> IKeyValueStore.ReplaceAsync(StoredDocument existing, JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken)
    {
        EnsureOpen();
        KeyValueCollections.EnsureWritable(existing.Key, _transactionOnly);
        lock (_lock)
        {
            var current = Live(existing.Key);
            if (current is null || current.Version != (long)existing.Handle!)
            {
                return Task.FromResult(false);
            }

            var stored = Clone(content);
            var expiresAt = ExpiresAt(expiry);
            PersistOne(existing.Key, stored, expiresAt);
            _documents[existing.Key] = new Entry(stored, ++_versionSequence, expiresAt);
            return Task.FromResult(true);
        }
    }

    Task IKeyValueStore.RemoveAsync(DocumentKey key, CancellationToken cancellationToken)
    {
        EnsureOpen();
        KeyValueCollections.EnsureWritable(key, _transactionOnly);
        lock (_lock)
        {
            // An expired entry still in memory still has a file: its removal is persisted too.
            if (_documents.ContainsKey(key))
            {
                PersistOne(key, null, null);
                _documents.Remove(key);
            }

            return Task.CompletedTask;
        }
    }

    Task<bool> IKeyValueStore.RemoveAsync(StoredDocument existing, CancellationToken cancellationToken)
    {
        EnsureOpen();
        KeyValueCollections.EnsureWritable(existing.Key, _transactionOnly);
        lock (_lock)
        {
            var current = Live(existing.Key);
            if (current is null || current.Version != (long)existing.Handle!)
            {
                return Task.FromResult(false);
            }

            PersistOne(existing.Key, null, null);
            _documents.Remove(existing.Key);
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys, CancellationToken cancellationToken)
    {
        EnsureOpen();
        Faults.ThrowIfUnavailable();
        lock (_lock)
        {
            IReadOnlyList<StoredDocument?> result = keys.Select(ReadCommitted).ToArray();
            return Task.FromResult(result);
        }
    }

    public Task<bool> InsertIfAbsentAsync(DocumentKey key, JsonObject content, CancellationToken cancellationToken)
    {
        EnsureOpen();
        lock (_lock)
        {
            if (Live(key) is not null)
            {
                return Task.FromResult(false);
            }

            var stored = Clone(content);
            PersistOne(key, stored, null);
            _documents[key] = new Entry(stored, ++_versionSequence, null);
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// Like Couchbase (one CAS sub-document mutation, or a touch when nothing is left to remove): the relayed fields go and the
    /// entry gets its expiry. A transactional commit writes no expiry here either (<see cref="TryCommit"/>).
    /// </summary>
    public Task MarkOutboxRelayedAsync(DocumentKey receiptKey, TimeSpan expiry, CancellationToken cancellationToken)
    {
        EnsureOpen();
        lock (_lock)
        {
            if (Live(receiptKey) is { } entry)
            {
                var content = Clone(entry.Content);
                foreach (var field in ReceiptDocument.FieldsRemovedOnRelay(entry.Content))
                {
                    content.Remove(field);
                }

                var expiresAt = ExpiresAt(expiry);
                PersistOne(receiptKey, content, expiresAt);
                _documents[receiptKey] = new Entry(content, ++_versionSequence, expiresAt);
            }

            return Task.CompletedTask;
        }
    }

    public Task<IReadOnlyList<StoredDocument>> QueryPendingOutboxAsync(DateTimeOffset committedBefore, DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        EnsureOpen();
        lock (_lock)
        {
            IReadOnlyList<StoredDocument> result = _documents
                .Where(d => d.Key.Collection == "receipts"
                            && d.Value.Content["outboxPending"]?.GetValue<bool>() == true
                            && d.Value.Content["outboxDeadLetter"]?.GetValue<bool>() != true
                            && (d.Value.Content["outboxNextAttemptAtUtc"]?.GetValue<string>() is not { } next
                                || AggregateDocumentSerializer.ParseTime(next) <= now)
                            && d.Value.Content["committedAtUtc"]?.GetValue<string>() is { } at
                            && AggregateDocumentSerializer.ParseTime(at) < committedBefore)
                .OrderBy(d => d.Value.Content["committedAtUtc"]!.GetValue<string>(), StringComparer.Ordinal)
                .Take(limit)
                .Select(d => new StoredDocument(d.Key, Clone(d.Value.Content), d.Value.Version))
                .ToArray();
            return Task.FromResult(result);
        }
    }

    /// <summary>Writes a committed document directly (test setup only).</summary>
    public void Seed(DocumentKey key, JsonObject content)
    {
        EnsureOpen();
        lock (_lock)
        {
            var stored = Clone(content);
            PersistOne(key, stored, null);
            _documents[key] = new Entry(stored, ++_versionSequence, null);
        }
    }

    /// <summary>Committed content of a document, or null.</summary>
    public JsonObject? Peek(DocumentKey key)
    {
        EnsureOpen();
        lock (_lock)
        {
            return Live(key) is { } entry ? Clone(entry.Content) : null;
        }
    }

    /// <summary>Live documents of a collection: an expired one is gone, as in Couchbase (slice 019: receipts expire).</summary>
    public int Count(string collection)
    {
        EnsureOpen();
        lock (_lock)
        {
            return _documents.Count(d => d.Key.Collection == collection && IsLive(d.Value));
        }
    }

    /// <summary>Live documents of a collection with their content; an expired one is gone, as in Couchbase.</summary>
    public IReadOnlyList<(DocumentKey Key, JsonObject Content)> All(string collection)
    {
        EnsureOpen();
        lock (_lock)
        {
            return _documents.Where(d => d.Key.Collection == collection && IsLive(d.Value)).Select(d => (d.Key, Clone(d.Value.Content))).ToArray();
        }
    }

    /// <summary>Collections declared by <see cref="UseCollections"/>; null when the store is unrestricted (unit tests).</summary>
    internal IReadOnlySet<string>? DeclaredCollections
    {
        get
        {
            lock (_lock)
            {
                return _collections;
            }
        }
    }

    /// <summary>Replaces the committed state with loaded documents and opens the store (file store, research R6).</summary>
    internal void LoadCommitted(IEnumerable<(DocumentKey Key, JsonObject Content, DateTimeOffset? ExpiresAt)> documents)
    {
        lock (_lock)
        {
            _documents.Clear();
            foreach (var (key, content, expiresAt) in documents)
            {
                _documents[key] = new Entry(content, ++_versionSequence, expiresAt);
            }

            _open = true;
        }
    }

    private void EnsureOpen()
    {
        if (!_open)
        {
            throw new InvalidOperationException(
                "The file store is not open yet: it loads its folder in IStoreInitializer.EnsureInitializedAsync, before the host serves (research R6).");
        }
    }

    /// <summary>Persists one change before it becomes visible; a no-op without persistence (allocates nothing then).</summary>
    private void PersistOne(DocumentKey key, JsonObject? content, DateTimeOffset? expiresAt) =>
        _persistence?.Persist([new DocumentChange(key, content, expiresAt)]);

    private StoredDocument? ReadCommitted(DocumentKey key) =>
        Live(key) is { } entry ? new StoredDocument(key, Clone(entry.Content), entry.Version) : null;

    private void EnsureCollection(DocumentKey key)
    {
        if (_collections is not null && !_collections.Contains(key.Collection))
        {
            throw new InvalidOperationException($"Collection '{key.Collection}' is not provisioned (declare it in a ModuleDescriptor).");
        }
    }

    /// <summary>Entry that has not expired; expired entries are removed (caller holds the lock).</summary>
    private Entry? Live(DocumentKey key)
    {
        EnsureCollection(key);
        if (!_documents.TryGetValue(key, out var entry))
        {
            return null;
        }

        if (entry.ExpiresAt is { } expiresAt && expiresAt <= _clock.UtcNow)
        {
            _documents.Remove(key);
            return null;
        }

        return entry;
    }

    /// <summary>Expiry check without removal (safe while enumerating the documents).</summary>
    private bool IsLive(Entry entry) => entry.ExpiresAt is not { } expiresAt || expiresAt > _clock.UtcNow;

    /// <summary>Node at a dotted path; null when missing or JSON null (N1QL "not valued").</summary>
    private static JsonNode? NodeAt(JsonObject document, string path)
    {
        JsonNode? node = document;
        foreach (var segment in path.Split('.'))
        {
            node = (node as JsonObject)?[segment];
            if (node is null)
            {
                return null;
            }
        }

        return node;
    }

    private DateTimeOffset? ExpiresAt(TimeSpan? expiry) => expiry is { } e ? _clock.UtcNow + e : null;

    private bool TryCommit(Attempt attempt)
    {
        lock (_lock)
        {
            foreach (var (key, write) in attempt.Writes)
            {
                var current = Live(key)?.Version ?? 0;
                if (current != write.ExpectedVersion)
                {
                    return false;
                }
            }

            if (_persistence is not null && attempt.Writes.Count > 0)
            {
                try
                {
                    _persistence.Persist(attempt.Writes.Select(w => new DocumentChange(w.Key, w.Value.Content, null)).ToArray());
                }
                catch (Exception ex)
                {
                    // Refused before its commit point: nothing was applied, the transaction definitely did not commit (D1).
                    throw new TransactionFailedException("The commit could not be persisted; nothing was written.", ex);
                }
            }

            foreach (var (key, write) in attempt.Writes)
            {
                if (write.Content is null)
                {
                    _documents.Remove(key);
                }
                else
                {
                    _documents[key] = new Entry(write.Content, ++_versionSequence, null);
                }
            }

            return true;
        }
    }

    private static JsonObject Clone(JsonObject content) => (JsonObject)content.DeepClone();

    private sealed record Entry(JsonObject Content, long Version, DateTimeOffset? ExpiresAt);

    /// <summary>A staged write; <see cref="Content"/> null = staged removal.</summary>
    private sealed record PendingWrite(JsonObject? Content, long ExpectedVersion);

    private sealed class Attempt(InMemoryDocumentStore store) : ITransactionContext
    {
        public Dictionary<DocumentKey, PendingWrite> Writes { get; } = [];

        public Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys)
        {
            var result = new StoredDocument?[keys.Count];
            lock (store._lock)
            {
                for (var i = 0; i < keys.Count; i++)
                {
                    var key = keys[i];
                    if (Writes.TryGetValue(key, out var pending))
                    {
                        result[i] = pending.Content is null ? null : new StoredDocument(key, Clone(pending.Content), pending.ExpectedVersion);
                        continue;
                    }

                    result[i] = store.ReadCommitted(key);
                }
            }

            return Task.FromResult<IReadOnlyList<StoredDocument?>>(result);
        }

        public Task InsertAsync(DocumentKey key, JsonObject content)
        {
            lock (store._lock)
            {
                if (Writes.TryGetValue(key, out var pending))
                {
                    // Insert after a staged removal of the same attempt replaces it; anything else already exists.
                    if (pending.Content is not null)
                    {
                        throw new DocumentExistsException(key);
                    }

                    Writes[key] = new PendingWrite(Clone(content), pending.ExpectedVersion);
                    return Task.CompletedTask;
                }

                if (store.Live(key) is not null)
                {
                    throw new DocumentExistsException(key);
                }

                Writes[key] = new PendingWrite(Clone(content), 0);
            }

            return Task.CompletedTask;
        }

        public Task ReplaceAsync(StoredDocument existing, JsonObject content)
        {
            Writes[existing.Key] = new PendingWrite(Clone(content), ExpectedVersion(existing));
            return Task.CompletedTask;
        }

        public Task RemoveAsync(StoredDocument existing)
        {
            // Committed only if the document is still at the version read (or staged) here: a concurrent replace conflicts.
            Writes[existing.Key] = new PendingWrite(null, ExpectedVersion(existing));
            return Task.CompletedTask;
        }

        private long ExpectedVersion(StoredDocument existing) =>
            Writes.TryGetValue(existing.Key, out var pending) ? pending.ExpectedVersion : (long)existing.Handle!;
    }
}
