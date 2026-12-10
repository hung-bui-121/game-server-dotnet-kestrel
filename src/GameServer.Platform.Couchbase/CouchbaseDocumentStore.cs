using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Couchbase;
using Couchbase.Client.Transactions;
using Couchbase.Client.Transactions.Config;
using Couchbase.KeyValue;
using Couchbase.KeyValue.RangeScan;
using Couchbase.Core.Exceptions.Query;
using Couchbase.Query;
using GameServer.Aggregates;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using CbCasMismatch = Couchbase.Core.Exceptions.CasMismatchException;
using CbDocumentExists = Couchbase.Core.Exceptions.KeyValue.DocumentExistsException;
using CbDocumentNotFound = Couchbase.Core.Exceptions.KeyValue.DocumentNotFoundException;
using CbFeatureNotAvailable = Couchbase.Core.Exceptions.FeatureNotAvailableException;
using CbRequestCanceled = Couchbase.Core.Exceptions.RequestCanceledException;
using CbTemporaryFailure = Couchbase.Core.Exceptions.TemporaryFailureException;
using CbTimeout = Couchbase.Core.Exceptions.TimeoutException;
using CbTransactionAmbiguous = Couchbase.Client.Transactions.Error.TransactionCommitAmbiguousException;
using CbTransactionExpired = Couchbase.Client.Transactions.Error.TransactionExpiredException;
using CbTransactionFailed = Couchbase.Client.Transactions.Error.TransactionFailedException;

namespace GameServer.Platform.Couchbase;

