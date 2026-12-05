using System.Text.Json.Nodes;
using Couchbase.KeyValue;

namespace GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;

/// <summary>
/// Writes a key scan is sure to see (slice 025): <c>PersistToMajority</c> returns once the document is on disk, and a KV range scan
/// reads the vbuckets' on-disk snapshots. The wait is as long as the disk write queue ahead of the write: on a slow test disk
/// seconds, over the 5 s KV timeout, hence <see cref="PersistTimeout"/>.
/// </summary>
internal static class CouchbaseScanWrites
{
    /// <summary>
    /// Longest wait for one persisted write: the local test server drains its disk queue at a few hundred items/s, and the server
    /// accepts a durability timeout of at most 65 s.
    /// </summary>
    public static readonly TimeSpan PersistTimeout = TimeSpan.FromSeconds(60);

    public static async Task InsertPersistedAsync(CouchbaseFixture fixture, string collectionName, IEnumerable<string> keys, int inFlight = 100, TimeSpan? expiry = null)
    {
        var collection = await fixture.CollectionAsync(collectionName);
        var options = new InsertOptions().Durability(DurabilityLevel.PersistToMajority).Timeout(PersistTimeout).Expiry(expiry ?? TimeSpan.FromHours(1));
        foreach (var chunk in keys.Chunk(inFlight))
        {
            await Task.WhenAll(chunk.Select(k => collection.InsertAsync(k, new JsonObject { ["value"] = 1 }, options)));
        }
    }
}
