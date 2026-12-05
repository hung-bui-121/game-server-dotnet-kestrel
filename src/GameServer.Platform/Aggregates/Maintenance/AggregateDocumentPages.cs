using System.Runtime.CompilerServices;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Aggregates.Maintenance;

/// <summary>
/// The stored documents of one aggregate collection in pages (slice 026 FR-061): one pass of <see cref="IMaintenanceScanStore.ScanKeysAsync"/>
/// over the collection, streamed (never the whole key list in memory), each page of keys read with one <c>GetManyAsync</c>. A key whose
/// document is gone when its page is read is skipped. The order is the scan's (unspecified), and a document written during the pass may be
/// missing (Couchbase scans the on-disk snapshot): a caller's per-document work is idempotent, and only a later pass that finds nothing to do
/// shows the work is complete.
/// </summary>
internal static class AggregateDocumentPages
{
    public static async IAsyncEnumerable<IReadOnlyList<StoredDocument>> ReadAsync(
        IMaintenanceScanStore scans,
        ITransactionalDocumentStore store,
        string collection,
        int pageSize,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(scans);
        ArgumentNullException.ThrowIfNull(store);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        var keys = new List<DocumentKey>(pageSize);
        await foreach (var key in scans.ScanKeysAsync(new KeyScanQuery(collection), cancellationToken))
        {
            keys.Add(new DocumentKey(collection, key));
            if (keys.Count == pageSize)
            {
                yield return await ReadPageAsync(store, keys, cancellationToken);
                keys = new List<DocumentKey>(pageSize);
            }
        }

        if (keys.Count > 0)
        {
            yield return await ReadPageAsync(store, keys, cancellationToken);
        }
    }

    private static async Task<IReadOnlyList<StoredDocument>> ReadPageAsync(
        ITransactionalDocumentStore store,
        IReadOnlyList<DocumentKey> keys,
        CancellationToken cancellationToken) =>
        [.. (await store.GetManyAsync(keys, cancellationToken)).OfType<StoredDocument>()];
}
