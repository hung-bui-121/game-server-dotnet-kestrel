using System.Text.Json.Nodes;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Tests.Infrastructure;

/// <summary>
/// Records the operations of transaction attempts (<c>read a,b</c>, <c>insert c</c>, <c>replace c</c>, <c>remove c</c>) and lets a test act
/// between them; a staging spy for the "rules before staging" tests.
/// </summary>
public sealed class RecordingStore(ITransactionalDocumentStore inner) : ITransactionalDocumentStore
{
    public List<string> Operations { get; } = [];

    /// <summary>The keys of every transaction <c>GetManyAsync</c>, in call order (slice 024 golden pins).</summary>
    public List<IReadOnlyList<DocumentKey>> ReadKeys { get; } = [];

    /// <summary>Every transaction insert with its content as JSON text, in call order (slice 024 golden pins).</summary>
    public List<(DocumentKey Key, string Json)> Inserts { get; } = [];

    public int BodyRuns { get; private set; }

    public Func<IReadOnlyList<DocumentKey>, Task>? AfterRead { get; set; }

    public Func<DocumentKey, Task>? AfterInsert { get; set; }

    /// <summary>Profile inserts that report "document exists" (as Couchbase does for a lost insert race) before reaching the store.</summary>
    public int InsertRacesToFake { get; set; }

    /// <summary>The collection whose inserts <see cref="InsertRacesToFake"/> fails (default <c>pa_profile</c>).</summary>
    public string InsertRaceCollection { get; set; } = "pa_profile";

    /// <summary>Runs once after the next <see cref="GetAsync"/> read its document (e.g. the runner's fast replay check), then clears.</summary>
    public Func<DocumentKey, Task>? AfterGet { get; set; }

    public Task<T> RunTransactionAsync<T>(Func<ITransactionContext, Task<T>> body, TransactionRunOptions options) =>
        inner.RunTransactionAsync(
            tx =>
            {
                BodyRuns++;
                return body(new RecordingContext(this, tx));
            },
            options);

    /// <summary>Key-value reads outside transactions (<see cref="GetAsync"/>, <see cref="GetManyAsync"/>).</summary>
    public int Reads { get; private set; }

    /// <summary>
    /// Every key-value read outside transactions, in call order: <c>get collection/key</c> or <c>getMany collection/key,…</c> (slice 026
    /// T002 snapshot read-key pins).
    /// </summary>
    public List<string> KeyValueReads { get; } = [];

    public async Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken)
    {
        Reads++;
        KeyValueReads.Add("get " + key);
        var document = await inner.GetAsync(key, cancellationToken);
        if (AfterGet is { } afterGet)
        {
            AfterGet = null;
            await afterGet(key);
        }

        return document;
    }

    public Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys, CancellationToken cancellationToken)
    {
        Reads++;
        KeyValueReads.Add("getMany " + string.Join(",", keys));
        return inner.GetManyAsync(keys, cancellationToken);
    }

    public Task<bool> InsertIfAbsentAsync(DocumentKey key, JsonObject content, CancellationToken cancellationToken) =>
        inner.InsertIfAbsentAsync(key, content, cancellationToken);

    public Task<ReceiptMarkOutcome> MarkOutboxRelayedAsync(DocumentKey receiptKey, DateTimeOffset committedAt, TimeSpan expiry, CancellationToken cancellationToken) =>
        inner.MarkOutboxRelayedAsync(receiptKey, committedAt, expiry, cancellationToken);

    public Task<ReceiptMarkOutcome> MarkOutboxFailedAsync(
        DocumentKey receiptKey,
        DateTimeOffset committedAt,
        int attempts,
        DateTimeOffset nextAttemptAt,
        bool deadLetter,
        CancellationToken cancellationToken) =>
        inner.MarkOutboxFailedAsync(receiptKey, committedAt, attempts, nextAttemptAt, deadLetter, cancellationToken);

    public Task<ReceiptMarkOutcome> ClearPendingReceiptExpiryAsync(DocumentKey receiptKey, DateTimeOffset committedAt, CancellationToken cancellationToken) =>
        inner.ClearPendingReceiptExpiryAsync(receiptKey, committedAt, cancellationToken);

    public Task<IReadOnlyList<StoredDocument>> QueryPendingOutboxAsync(DateTimeOffset committedBefore, DateTimeOffset now, int limit, CancellationToken cancellationToken) =>
        inner.QueryPendingOutboxAsync(committedBefore, now, limit, cancellationToken);

    private sealed class RecordingContext(RecordingStore store, ITransactionContext tx) : ITransactionContext
    {
        public async Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys)
        {
            store.Operations.Add("read " + string.Join(",", keys.Select(k => k.Collection)));
            store.ReadKeys.Add([.. keys]);
            var documents = await tx.GetManyAsync(keys);
            if (store.AfterRead is { } afterRead)
            {
                await afterRead(keys);
            }

            return documents;
        }

        public async Task InsertAsync(DocumentKey key, JsonObject content)
        {
            store.Operations.Add("insert " + key.Collection);
            store.Inserts.Add((key, content.ToJsonString()));
            if (key.Collection == store.InsertRaceCollection && store.InsertRacesToFake > 0)
            {
                store.InsertRacesToFake--;
                throw new DocumentExistsException(key);
            }

            await tx.InsertAsync(key, content);
            if (store.AfterInsert is { } afterInsert)
            {
                await afterInsert(key);
            }
        }

        public Task ReplaceAsync(StoredDocument existing, JsonObject content)
        {
            store.Operations.Add("replace " + existing.Key.Collection);
            return tx.ReplaceAsync(existing, content);
        }

        public Task RemoveAsync(StoredDocument existing)
        {
            store.Operations.Add("remove " + existing.Key.Collection);
            return tx.RemoveAsync(existing);
        }
    }
}
