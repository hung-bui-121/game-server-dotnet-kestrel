using System.Text.Json.Nodes;

namespace GameServer.Platform.Persistence;

/// <summary>Key of a document inside the game scope <c>g_&lt;gameId&gt;</c>.</summary>
public readonly record struct DocumentKey(string Collection, string Key)
{
    public override string ToString() => $"{Collection}/{Key}";
}

/// <summary>A document as read from a store. <see cref="Handle"/> is store-specific (CAS, transaction get result).</summary>
public sealed class StoredDocument(DocumentKey key, JsonObject content, object? handle)
{
    public DocumentKey Key { get; } = key;

    /// <summary>Content; treat as read-only.</summary>
    public JsonObject Content { get; } = content;

    public object? Handle { get; } = handle;
}

public sealed record TransactionRunOptions(TimeSpan Expiration);

/// <summary>What a receipt mutation outside a transaction did (<see cref="ITransactionalDocumentStore.MarkOutboxRelayedAsync"/> and the others).</summary>
public enum ReceiptMarkOutcome
{
    /// <summary>The mutation was applied.</summary>
    Applied,

    /// <summary>No receipt under the key: it expired, was purged, or its commit is not visible yet.</summary>
    Missing,

    /// <summary>
    /// Nothing to do on the stored receipt: it is not the one the caller holds (a later commit superseded it), or the mutation
    /// needs a pending receipt and another relay finished it meanwhile.
    /// </summary>
    Skipped,

    /// <summary>The receipt changed under the CAS at every attempt; nothing was changed.</summary>
    Conflict,
}

/// <summary>
/// Minimal transactional document store used by the command runner (research R3).
/// Only <c>GameServer.Platform</c> may write <c>pa_*</c> and <c>receipts</c> through it (CMD-05).
/// </summary>
public interface ITransactionalDocumentStore
{
    /// <summary>
    /// Runs <paramref name="body"/> in one ACID transaction. The body may run several times.
    /// Exceptions thrown by the body roll the transaction back and are rethrown unchanged.
    /// Store failures surface as <see cref="TransactionCommitAmbiguousException"/>,
    /// <see cref="TransactionConflictExpiredException"/> or <see cref="TransactionFailedException"/>.
    /// </summary>
    Task<T> RunTransactionAsync<T>(Func<ITransactionContext, Task<T>> body, TransactionRunOptions options);

    /// <summary>Reads committed data outside a transaction (Read Committed).</summary>
    Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken);

    /// <summary>Reads several committed documents concurrently; result is aligned with <paramref name="keys"/>.</summary>
    Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys, CancellationToken cancellationToken);

    /// <summary>Inserts a projection document if absent. Returns false if it already existed.</summary>
    Task<bool> InsertIfAbsentAsync(DocumentKey key, JsonObject content, CancellationToken cancellationToken);

    /// <summary>
    /// Finishes a committed receipt whose outbox was delivered (slice 019 FR-003), guarded by the CAS of a fresh read: removes
    /// the fields <see cref="Commands.ReceiptDocument.FieldsRemovedOnRelay"/> lists and sets the document expiry to
    /// <paramref name="expiry"/> from now, in one mutation. A receipt with nothing left to remove only gets the expiry (a
    /// transactional rewrite of a finished receipt, the account purge's anonymization, may have dropped it). Only the receipt
    /// committed at <paramref name="committedAt"/> is changed: a receipt that superseded it under the same key (a resend after
    /// the replay window) is <see cref="ReceiptMarkOutcome.Skipped"/> (review r1 m2).
    /// </summary>
    Task<ReceiptMarkOutcome> MarkOutboxRelayedAsync(DocumentKey receiptKey, DateTimeOffset committedAt, TimeSpan expiry, CancellationToken cancellationToken);

    /// <summary>
    /// Records a failed relay (attempts, next attempt time, dead-letter flag) on the receipt committed at
    /// <paramref name="committedAt"/> while it is still pending; a receipt another relay finished meanwhile, or one that
    /// superseded it, is <see cref="ReceiptMarkOutcome.Skipped"/> (review r1 M1). The mutation sets "no expiry" explicitly: a
    /// pending or dead-lettered receipt never expires (review r1 M2).
    /// </summary>
    Task<ReceiptMarkOutcome> MarkOutboxFailedAsync(
        DocumentKey receiptKey,
        DateTimeOffset committedAt,
        int attempts,
        DateTimeOffset nextAttemptAt,
        bool deadLetter,
        CancellationToken cancellationToken);

    /// <summary>
    /// Removes any expiry from the receipt committed at <paramref name="committedAt"/> while it is still pending. The command
    /// runner calls it right after a commit that replaced an older, finished receipt under the same key (a resend after the replay
    /// window, before that receipt expired): whether a transactional replace keeps the old document expiry is store-specific,
    /// and the new receipt must not expire before its outbox is delivered (review r1 M2).
    /// </summary>
    Task<ReceiptMarkOutcome> ClearPendingReceiptExpiryAsync(DocumentKey receiptKey, DateTimeOffset committedAt, CancellationToken cancellationToken);

    /// <summary>
    /// Receipts with <c>outboxPending = true</c>, not dead-lettered, committed before <paramref name="committedBefore"/>
    /// and due (<c>outboxNextAttemptAtUtc</c> missing or ≤ <paramref name="now"/>), oldest first.
    /// </summary>
    Task<IReadOnlyList<StoredDocument>> QueryPendingOutboxAsync(DateTimeOffset committedBefore, DateTimeOffset now, int limit, CancellationToken cancellationToken);
}