/// <summary>
/// <see cref="ITransactionalDocumentStore"/> and <see cref="IKeyValueStore"/> on Couchbase (DAT-04, DAT-09, DAT-11,
/// CMD-05). The only component of the framework that calls the Couchbase SDK.
/// </summary>
public sealed class CouchbaseDocumentStore(CouchbaseConnection connection)
    : ITransactionalDocumentStore, IKeyValueStore, IPagedQueryStore, IMaintenanceQueryStore, IMaintenanceScanStore, ITransactionOnlyAwareStore,
        IStateFormatAwareStore
{
    private IReadOnlySet<string> _transactionOnly = new HashSet<string>(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, AggregateStateStorage>? _aggregateStates;

    /// <summary>Collections that refuse plain key-value writes (set at startup from the module registry).</summary>
    public void UseTransactionOnlyCollections(IReadOnlySet<string> collections) => _transactionOnly = collections;

    /// <summary>State type and format per aggregate collection (set at startup from the module registry; review r1 M7, r2 m1).</summary>
    public void UseAggregateStates(IReadOnlyDictionary<string, AggregateStateStorage> states) => _aggregateStates = states;

    private const int CasRetries = 5;

    /// <summary>N1QL error code of a statement on a missing keyspace (collection).</summary>
    private const int KeyspaceNotFoundCode = 12003;

    /// <summary>Couchbase reads an expiry of zero as "the document never expires".</summary>
    private static readonly TimeSpan NoExpiry = TimeSpan.Zero;

    public async Task<T> RunTransactionAsync<T>(Func<ITransactionContext, Task<T>> body, TransactionRunOptions options)
    {
        var cluster = await connection.GetClusterAsync();
        T result = default!;
        Exception? bodyException = null;
        try
        {
            await cluster.Transactions.RunAsync(
                async attempt =>
                {
                    bodyException = null;
                    try
                    {
                        result = await body(new CouchbaseTransactionContext(attempt, connection));
                    }
                    catch (Exception ex)
                    {
                        // Remember what the body threw; the SDK may wrap it in a way that hides it (review B1).
                        bodyException = ex;
                        throw;
                    }
                },
                PerTransactionConfigBuilder.Create().Timeout(options.Expiration).Build());
            return result;
        }
        catch (CbTransactionAmbiguous ex)
        {
            throw new TransactionCommitAmbiguousException("Couchbase reported an ambiguous commit.", ex);
        }
        catch (CbTransactionExpired ex)
        {
            throw new TransactionConflictExpiredException("Couchbase transaction expired.", ex);
        }
        catch (CbTransactionFailed ex)
        {
            // Exceptions thrown by the body itself are rethrown unchanged (contract of ITransactionalDocumentStore).
            if (bodyException is not null && !CouchbaseErrors.IsSdkException(bodyException))
            {
                ExceptionDispatchInfo.Capture(bodyException).Throw();
            }

            throw new TransactionFailedException("Couchbase transaction failed.", ex) { IsTransient = CouchbaseErrors.ContainsTransient(ex) };
        }
    }

    public async Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken)
    {
        var collection = await connection.GetCollectionAsync(key.Collection);
        try
        {
            var result = await collection.GetAsync(key.Key, new GetOptions().CancellationToken(cancellationToken));
            return new StoredDocument(key, result.ContentAs<JsonObject>()!, result.Cas);
        }
        catch (CbDocumentNotFound)
        {
            return null;
        }
        catch (Exception ex) when (CouchbaseErrors.IsTransientRead(ex, cancellationToken))
        {
            throw new TransientStoreException($"Couchbase did not answer the read of {key}: {ex.GetType().Name}.", ex);
        }
    }

    public async Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys, CancellationToken cancellationToken) =>
        await Task.WhenAll(keys.Select(k => GetAsync(k, cancellationToken)));

    public async Task<bool> InsertIfAbsentAsync(DocumentKey key, JsonObject content, CancellationToken cancellationToken)
    {
        var collection = await connection.GetCollectionAsync(key.Collection);
        try
        {
            await collection.InsertAsync(key.Key, content, new InsertOptions().Durability(DurabilityLevel.Majority).CancellationToken(cancellationToken));
            return true;
        }
        catch (CbDocumentExists)
        {
            return false;
        }
    }

    /// <summary>
    /// One sub-document mutation removes the relayed fields and sets the expiry (research R1: a transaction cannot set an expiry,
    /// this mutation of the committed receipt can). Only fields present are removed: a remove of a missing path fails the whole
    /// mutation. A receipt with nothing left to remove gets the expiry through a rewrite of its own commit time under the same CAS
    /// (a touch has no CAS and could give the expiry to a receipt that superseded this one). Durability (review r1 M5): none for a
    /// pending receipt, whose lost strip leaves it pending for the sweeper (consumers are idempotent, the expiry goes with the
    /// strip); majority for a finished one (the purge's re-finish), which nothing would finish again.
    /// </summary>
    public Task<ReceiptMarkOutcome> MarkOutboxRelayedAsync(DocumentKey receiptKey, DateTimeOffset committedAt, TimeSpan expiry, CancellationToken cancellationToken) =>
        MutateCommittedReceiptAsync(
            receiptKey,
            content =>
            {
                if (!ReceiptDocument.IsCommittedAt(content, committedAt))
                {
                    return null;
                }

                var fields = ReceiptDocument.FieldsRemovedOnRelay(content);
                var durability = ReceiptDocument.IsPending(content) ? DurabilityLevel.None : DurabilityLevel.Majority;
                if (fields.Count == 0)
                {
                    var committedAtUtc = content["committedAtUtc"]!.GetValue<string>();
                    return new ReceiptMutation(specs => specs.Replace("committedAtUtc", committedAtUtc), expiry, durability);
                }

                return new ReceiptMutation(
                    specs =>
                    {
                        foreach (var field in fields)
                        {
                            specs.Remove(field);
                        }
                    },
                    expiry,
                    durability);
            },
            cancellationToken);

    /// <summary>Only on the pending receipt committed at <paramref name="committedAt"/>; clears any expiry (review r1 M1, M2).</summary>
    public Task<ReceiptMarkOutcome> MarkOutboxFailedAsync(
        DocumentKey receiptKey,
        DateTimeOffset committedAt,
        int attempts,
        DateTimeOffset nextAttemptAt,
        bool deadLetter,
        CancellationToken cancellationToken) =>
        MutateCommittedReceiptAsync(
            receiptKey,
            content => IsPendingCommit(content, committedAt)
                ? new ReceiptMutation(
                    specs => specs
                        .Upsert("outboxAttempts", attempts)
                        .Upsert("outboxNextAttemptAtUtc", AggregateDocumentSerializer.FormatTime(nextAttemptAt))
                        .Upsert("outboxDeadLetter", deadLetter),
                    NoExpiry,
                    DurabilityLevel.Majority)
                : null,
            cancellationToken);

    /// <summary>Rewrites <c>outboxPending = true</c> with an explicit "no expiry" under the CAS (review r1 M2).</summary>
    public Task<ReceiptMarkOutcome> ClearPendingReceiptExpiryAsync(DocumentKey receiptKey, DateTimeOffset committedAt, CancellationToken cancellationToken) =>
        MutateCommittedReceiptAsync(
            receiptKey,
            content => IsPendingCommit(content, committedAt)
                ? new ReceiptMutation(specs => specs.Replace("outboxPending", true), NoExpiry, DurabilityLevel.Majority)
                : null,
            cancellationToken);

    /// <summary>
    /// N1QL of <see cref="QueryPendingOutboxAsync"/> (internal for the EXPLAIN checks of the integration tests). Its
    /// <c>outboxPending</c> and <c>outboxDeadLetter</c> predicates are the WHERE of <see cref="CouchbaseProvisioner.OutboxDueIndex"/>
    /// (<see cref="CouchbaseSchema.OutboxDueCondition"/>), so that index serves it without an entry per dead letter.
    /// </summary>
    internal const string PendingOutboxStatement =
        "SELECT META(r).id AS id, r AS doc FROM receipts AS r " +
        "WHERE r.outboxPending = true AND r.committedAtUtc < $before " +
        "AND IFMISSINGORNULL(r.outboxDeadLetter, false) = false " +
        "AND (r.outboxNextAttemptAtUtc IS MISSING OR r.outboxNextAttemptAtUtc IS NULL OR r.outboxNextAttemptAtUtc <= $now) " +
        "ORDER BY r.committedAtUtc LIMIT $limit";

    public async Task<IReadOnlyList<StoredDocument>> QueryPendingOutboxAsync(
        DateTimeOffset committedBefore,
        DateTimeOffset now,
        int limit,
        CancellationToken cancellationToken)
    {
        var scope = await connection.GetScopeAsync();
        var result = await scope.QueryAsync<PendingRow>(
            PendingOutboxStatement,
            new QueryOptions()
                .Parameter("before", AggregateDocumentSerializer.FormatTime(committedBefore))
                .Parameter("now", AggregateDocumentSerializer.FormatTime(now))
                .Parameter("limit", limit)
                .ScanConsistency(QueryScanConsistency.RequestPlus)
                .CancellationToken(cancellationToken));

        var rows = new List<StoredDocument>();
        await foreach (var row in result.Rows.WithCancellation(cancellationToken))
        {
            rows.Add(new StoredDocument(new DocumentKey("receipts", row.Id), row.Doc, null));
        }

        return rows;
    }

    public async Task<Page> QueryPageAsync(PagedQuery query, CancellationToken cancellationToken)
    {
        query.Validate();
        var after = PageCursor.Decode(query.Cursor);
        var statement = PageStatement(query, after is not null);
        var options = new QueryOptions()
            .Parameter("value", query.FilterValue)
            .Parameter("limit", query.PageSize + 1)
            .ScanConsistency(QueryScanConsistency.RequestPlus)
            .CancellationToken(cancellationToken);
        if (after is not null)
        {
            options.Parameter("cv", after.Value).Parameter("ck", after.Key);
        }

        var scope = await connection.GetScopeAsync();
        var result = await scope.QueryAsync<PagedRow>(statement, options);
        var rows = new List<PagedRow>();
        await foreach (var row in result.Rows.WithCancellation(cancellationToken))
        {
            rows.Add(row);
        }

        var items = rows.Take(query.PageSize).Select(r => new StoredDocument(new DocumentKey(query.Collection, r.Id), r.Doc, null)).ToArray();
        var next = rows.Count > query.PageSize ? new PageCursor(rows[query.PageSize - 1].Ord, rows[query.PageSize - 1].Id).Encode() : null;
        return new Page(items, next);
    }

    /// <summary>
    /// One range scan of the due index. For <see cref="DueTimeFormat.UnixMilliseconds"/>, range scans over the numbers and over the
    /// ISO strings of documents written before the aggregate switched to compact (two statements rather than one OR: numbers sort
    /// before strings, so a single range up to the ISO value would scan every number, due or not): first the strings' share
    /// (<see cref="DueQuery.LegacyStringShare"/>, so a backlog of due numbers cannot starve them, review r2 m4), then the numbers up to
    /// the rest of the limit, then, when the share was full and the numbers left room, the strings again up to that room (a superset
    /// of the first strings scan, which it replaces). Returned numbers first, then strings, each oldest first.
    /// </summary>
    public async Task<IReadOnlyList<StoredDocument>> QueryDueAsync(DueQuery query, CancellationToken cancellationToken)
    {
        query.Validate(_aggregateStates);
        var strings = new List<StoredDocument>();
        if (query.Format != DueTimeFormat.UnixMilliseconds)
        {
            await QueryDueRangeAsync(query, numbers: false, query.Limit, strings, cancellationToken);
            return strings;
        }

        var share = query.LegacyStringShare;
        await QueryDueRangeAsync(query, numbers: false, share, strings, cancellationToken);
        var rows = new List<StoredDocument>();
        if (strings.Count < query.Limit)
        {
            await QueryDueRangeAsync(query, numbers: true, query.Limit - strings.Count, rows, cancellationToken);
        }

        if (strings.Count == share && rows.Count + strings.Count < query.Limit)
        {
            strings.Clear();
            await QueryDueRangeAsync(query, numbers: false, query.Limit - rows.Count, strings, cancellationToken);
        }

        rows.AddRange(strings);
        return rows;
    }

    private async Task QueryDueRangeAsync(DueQuery query, bool numbers, int limit, List<StoredDocument> rows, CancellationToken cancellationToken)
    {
        var options = new QueryOptions()
            .Parameter("limit", limit)
            .ScanConsistency(QueryScanConsistency.RequestPlus)
            .CancellationToken(cancellationToken);
        if (numbers)
        {
            options.Parameter("now", query.NowMilliseconds);
        }
        else
        {
            options.Parameter("now", query.NowValue);
        }

        var scope = await connection.GetScopeAsync();
        var result = await scope.QueryAsync<PendingRow>(DueStatement(query, numbers), options);
        await foreach (var row in result.Rows.WithCancellation(cancellationToken))
        {
            rows.Add(new StoredDocument(new DocumentKey(query.Collection, row.Id), row.Doc, null));
        }
    }

    public async Task<IReadOnlyList<DocumentKey>> QueryReferencesAsync(ReferenceQuery query, CancellationToken cancellationToken)
    {
        query.Validate();
        var options = new QueryOptions()
            .Parameter("value", query.Value)
            .Parameter("limit", query.Limit)
            .ScanConsistency(QueryScanConsistency.RequestPlus)
            .CancellationToken(cancellationToken);
        if (query.AfterKey is not null)
        {
            options.Parameter("after", query.AfterKey);
        }

        var scope = await connection.GetScopeAsync();
        var keys = new List<DocumentKey>();
        try
        {
            var result = await scope.QueryAsync<string>(ReferenceStatement(query), options);
            await foreach (var id in result.Rows.WithCancellation(cancellationToken))
            {
                keys.Add(new DocumentKey(query.Collection, id));
            }
        }
        catch (CouchbaseException ex) when (IsKeyspaceNotFound(ex))
        {
            throw new CollectionNotProvisionedException(query.Collection, ex);
        }

        return keys;
    }

    public IAsyncEnumerable<string> ScanKeysAsync(KeyScanQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        query.Validate();
        return ScanKeysCoreAsync(query, cancellationToken);
    }

    /// <summary>
    /// One KV range scan, ids only (slice 025 FR-015): the SDK runs one stream per vbucket and the ids are yielded as they arrive,
    /// never buffered or sorted here. A prefix scan for a prefix, the whole key range for none.
    /// </summary>
    private async IAsyncEnumerable<string> ScanKeysCoreAsync(KeyScanQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var collection = await connection.GetCollectionAsync(query.Collection);
        IScanType scanType = query.Prefix.Length == 0 ? new RangeScan() : new PrefixScan(query.Prefix);
        var results = collection.ScanAsync(scanType, new ScanOptions().IdsOnly(true).Token(cancellationToken));
        await foreach (var id in ScanIdsAsync(results, query.Collection, cancellationToken))
        {
            yield return id;
        }
    }

    /// <summary>
    /// The ids of a range scan stream, SDK failures mapped: an unknown collection → <see cref="CollectionNotProvisionedException"/>;
    /// a server without range scan (before 7.6) → <see cref="NotSupportedException"/> with a <c>Fix:</c> (internal for the
    /// server-less mapping test, 025 review r1).
    /// </summary>
    internal static async IAsyncEnumerable<string> ScanIdsAsync(
        IAsyncEnumerable<IScanResult> results, string collectionName, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        await using var enumerator = results.GetAsyncEnumerator(cancellationToken);
        while (true)
        {
            string id;
            try
            {
                if (!await enumerator.MoveNextAsync())
                {
                    yield break;
                }

                id = enumerator.Current.Id;
            }
            catch (Exception ex) when (CouchbaseCollectionProbe.IsUnknownCollection(ex))
            {
                throw new CollectionNotProvisionedException(collectionName, ex);
            }
            catch (CbFeatureNotAvailable ex)
            {
                throw new NotSupportedException(
                    $"Key scan of collection '{collectionName}' failed: KV range scan needs Couchbase Server 7.6 or later. " +
                    "Fix: upgrade the cluster to Couchbase Server 7.6+, or list these documents with a field and an index (ReferenceQuery).",
                    ex);
            }

            yield return id;
        }
    }

    /// <summary>N1QL 12003 "Keyspace not found": the collection the statement names does not exist.</summary>
    private static bool IsKeyspaceNotFound(CouchbaseException exception) =>
        exception.Context is IQueryErrorContext { Errors: { } errors } && errors.Any(e => e.Code == KeyspaceNotFoundCode);

    /// <summary>
    /// N1QL of <see cref="QueryPageAsync"/>, after a cursor or not (internal for the EXPLAIN checks of the integration tests). Order
    /// and compare on the raw field (strings only) so an index (filter, order, META().id) serves the ORDER BY and the LIMIT is pushed
    /// down: each page reads pageSize + 1 index entries.
    /// </summary>
    internal static string PageStatement(PagedQuery query, bool afterCursor)
    {
        var filter = Path(query.FilterField);
        var order = Path(query.OrderByField);
        var direction = query.Descending ? "DESC" : "ASC";
        var comparison = query.Descending ? "<" : ">";
        return
            $"SELECT META(d).id AS id, d AS doc, {order} AS ord FROM `{query.Collection}` AS d " +
            $"WHERE {filter} = $value AND IS_STRING({order}) " +
            (afterCursor ? $"AND ({order} {comparison} $cv OR ({order} = $cv AND META(d).id {comparison} $ck)) " : string.Empty) +
            $"ORDER BY {order} {direction}, META(d).id {direction} LIMIT $limit";
    }

    /// <summary>
    /// N1QL of <see cref="QueryDueAsync"/> over the string or the number values of the due field (internal for the EXPLAIN checks
    /// of the integration tests, PERF-07). The predicate repeats the partial index's WHERE (unset field IS NOT VALUED) so the index
    /// serves the query; the type test keeps values of the other JSON type out (N1QL compares across types by collation order).
    /// </summary>
    internal static string DueStatement(DueQuery query, bool numbers = false)
    {
        var due = Path(query.DueField);
        var type = numbers ? "IS_NUMBER" : "IS_STRING";

        // Numbers sort before strings: a literal lower bound keeps the string scan off the numeric entries of the index
        // (span ["", $now] instead of (null, $now]), so LIMIT can be pushed down (019 review r3 m1).
        var lowerBound = numbers ? string.Empty : $"AND {due} >= \"\" ";
        return
            $"SELECT META(d).id AS id, d AS doc FROM `{query.Collection}` AS d " +
            $"WHERE {due} <= $now {lowerBound}AND {type}({due}) " +
            (query.UnsetField is null ? string.Empty : $"AND {Path(query.UnsetField)} IS NOT VALUED ") +
            $"ORDER BY {due}, META(d).id LIMIT $limit";
    }

    /// <summary>
    /// N1QL of <see cref="QueryReferencesAsync"/> (internal for the EXPLAIN checks). (field, META().id) reference indexes serve
    /// the key range and the key order (PERF-07).
    /// </summary>
    internal static string ReferenceStatement(ReferenceQuery query) =>
        $"SELECT RAW META(d).id FROM `{query.Collection}` AS d WHERE {Path(query.Field)} = $value " +
        (query.AfterKey is null ? string.Empty : "AND META(d).id > $after ") +
        "ORDER BY META(d).id LIMIT $limit";

    private static string Path(string field) => "d." + string.Join('.', field.Split('.').Select(s => $"`{s}`"));

    async Task<bool> IKeyValueStore.InsertAsync(DocumentKey key, JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken)
    {
        KeyValueCollections.EnsureWritable(key, _transactionOnly);
        var collection = await connection.GetCollectionAsync(key.Collection);
        var options = new InsertOptions().Durability(DurabilityLevel.Majority).CancellationToken(cancellationToken);
        if (expiry is { } e)
        {
            options.Expiry(e);
        }

        try
        {
            await collection.InsertAsync(key.Key, content, options);
            return true;
        }
        catch (CbDocumentExists)
        {
            return false;
        }
    }

    async Task<bool> IKeyValueStore.ReplaceAsync(StoredDocument existing, JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken)
    {
        KeyValueCollections.EnsureWritable(existing.Key, _transactionOnly);
        var collection = await connection.GetCollectionAsync(existing.Key.Collection);
        var options = new ReplaceOptions().Cas((ulong)existing.Handle!).Durability(DurabilityLevel.Majority).CancellationToken(cancellationToken);
        if (expiry is { } e)
        {
            options.Expiry(e);
        }

        try
        {
            await collection.ReplaceAsync(existing.Key.Key, content, options);
            return true;
        }
        catch (Exception ex) when (ex is CbCasMismatch or CbDocumentNotFound)
        {
            return false;
        }
    }

    async Task IKeyValueStore.RemoveAsync(DocumentKey key, CancellationToken cancellationToken)
    {
        KeyValueCollections.EnsureWritable(key, _transactionOnly);
        var collection = await connection.GetCollectionAsync(key.Collection);
        try
        {
            await collection.RemoveAsync(key.Key, new RemoveOptions().Durability(DurabilityLevel.Majority).CancellationToken(cancellationToken));
        }
        catch (CbDocumentNotFound)
        {
        }
    }

    async Task<bool> IKeyValueStore.RemoveAsync(StoredDocument existing, CancellationToken cancellationToken)
    {
        KeyValueCollections.EnsureWritable(existing.Key, _transactionOnly);
        var collection = await connection.GetCollectionAsync(existing.Key.Collection);
        try
        {
            await collection.RemoveAsync(
                existing.Key.Key,
                new RemoveOptions().Cas((ulong)existing.Handle!).Durability(DurabilityLevel.Majority).CancellationToken(cancellationToken));
            return true;
        }
        catch (Exception ex) when (ex is CbCasMismatch or CbDocumentNotFound)
        {
            return false;
        }
    }

    async Task<bool> IKeyValueStore.TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken cancellationToken)
    {
        KeyValueExpiry.EnsureValidTouch(expiry);
        KeyValueCollections.EnsureWritable(key, _transactionOnly);
        var collection = await connection.GetCollectionAsync(key.Collection);
        try
        {
            // TouchOptions has no durability level: the new expiry is not majority-durable (documented on the interface).
            await collection.TouchAsync(key.Key, expiry ?? NoExpiry, new TouchOptions().CancellationToken(cancellationToken));
            return true;
        }
        catch (CbDocumentNotFound)
        {
            return false;
        }
    }

    private static bool IsPendingCommit(JsonObject content, DateTimeOffset committedAt) =>
        ReceiptDocument.IsPending(content) && ReceiptDocument.IsCommittedAt(content, committedAt);

    /// <summary>
    /// Sub-document update of a committed receipt guarded by the CAS of a fresh read (review M2): a receipt still being
    /// unstaged is invisible (not found) and left to the sweeper; a concurrent change retries. <paramref name="plan"/> sees the
    /// content read and returns null when the receipt is not the one to change (<see cref="ReceiptMarkOutcome.Skipped"/>). The
    /// expiry is always sent and the stored one never preserved (<c>PreserveTtl(false)</c>): <see cref="NoExpiry"/> clears it, so
    /// what the document had before (a transactional replace may keep it) never decides (review r1 M2).
    /// </summary>
    private async Task<ReceiptMarkOutcome> MutateCommittedReceiptAsync(
        DocumentKey receiptKey,
        Func<JsonObject, ReceiptMutation?> plan,
        CancellationToken cancellationToken)
    {
        var collection = await connection.GetCollectionAsync(receiptKey.Collection);
        for (var attempt = 0; attempt < CasRetries; attempt++)
        {
            ulong cas;
            ReceiptMutation? mutation;
            try
            {
                var current = await collection.GetAsync(receiptKey.Key, new GetOptions().CancellationToken(cancellationToken));
                cas = current.Cas;
                mutation = plan(current.ContentAs<JsonObject>()!);
            }
            catch (CbDocumentNotFound)
            {
                return ReceiptMarkOutcome.Missing;
            }

            if (mutation is not { } change)
            {
                return ReceiptMarkOutcome.Skipped;
            }

            var options = new MutateInOptions()
                .Cas(cas)
                .Expiry(change.Expiry)
                .PreserveTtl(false)
                .Durability(change.Durability)
                .CancellationToken(cancellationToken);
            try
            {
                await collection.MutateInAsync(receiptKey.Key, change.Specs, options);
                return ReceiptMarkOutcome.Applied;
            }
            catch (CbCasMismatch)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(20 * (attempt + 1)), cancellationToken);
            }
            catch (CbDocumentNotFound)
            {
                // Expired or removed between the read and the mutation.
                return ReceiptMarkOutcome.Missing;
            }
        }

        return ReceiptMarkOutcome.Conflict;
    }

    /// <summary>A receipt mutation: the sub-document specs, the document expiry to set (<see cref="NoExpiry"/> = none) and the durability.</summary>
    private readonly record struct ReceiptMutation(Action<MutateInSpecBuilder> Specs, TimeSpan Expiry, DurabilityLevel Durability);

    private sealed class PagedRow
    {
        public string Id { get; set; } = string.Empty;

        public JsonObject Doc { get; set; } = [];

        public string Ord { get; set; } = string.Empty;
    }

    private sealed class PendingRow
    {
        public string Id { get; set; } = string.Empty;

        public JsonObject Doc { get; set; } = [];
    }
}

