using System.Text.Json.Nodes;
using GameServer.Platform.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 020 T006 (SC-001): counts what a host does with its store, whatever store it runs on (in-memory or File). <see cref="Install"/>
/// wraps the registered store services; <see cref="Reset"/> before the request under test, then read the counters.
/// </summary>
public sealed class CountingStore
{
    private int _reads;
    private int _writes;
    private int _transactions;
    private int _queries;
    private Func<Task>? _beforeNextCommit;
    private ReadGate? _beforeNextReadOf;

    /// <summary>Key-value reads outside transactions (get, get-many).</summary>
    public int Reads => Volatile.Read(ref _reads);

    /// <summary>Every write: transactional insert/replace/remove, key-value insert/replace/remove, insert-if-absent, receipt marks.</summary>
    public int Writes => Volatile.Read(ref _writes);

    public int Transactions => Volatile.Read(ref _transactions);

    /// <summary>N1QL-backed reads (pending outbox, paged, due and reference queries).</summary>
    public int Queries => Volatile.Read(ref _queries);

    /// <summary>Wraps the store registrations of <paramref name="services"/> (call it from a test host's <c>services</c> hook).</summary>
    public static CountingStore Install(IServiceCollection services)
    {
        var counting = new CountingStore();
        Decorate<ITransactionalDocumentStore>(services, inner => new Transactional(counting, inner));
        Decorate<IKeyValueStore>(services, inner => new KeyValue(counting, inner));
        Decorate<IPagedQueryStore>(services, inner => new Paged(counting, inner));
        Decorate<IMaintenanceQueryStore>(services, inner => new Maintenance(counting, inner));
        return counting;
    }

    /// <summary>
    /// Slice 028 T046: awaits <paramref name="action"/> once, at the end of the body of the next transaction attempt (its reads done and
    /// its writes staged, before the store commits them): e.g. let a login commit between the take-over's reads and its commit. The gate
    /// is cleared before the action runs, so the action's own transactions pass through.
    /// </summary>
    public void BeforeNextCommit(Func<Task> action) => Volatile.Write(ref _beforeNextCommit, action);

    /// <summary>
    /// Review r2 C1: awaits <paramref name="action"/> once, before the next read inside a transaction whose keys are all of
    /// <paramref name="collection"/> (e.g. a take-over's claim read, after its bundle read). The gate is cleared before the action runs, so
    /// the action's own transactions pass through.
    /// </summary>
    public void BeforeNextTransactionalReadOf(string collection, Func<Task> action) =>
        Volatile.Write(ref _beforeNextReadOf, new ReadGate(collection, action));

    public void Reset()
    {
        Interlocked.Exchange(ref _reads, 0);
        Interlocked.Exchange(ref _writes, 0);
        Interlocked.Exchange(ref _transactions, 0);
        Interlocked.Exchange(ref _queries, 0);
    }