/// <summary>
/// The collection a call names does not exist in the store: in memory, not declared; on Couchbase, a query on a missing keyspace
/// (N1QL error 12003). For a provisioned collection it is a provisioning fault; the account purge expects it for a retired
/// collection an operator dropped or a new database never had (slice 019 review r1 M4).
/// </summary>
public sealed class CollectionNotProvisionedException(string collection, Exception? innerException = null)
    : InvalidOperationException($"Collection '{collection}' is not provisioned (declare it in a ModuleDescriptor).", innerException)
{
    public string Collection { get; } = collection;
}

/// <summary>Store that must know the provisioned collections (in-memory mirrors Couchbase "collection not found").</summary>
public interface ICollectionAwareStore
{
    void UseCollections(IEnumerable<string> collections);
}

/// <summary>Store told at startup which collections refuse plain key-value writes (<c>CollectionSpec.TransactionOnly</c>).</summary>
public interface ITransactionOnlyAwareStore
{
    void UseTransactionOnlyCollections(IReadOnlySet<string> collections);
}

/// <summary>Marker for stores allowed only in Development/Test deployments (startup validation).</summary>
public interface IDevelopmentOnlyStore;

/// <summary>
/// Marker for public types that hand out the store's raw connection or contents outside the store interfaces (the Couchbase cluster
/// connection, the file store's backing store). A query handler may not take one (slice 020 review r2 m2).
/// </summary>
public interface IRawStoreAccess;

/// <summary>Operations available inside a transaction attempt. Call them sequentially (V23).</summary>
public interface ITransactionContext
{
    /// <summary>Bundle read (DAT-11); result is aligned with <paramref name="keys"/>, null when missing.</summary>
    Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys);

    Task InsertAsync(DocumentKey key, JsonObject content);

    Task ReplaceAsync(StoredDocument existing, JsonObject content);

    /// <summary>
    /// Removes a document read in this attempt. Later reads of the attempt see it missing; a concurrent write of the same
    /// document is a write-write conflict; a rollback keeps it (used by the account purge only, PRIV-01).
    /// </summary>
    Task RemoveAsync(StoredDocument existing);
}

/// <summary>The commit may or may not have happened (CMD-04).</summary>
public sealed class TransactionCommitAmbiguousException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Retries on conflicts ran until the expiration without committing (CMD-05).</summary>
public sealed class TransactionConflictExpiredException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The transaction definitely did not commit for a store reason.</summary>
public sealed class TransactionFailedException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>
    /// Set by the store when it knows the reason passes on its own (a timeout, a temporary failure of the store), so the same
    /// transaction may succeed a moment later; false for every other reason (permissions, an unknown collection) and when the store
    /// cannot tell.
    /// </summary>
    public bool IsTransient { get; init; }
}

/// <summary>
/// A read outside a transaction that the store did not answer for a passing reason (a timeout, a temporary failure, a read-only
/// transaction that failed or expired): nothing was read and nothing written, so the same read may succeed a moment later. A request
/// that meets it is answered the retryable <c>REQUEST_TIMEOUT</c> with <see cref="RetryAfterMs"/> and one Warning, never
/// <c>INTERNAL</c>. The outcomes of a transaction that writes (<see cref="TransactionCommitAmbiguousException"/> and the others) are
/// never reported as it.
/// </summary>
public sealed class TransientStoreException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The <c>retry_after_ms</c> of the answer: the delay of the request timeout policy, which answers the same code.</summary>
    public const int RetryAfterMs = 1000;
}

/// <summary>Insert of an existing key.</summary>
public sealed class DocumentExistsException(DocumentKey key) : Exception($"Document {key} already exists.")
{
    public DocumentKey Key { get; } = key;
}

/// <summary>
/// A document changed between the bundle read and the write of the same attempt (stores whose bundle read
/// returns no write handle). The command runner re-runs the command.
/// </summary>
public sealed class StaleReadException(DocumentKey key) : Exception($"Document {key} changed during the transaction.")
{
    public DocumentKey Key { get; } = key;
}