/// <summary>Transaction attempt wrapper. Operations are awaited sequentially as the SDK requires (V23).</summary>
internal sealed class CouchbaseTransactionContext(AttemptContext attempt, CouchbaseConnection connection) : ITransactionContext
{
    public async Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys)
    {
        var collections = new ICouchbaseCollection[keys.Count];
        for (var i = 0; i < keys.Count; i++)
        {
            collections[i] = await connection.GetCollectionAsync(keys[i].Collection);
        }

        return connection.Options.UseGetMulti
            ? await CouchbaseGetMultiAdapter.GetMultiAsync(attempt, keys, collections, connection.Transcoder)
            : await CouchbaseGetMultiAdapter.GetSequentialAsync(attempt, keys, collections);
    }

    public async Task InsertAsync(DocumentKey key, JsonObject content)
    {
        var collection = await connection.GetCollectionAsync(key.Collection);
        try
        {
            await attempt.InsertAsync(collection, key.Key, content);
        }
        catch (Exception ex) when (CouchbaseErrors.Contains<CbDocumentExists>(ex))
        {
            // Whatever wrapper the SDK uses, a duplicate insert becomes the platform's DocumentExistsException (review B1).
            throw new DocumentExistsException(key);
        }
    }

    public async Task ReplaceAsync(StoredDocument existing, JsonObject content) =>
        await attempt.ReplaceAsync(await WriteHandleAsync(existing), content);

    public async Task RemoveAsync(StoredDocument existing) =>
        await attempt.RemoveAsync(await WriteHandleAsync(existing));

    private async Task<TransactionGetResult> WriteHandleAsync(StoredDocument existing)
    {
        if (existing.Handle is TransactionGetResult current)
        {
            return current;
        }

        // GetMulti does not return a TransactionGetResult (SDK 3.10): fetch it, and refuse to overwrite a
        // document that changed since the bundle read, so no update is lost.
        var collection = await connection.GetCollectionAsync(existing.Key.Collection);
        var fetched = await attempt.GetAsync(collection, existing.Key.Key);
        if (!JsonNode.DeepEquals(fetched.ContentAs<JsonObject>(), existing.Content))
        {
            throw new StaleReadException(existing.Key);
        }

        return fetched;
    }
}

