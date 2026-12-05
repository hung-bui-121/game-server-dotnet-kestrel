using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Time;

namespace GameServer.Platform.LocalStore;

/// <summary>
/// In-process transactional store with optimistic concurrency (research R15). Reproduces the semantics the
/// command runner relies on: atomic multi-document commit, conflict retry until expiration, staged writes
/// invisible outside the transaction, and injectable ambiguous/failed commits. The file store (slice 011) is this
/// store with an internal persistence seam: every mutation is persisted before it becomes visible.
/// </summary>
public sealed class InMemoryDocumentStore(IClock? clock = null)
    : ITransactionalDocumentStore, IKeyValueStore, IPagedQueryStore, IMaintenanceQueryStore, IMaintenanceScanStore, ICollectionAwareStore,
        IDevelopmentOnlyStore, ITransactionOnlyAwareStore, IStateFormatAwareStore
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
    private IReadOnlyDictionary<string, AggregateStateStorage>? _aggregateStates;

    /// <summary>Collections that refuse plain key-value writes (set at startup from the module registry).</summary>
    public void UseTransactionOnlyCollections(IReadOnlySet<string> collections) => _transactionOnly = collections;

    /// <summary>State type and format per aggregate collection (set at startup from the module registry; review r1 M7, r2 m1).</summary>
    public void UseAggregateStates(IReadOnlyDictionary<string, AggregateStateStorage> states) => _aggregateStates = states;

    private readonly Dictionary<DocumentKey, Entry> _documents = [];
    private readonly Lock _lock = new();
    private readonly IClock _clock = clock ?? new SystemClock();
    private HashSet<string>? _collections;
    private long _versionSequence;
    private DateTimeOffset _nextExpiredEntrySweep = DateTimeOffset.MinValue;

    /// <summary>Store time between two removals of expired entries (<see cref="RemoveExpiredIfDue"/>).</summary>
    internal static readonly TimeSpan ExpiredEntrySweepInterval = TimeSpan.FromMinutes(1);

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

    /// <summary>
    /// Comparison like N1QL: the due field is compared with the query value as written, oldest first; strings only, or for
    /// <see cref="DueTimeFormat.UnixMilliseconds"/> the numbers first, then the ISO strings, which get
    /// <see cref="DueQuery.LegacyStringShare"/> of the limit before the numbers (see the Couchbase store).
    /// </summary>
    public Task<IReadOnlyList<StoredDocument>> QueryDueAsync(DueQuery query, CancellationToken cancellationToken)
    {
        EnsureOpen();
        query.Validate(_aggregateStates);
        var now = query.NowValue;
        var nowMilliseconds = query.NowMilliseconds;
        var numbers = query.Format == DueTimeFormat.UnixMilliseconds;
        lock (_lock)
        {
            EnsureCollection(new DocumentKey(query.Collection, string.Empty));
            var due = _documents
                .Where(d => d.Key.Collection == query.Collection && IsLive(d.Value))
                .Select(d => (d.Key, d.Value.Content, Due: NodeAt(d.Value.Content, query.DueField) as JsonValue))
                .Select(r => (r.Key, r.Content, Number: numbers ? NumberOf(r.Due) : null, Text: StringOf(r.Due)))
                .Where(r => (r.Number <= nowMilliseconds || (r.Text is not null && string.CompareOrdinal(r.Text, now) <= 0))
                            && (query.UnsetField is null || NodeAt(r.Content, query.UnsetField) is null))
                .ToArray();
            var texts = due.Where(r => r.Number is null).OrderBy(r => r.Text, StringComparer.Ordinal).ThenBy(r => r.Key.Key, StringComparer.Ordinal).ToArray();
            var rows = texts.Take(query.Limit);
            if (numbers)
            {
                // Same passes as the Couchbase store: the legacy strings' share first, the numbers, then strings for what is left.
                var share = query.LegacyStringShare;
                var shared = texts.Take(share).ToArray();
                var numberRows = due.Where(r => r.Number is not null)
                    .OrderBy(r => r.Number)
                    .ThenBy(r => r.Key.Key, StringComparer.Ordinal)
                    .Take(query.Limit - shared.Length)
                    .ToArray();
                rows = numberRows.Concat(shared.Length == share ? texts.Take(query.Limit - numberRows.Length) : shared);
            }

            IReadOnlyList<StoredDocument> result = rows.Select(r => new StoredDocument(r.Key, Clone(r.Content), null)).ToArray();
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

    public IAsyncEnumerable<string> ScanKeysAsync(KeyScanQuery query, CancellationToken cancellationToken)
    {
        EnsureOpen();
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();
        return ScanKeysCoreAsync(query, cancellationToken);
    }

    /// <summary>
    /// One pass (slice 025 FR-014): a snapshot of the matching live keys taken under the lock when the enumeration starts, yielded
    /// outside it. Ordinal order is an artefact of this store, not part of the contract.
    /// </summary>
    private async IAsyncEnumerable<string> ScanKeysCoreAsync(KeyScanQuery query, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string[] keys;
        lock (_lock)
        {
            EnsureCollection(new DocumentKey(query.Collection, string.Empty));
            keys = _documents
                .Where(d => d.Key.Collection == query.Collection && d.Key.Key.StartsWith(query.Prefix, StringComparison.Ordinal) && IsLive(d.Value))
                .Select(d => d.Key.Key)
                .Order(StringComparer.Ordinal)
                .ToArray();
        }

        foreach (var key in keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return key;
        }

        // No I/O here: the method is an async iterator only to implement IAsyncEnumerable lazily (CS1998 without an await).
        await Task.CompletedTask;
    }

    /// <summary>Restricts the store to provisioned collections, like Couchbase "collection not found" (review M4).</summary>
    public void UseCollections(IEnumerable<string> collections)
    {
        lock (_lock)
        {
            _collections = new HashSet<string>(collections, StringComparer.Ordinal);
        }
    }

    /// <summary>Like Couchbase: only on the pending receipt committed at <paramref name="committedAt"/>, and the entry keeps no expiry.</summary>
    public Task<ReceiptMarkOutcome> MarkOutboxFailedAsync(
        DocumentKey receiptKey,
        DateTimeOffset committedAt,
        int attempts,
        DateTimeOffset nextAttemptAt,
        bool deadLetter,
        CancellationToken cancellationToken) =>
        MutateReceipt(receiptKey, stored =>
        {
            if (!IsPendingCommit(stored, committedAt))
            {
                return null;
            }

            var content = Clone(stored);
            content["outboxAttempts"] = attempts;
            content["outboxNextAttemptAtUtc"] = AggregateDocumentSerializer.FormatTime(nextAttemptAt);
            content["outboxDeadLetter"] = deadLetter;
            return (content, null);
        });

    /// <summary>Like Couchbase: the pending receipt committed at <paramref name="committedAt"/> loses any expiry.</summary>
    public Task<ReceiptMarkOutcome> ClearPendingReceiptExpiryAsync(DocumentKey receiptKey, DateTimeOffset committedAt, CancellationToken cancellationToken) =>
        MutateReceipt(receiptKey, stored => IsPendingCommit(stored, committedAt) ? (Clone(stored), null) : null);

    public StoreFaultInjector Faults { get; } = new();

    /// <summary>
    /// Test knob (slice 019 review r1 M2): a transactional replace keeps the expiry of the document it replaces, as a store may do
    /// (unverified for Couchbase). Off by default: a transactional write leaves no expiry.
    /// </summary>
    internal bool TransactionalReplaceKeepsExpiry { get; set; }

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

            // A read-only attempt commits nothing: it never takes a queued fault meant for a commit (026 review r2 m2).
            var fault = attempt.Writes.Count == 0 ? null : Faults.Next(attempt.Writes.Keys.Select(k => k.Collection));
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
            Write(key, stored, expiresAt);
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
            Write(existing.Key, stored, expiresAt);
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
                Write(key, null, null);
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

            Write(existing.Key, null, null);
            return Task.FromResult(true);
        }
    }

    Task<bool> IKeyValueStore.TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken cancellationToken)
    {
        EnsureOpen();
        KeyValueExpiry.EnsureValidTouch(expiry);
        KeyValueCollections.EnsureWritable(key, _transactionOnly);
        lock (_lock)
        {
            if (Live(key) is not { } current)
            {
                return Task.FromResult(false);
            }

            // Same content instance, new version and expiry; the file store persists the document with its new expiresAtUtc.
            Write(key, current.Content, ExpiresAt(expiry));
            return Task.FromResult(true);
        }
    }

    public Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys, CancellationToken cancellationToken)
    {
        EnsureOpen();
        Faults.ThrowIfUnavailable();
        if (Faults.TakeInterleavedRead(keys) is { } interleaved)
        {
            return GetManyInterleavedAsync(keys, interleaved);
        }

        lock (_lock)
        {
            IReadOnlyList<StoredDocument?> result = keys.Select(ReadCommitted).ToArray();
            return Task.FromResult(result);
        }
    }

    /// <summary>Slice 022 (FR-040): the first keys under the lock, the injected action outside it, then the rest under the lock.</summary>
    private async Task<IReadOnlyList<StoredDocument?>> GetManyInterleavedAsync(IReadOnlyList<DocumentKey> keys, InterleavedRead interleaved)
    {
        var result = new StoredDocument?[keys.Count];
        ReadCommittedInto(result, keys, 0, interleaved.AfterKeys);
        await interleaved.Action();

        // The action may have closed the store or made it unavailable (review r1 m6): the second half checks again.
        EnsureOpen();
        Faults.ThrowIfUnavailable();
        ReadCommittedInto(result, keys, interleaved.AfterKeys, keys.Count);
        return result;
    }

    private void ReadCommittedInto(StoredDocument?[] result, IReadOnlyList<DocumentKey> keys, int from, int to)
    {
        lock (_lock)
        {
            for (var i = from; i < to; i++)
            {
                result[i] = ReadCommitted(keys[i]);
            }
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
            Write(key, stored, null);
            return Task.FromResult(true);
        }
    }

    /// <summary>
    /// Like Couchbase (one CAS sub-document mutation): the relayed fields go and the entry gets its expiry, also when nothing is
    /// left to remove. A receipt that superseded the one relayed is left alone. A transactional commit writes no expiry here
    /// (<see cref="TryCommit"/>).
    /// </summary>
    public Task<ReceiptMarkOutcome> MarkOutboxRelayedAsync(DocumentKey receiptKey, DateTimeOffset committedAt, TimeSpan expiry, CancellationToken cancellationToken) =>
        MutateReceipt(receiptKey, stored =>
        {
            if (!ReceiptDocument.IsCommittedAt(stored, committedAt))
            {
                return null;
            }

            var content = Clone(stored);
            foreach (var field in ReceiptDocument.FieldsRemovedOnRelay(stored))
            {
                content.Remove(field);
            }

            return (content, ExpiresAt(expiry));
        });

    private static bool IsPendingCommit(JsonObject stored, DateTimeOffset committedAt) =>
        ReceiptDocument.IsPending(stored) && ReceiptDocument.IsCommittedAt(stored, committedAt);

    /// <summary>
    /// The in-memory counterpart of Couchbase's CAS-guarded receipt mutation (the lock replaces the CAS): <paramref name="plan"/>
    /// returns the new content and absolute expiry (null = none), or null to leave the receipt alone.
    /// </summary>
    private Task<ReceiptMarkOutcome> MutateReceipt(DocumentKey receiptKey, Func<JsonObject, (JsonObject Content, DateTimeOffset? ExpiresAt)?> plan)
    {
        EnsureOpen();
        lock (_lock)
        {
            if (Live(receiptKey) is not { } entry)
            {
                return Task.FromResult(ReceiptMarkOutcome.Missing);
            }

            if (plan(entry.Content) is not { } change)
            {
                return Task.FromResult(ReceiptMarkOutcome.Skipped);
            }

            Write(receiptKey, change.Content, change.ExpiresAt);
            return Task.FromResult(ReceiptMarkOutcome.Applied);
        }
    }

    public Task<IReadOnlyList<StoredDocument>> QueryPendingOutboxAsync(DateTimeOffset committedBefore, DateTimeOffset now, int limit, CancellationToken cancellationToken)
    {
        EnsureOpen();
        lock (_lock)
        {
            IReadOnlyList<StoredDocument> result = _documents
                .Where(d => d.Key.Collection == "receipts"
                            && IsLive(d.Value)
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
            Write(key, stored, null);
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

    /// <summary>
    /// Applies one change (null content = removal), persisted before it becomes visible (a no-op without persistence). Expired
    /// entries are removed first when <see cref="ExpiredEntrySweepInterval"/> has passed (caller holds the lock).
    /// </summary>
    private void Write(DocumentKey key, JsonObject? content, DateTimeOffset? expiresAt)
    {
        RemoveExpiredIfDue();
        _persistence?.Persist([new DocumentChange(key, content, expiresAt)]);
        if (content is null)
        {
            _documents.Remove(key);
        }
        else
        {
            _documents[key] = new Entry(content, ++_versionSequence, expiresAt);
        }
    }

    /// <summary>
    /// Removes the expired entries from memory and from the persistence, at most once per <see cref="ExpiredEntrySweepInterval"/>
    /// of store time, on a write (review r1 m6): an expired entry is invisible at once, and a host running for days would otherwise
    /// keep every expired receipt and session in memory and, with the file store, on disk until its next start. A removal the
    /// persistence refuses is left for the next pass or the next start (<c>FileStoreLoader</c> drops expired files); it never fails
    /// the write that triggered the pass (caller holds the lock).
    /// </summary>
    private void RemoveExpiredIfDue()
    {
        var now = _clock.UtcNow;
        if (now < _nextExpiredEntrySweep)
        {
            return;
        }

        _nextExpiredEntrySweep = now + ExpiredEntrySweepInterval;
        var expired = _documents.Where(d => !IsLive(d.Value)).Select(d => d.Key).ToArray();
        if (expired.Length == 0)
        {
            return;
        }

        try
        {
            _persistence?.Persist(expired.Select(k => new DocumentChange(k, null, null)).ToArray());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;
        }

        foreach (var key in expired)
        {
            _documents.Remove(key);
        }
    }

    private StoredDocument? ReadCommitted(DocumentKey key) =>
        Live(key) is { } entry ? new StoredDocument(key, Clone(entry.Content), entry.Version) : null;

    private void EnsureCollection(DocumentKey key)
    {
        if (_collections is not null && !_collections.Contains(key.Collection))
        {
            throw new CollectionNotProvisionedException(key.Collection);
        }
    }

    /// <summary>
    /// Entry that has not expired (caller holds the lock). An expired entry stays until <see cref="RemoveExpiredIfDue"/> removes it
    /// from memory and from the persistence together.
    /// </summary>
    private Entry? Live(DocumentKey key)
    {
        EnsureCollection(key);
        return _documents.TryGetValue(key, out var entry) && IsLive(entry) ? entry : null;
    }

    /// <summary>Expiry check without removal (safe while enumerating the documents).</summary>
    private bool IsLive(Entry entry) => entry.ExpiresAt is not { } expiresAt || expiresAt > _clock.UtcNow;

    /// <summary>A JSON number as a double (built from any numeric type); null for any other value.</summary>
    private static double? NumberOf(JsonValue? value) =>
        value?.GetValueKind() == JsonValueKind.Number ? double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture) : null;

    private static string? StringOf(JsonValue? value) => value?.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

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

            RemoveExpiredIfDue();
            if (_persistence is not null && attempt.Writes.Count > 0)
            {
                try
                {
                    _persistence.Persist(attempt.Writes.Select(w => new DocumentChange(w.Key, w.Value.Content, CommittedExpiry(w.Key, w.Value))).ToArray());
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
                    _documents[key] = new Entry(write.Content, ++_versionSequence, CommittedExpiry(key, write));
                }
            }

            return true;
        }
    }

    private static JsonObject Clone(JsonObject content) => (JsonObject)content.DeepClone();

    /// <summary>Expiry of a committed transactional write: none, or the replaced entry's with <see cref="TransactionalReplaceKeepsExpiry"/>.</summary>
    private DateTimeOffset? CommittedExpiry(DocumentKey key, PendingWrite write) =>
        TransactionalReplaceKeepsExpiry && write.ExpectedVersion != 0 && _documents.TryGetValue(key, out var replaced) ? replaced.ExpiresAt : null;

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
