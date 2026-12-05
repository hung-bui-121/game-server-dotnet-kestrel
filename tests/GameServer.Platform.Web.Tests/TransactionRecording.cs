using System.Text.Json.Nodes;
using GameServer.Platform.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Records the keys of every transaction bundle read of a host's <see cref="ITransactionalDocumentStore"/> (slice 028 T003 login golden
/// pins, the counterpart of the Platform tests' <c>RecordingStore</c> for HTTP hosts). <see cref="Install"/> decorates the store the host
/// registered, so the in-memory and the File store are both recorded.
/// </summary>
public sealed class TransactionRecording
{
    private readonly object _gate = new();
    private readonly List<IReadOnlyList<DocumentKey>> _reads = [];

    /// <summary>The keys of every transaction <c>GetManyAsync</c>, in call order.</summary>
    public IReadOnlyList<IReadOnlyList<DocumentKey>> ReadKeys
    {
        get
        {
            lock (_gate)
            {
                return [.. _reads];
            }
        }
    }

    /// <summary>Awaited after each transaction bundle read with its keys (race tests hold a transaction here).</summary>
    public Func<IReadOnlyList<DocumentKey>, Task>? AfterRead { get; set; }

    public void Clear()
    {
        lock (_gate)
        {
            _reads.Clear();
        }
    }

    /// <summary>Replaces the registered <see cref="ITransactionalDocumentStore"/> with a recording decorator of it.</summary>
    public void Install(IServiceCollection services)
    {
        var registered = services.Last(d => d.ServiceType == typeof(ITransactionalDocumentStore));
        services.Remove(registered);
        services.AddSingleton<ITransactionalDocumentStore>(sp => new Store(this, Resolve(registered, sp)));
    }

    private static ITransactionalDocumentStore Resolve(ServiceDescriptor registered, IServiceProvider services) =>
        (ITransactionalDocumentStore)(registered.ImplementationInstance
            ?? registered.ImplementationFactory?.Invoke(services)
            ?? ActivatorUtilities.CreateInstance(services, registered.ImplementationType!));

    private void Record(IReadOnlyList<DocumentKey> keys)
    {
        lock (_gate)
        {
            _reads.Add([.. keys]);
        }
    }

    private sealed class Store(TransactionRecording recording, ITransactionalDocumentStore inner) : ITransactionalDocumentStore
    {
        public Task<T> RunTransactionAsync<T>(Func<ITransactionContext, Task<T>> body, TransactionRunOptions options) =>
            inner.RunTransactionAsync(tx => body(new Context(recording, tx)), options);

        public Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken) => inner.GetAsync(key, cancellationToken);

        public Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys, CancellationToken cancellationToken) =>
            inner.GetManyAsync(keys, cancellationToken);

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
    }

    private sealed class Context(TransactionRecording recording, ITransactionContext tx) : ITransactionContext
    {
        public async Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys)
        {
            recording.Record(keys);
            var documents = await tx.GetManyAsync(keys);
            if (recording.AfterRead is { } afterRead)
            {
                await afterRead(keys);
            }

            return documents;
        }

        public Task InsertAsync(DocumentKey key, JsonObject content) => tx.InsertAsync(key, content);

        public Task ReplaceAsync(StoredDocument existing, JsonObject content) => tx.ReplaceAsync(existing, content);

        public Task RemoveAsync(StoredDocument existing) => tx.RemoveAsync(existing);
    }
}