/// <summary>Inspection of SDK exception chains (InnerException and the transaction "Cause" property).</summary>
internal static class CouchbaseErrors
{
    public static bool IsSdkException(Exception exception) =>
        exception.GetType().Namespace?.StartsWith("Couchbase", StringComparison.Ordinal) == true;

    /// <summary>
    /// True for the SDK failures of a key-value read that pass on their own (SDK 3.10): a timeout
    /// (<see cref="CbTimeout"/>, the base of <c>UnambiguousTimeoutException</c> and <c>AmbiguousTimeoutException</c>), a
    /// <see cref="CbTemporaryFailure"/> (the server asked to retry later) and a <see cref="CbRequestCanceled"/> (the SDK gave the request
    /// up, e.g. its connection closed). A timeout whose retry reasons name an unknown collection or scope is a provisioning fault
    /// (<see cref="CouchbaseCollectionProbe.IsUnknownCollection"/>), not a transient one.
    /// </summary>
    public static bool IsTransient(Exception exception) =>
        (exception is CbTimeout or CbTemporaryFailure or CbRequestCanceled) && !CouchbaseCollectionProbe.IsUnknownCollection(exception);

    /// <summary>
    /// <see cref="IsTransient"/> for a read the caller still waits for: when <paramref name="callerToken"/> is cancelled the failure is the
    /// caller's own cancellation (a client that went away, the request timeout), whatever exception the SDK reports it with.
    /// </summary>
    public static bool IsTransientRead(Exception exception, CancellationToken callerToken) =>
        !callerToken.IsCancellationRequested && IsTransient(exception);

    /// <summary>True when <paramref name="exception"/> or an exception of its chain <see cref="IsTransient"/> (a failed transaction's cause).</summary>
    public static bool ContainsTransient(Exception exception) => Any(exception, IsTransient);

    public static bool Contains<TException>(Exception exception)
        where TException : Exception =>
        Any(exception, current => current is TException);

    private static bool Any(Exception exception, Func<Exception, bool> matches)
    {
        var seen = new HashSet<Exception>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<Exception>();
        pending.Push(exception);
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            if (!seen.Add(current))
            {
                continue;
            }

            if (matches(current))
            {
                return true;
            }

            if (current.InnerException is { } inner)
            {
                pending.Push(inner);
            }

            if (current.GetType().GetProperty("Cause")?.GetValue(current) is Exception cause)
            {
                pending.Push(cause);
            }
        }

        return false;
    }
}