    private static void Decorate<TService>(IServiceCollection services, Func<TService, TService> wrap)
        where TService : class
    {
        var descriptor = services.Last(d => d.ServiceType == typeof(TService));
        services.Remove(descriptor);
        services.AddSingleton(sp =>
        {
            var inner = descriptor.ImplementationInstance as TService
                ?? descriptor.ImplementationFactory?.Invoke(sp) as TService
                ?? (TService)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);
            return wrap(inner);
        });
    }

    private void Read() => Interlocked.Increment(ref _reads);

    private void Wrote() => Interlocked.Increment(ref _writes);

    private void Queried() => Interlocked.Increment(ref _queries);

    /// <summary>Forwards the startup hooks the host calls on the store it resolves.</summary>
    private abstract class Aware : ICollectionAwareStore, ITransactionOnlyAwareStore, IStateFormatAwareStore, IDevelopmentOnlyStore
    {
        protected abstract object Inner { get; }

        public void UseCollections(IEnumerable<string> collections) => (Inner as ICollectionAwareStore)?.UseCollections(collections);

        public void UseTransactionOnlyCollections(IReadOnlySet<string> collections) =>
            (Inner as ITransactionOnlyAwareStore)?.UseTransactionOnlyCollections(collections);

        public void UseAggregateStates(IReadOnlyDictionary<string, AggregateStateStorage> states) =>
            (Inner as IStateFormatAwareStore)?.UseAggregateStates(states);
    }

    private sealed class Transactional(CountingStore counts, ITransactionalDocumentStore inner) : Aware, ITransactionalDocumentStore
    {
        protected override object Inner => inner;

        public Task<T> RunTransactionAsync<T>(Func<ITransactionContext, Task<T>> body, TransactionRunOptions options)
        {
            Interlocked.Increment(ref counts._transactions);
            return inner.RunTransactionAsync(
                async tx =>
                {
                    var result = await body(new Context(counts, tx));
                    if (Interlocked.Exchange(ref counts._beforeNextCommit, null) is { } gate)
                    {
                        await gate();
                    }

                    return result;
                },
                options);
        }

        public Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken)
        {
            counts.Read();
            return inner.GetAsync(key, cancellationToken);
        }

        public Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys, CancellationToken cancellationToken)
        {
            counts.Read();
            return inner.GetManyAsync(keys, cancellationToken);
        }

        public Task<bool> InsertIfAbsentAsync(DocumentKey key, JsonObject content, CancellationToken cancellationToken)
        {
            counts.Wrote();
            return inner.InsertIfAbsentAsync(key, content, cancellationToken);
        }

        public Task<ReceiptMarkOutcome> MarkOutboxRelayedAsync(DocumentKey receiptKey, DateTimeOffset committedAt, TimeSpan expiry, CancellationToken cancellationToken)
        {
            counts.Wrote();
            return inner.MarkOutboxRelayedAsync(receiptKey, committedAt, expiry, cancellationToken);
        }

        public Task<ReceiptMarkOutcome> MarkOutboxFailedAsync(
            DocumentKey receiptKey,
            DateTimeOffset committedAt,
            int attempts,
            DateTimeOffset nextAttemptAt,
            bool deadLetter,
            CancellationToken cancellationToken)
        {
            counts.Wrote();
            return inner.MarkOutboxFailedAsync(receiptKey, committedAt, attempts, nextAttemptAt, deadLetter, cancellationToken);
        }

        public Task<ReceiptMarkOutcome> ClearPendingReceiptExpiryAsync(DocumentKey receiptKey, DateTimeOffset committedAt, CancellationToken cancellationToken)
        {
            counts.Wrote();
            return inner.ClearPendingReceiptExpiryAsync(receiptKey, committedAt, cancellationToken);
        }

        public Task<IReadOnlyList<StoredDocument>> QueryPendingOutboxAsync(DateTimeOffset committedBefore, DateTimeOffset now, int limit, CancellationToken cancellationToken)
        {
            counts.Queried();
            return inner.QueryPendingOutboxAsync(committedBefore, now, limit, cancellationToken);
        }
    }

    private sealed class Context(CountingStore counts, ITransactionContext tx) : ITransactionContext
    {
        public async Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys)
        {
            if (Volatile.Read(ref counts._beforeNextReadOf) is { } gate
                && keys.All(k => string.Equals(k.Collection, gate.Collection, StringComparison.Ordinal))
                && Interlocked.CompareExchange(ref counts._beforeNextReadOf, null, gate) == gate)
            {
                await gate.Action();
            }

            return await tx.GetManyAsync(keys);
        }

        public Task InsertAsync(DocumentKey key, JsonObject content)
        {
            counts.Wrote();
            return tx.InsertAsync(key, content);
        }

        public Task ReplaceAsync(StoredDocument existing, JsonObject content)
        {
            counts.Wrote();
            return tx.ReplaceAsync(existing, content);
        }

        public Task RemoveAsync(StoredDocument existing)
        {
            counts.Wrote();
            return tx.RemoveAsync(existing);
        }
    }

    private sealed record ReadGate(string Collection, Func<Task> Action);

    private sealed class KeyValue(CountingStore counts, IKeyValueStore inner) : Aware, IKeyValueStore
    {
        protected override object Inner => inner;

        public Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken)
        {
            counts.Read();
            return inner.GetAsync(key, cancellationToken);
        }

        public Task<bool> InsertAsync(DocumentKey key, JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken)
        {
            counts.Wrote();
            return inner.InsertAsync(key, content, expiry, cancellationToken);
        }

        public Task<bool> ReplaceAsync(StoredDocument existing, JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken)
        {
            counts.Wrote();
            return inner.ReplaceAsync(existing, content, expiry, cancellationToken);
        }

        public Task RemoveAsync(DocumentKey key, CancellationToken cancellationToken)
        {
            counts.Wrote();
            return inner.RemoveAsync(key, cancellationToken);
        }

        public Task<bool> RemoveAsync(StoredDocument existing, CancellationToken cancellationToken)
        {
            counts.Wrote();
            return inner.RemoveAsync(existing, cancellationToken);
        }

        public Task<bool> TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken cancellationToken)
        {
            counts.Wrote();
            return inner.TouchAsync(key, expiry, cancellationToken);
        }
    }

    private sealed class Paged(CountingStore counts, IPagedQueryStore inner) : Aware, IPagedQueryStore
    {
        protected override object Inner => inner;

        public Task<Page> QueryPageAsync(PagedQuery query, CancellationToken cancellationToken)
        {
            counts.Queried();
            return inner.QueryPageAsync(query, cancellationToken);
        }
    }

    private sealed class Maintenance(CountingStore counts, IMaintenanceQueryStore inner) : Aware, IMaintenanceQueryStore
    {
        protected override object Inner => inner;

        public Task<IReadOnlyList<StoredDocument>> QueryDueAsync(DueQuery query, CancellationToken cancellationToken)
        {
            counts.Queried();
            return inner.QueryDueAsync(query, cancellationToken);
        }

        public Task<IReadOnlyList<DocumentKey>> QueryReferencesAsync(ReferenceQuery query, CancellationToken cancellationToken)
        {
            counts.Queried();
            return inner.QueryReferencesAsync(query, cancellationToken);
        }
    }
}
