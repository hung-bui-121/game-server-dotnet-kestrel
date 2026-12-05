using System.Diagnostics;
using System.Text.Json.Nodes;
using Couchbase.KeyValue;
using Couchbase.KeyValue.RangeScan;

namespace GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;

/// <summary>
/// Writes a key scan is sure to see (slice 025). A KV range scan reads each vbucket's on-disk snapshot: a plain write is invisible
/// until the flusher persisted it, and even a <c>PersistToMajority</c> write may stay invisible for a moment after its ack (measured on
/// EE 7.6.13: 184, 191, 197, then 200 of 200 keys in the scans right after the acks). A scan consistent with the writes' mutation
/// tokens is no way out either: with the 100 000 tokens of the V-CB11 burst its <c>RangeScanCreate</c> never answered (15 min timeout,
/// disk queue long drained; SDK 3.10). So these helpers write without durability, then poll a plain scan of the written keys until it
/// shows the change, with growing delays and a bounded wait (025 review r1 m5).
/// </summary>
internal static class CouchbaseScanWrites
{
    /// <summary>Longest wait of a case for a change to reach the scan snapshot (a few keys persist within seconds).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(2);

    /// <summary>Longest wait after the V-CB11 burst of 100 000 inserts (the local test server persists a few hundred items/s).</summary>
    public static readonly TimeSpan BurstTimeout = TimeSpan.FromMinutes(15);

    private static readonly TimeSpan FirstPollDelay = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan LongestPollDelay = TimeSpan.FromSeconds(5);

    public static async Task InsertVisibleAsync(
        CouchbaseFixture fixture, string collectionName, IEnumerable<string> keys, int inFlight = 100, TimeSpan? expiry = null, TimeSpan? timeout = null)
    {
        var collection = await fixture.CollectionAsync(collectionName);
        var options = new InsertOptions().Expiry(expiry ?? TimeSpan.FromHours(1));
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var chunk in keys.Chunk(inFlight))
        {
            await Task.WhenAll(chunk.Select(k => collection.InsertAsync(k, new JsonObject { ["value"] = 1 }, options)));
            written.UnionWith(chunk);
        }

        var prefix = CommonPrefix(written);
        await PollAsync(
            async () => await CountWrittenAsync(collection, prefix, written) == written.Count,
            $"{written.Count} inserted key(s) under '{prefix}'",
            timeout);
    }

    /// <summary>Removes <paramref name="key"/>, then polls a scan of it until the removal is visible.</summary>
    public static async Task RemoveVisibleAsync(CouchbaseFixture fixture, string collectionName, string key)
    {
        var collection = await fixture.CollectionAsync(collectionName);
        await collection.RemoveAsync(key);
        await PollAsync(async () => !await ScanContainsAsync(collection, key), $"the removal of '{key}'");
    }

    /// <summary>
    /// Polls <paramref name="visible"/> until true: delays double from 100 ms up to 5 s; throws <see cref="TimeoutException"/> naming
    /// <paramref name="what"/> after <paramref name="timeout"/> (default <see cref="DefaultTimeout"/>).
    /// </summary>
    public static async Task PollAsync(Func<Task<bool>> visible, string what, TimeSpan? timeout = null)
    {
        var limit = timeout ?? DefaultTimeout;
        var delay = FirstPollDelay;
        var watch = Stopwatch.StartNew();
        while (!await visible())
        {
            if (watch.Elapsed > limit)
            {
                throw new TimeoutException($"A key scan did not show {what} after {limit}.");
            }

            await Task.Delay(delay);
            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, LongestPollDelay.Ticks));
        }
    }

    private static async Task<int> CountWrittenAsync(ICouchbaseCollection collection, string prefix, HashSet<string> written)
    {
        var count = 0;
        await foreach (var result in collection.ScanAsync(new PrefixScan(prefix), new ScanOptions().IdsOnly(true)))
        {
            if (written.Contains(result.Id))
            {
                count++;
            }
        }

        return count;
    }

    private static async Task<bool> ScanContainsAsync(ICouchbaseCollection collection, string key)
    {
        await foreach (var result in collection.ScanAsync(new PrefixScan(key), new ScanOptions().IdsOnly(true)))
        {
            if (result.Id == key)
            {
                return true;
            }
        }

        return false;
    }

    private static string CommonPrefix(IReadOnlyCollection<string> keys)
    {
        var first = keys.FirstOrDefault();
        if (first is null)
        {
            return string.Empty;
        }

        var length = first.Length;
        foreach (var key in keys)
        {
            length = Math.Min(length, key.Length);
            for (var i = 0; i < length; i++)
            {
                if (key[i] != first[i])
                {
                    length = i;
                    break;
                }
            }
        }

        // Never cut a surrogate pair: a lone high surrogate is no valid prefix.
        if (length > 0 && char.IsHighSurrogate(first[length - 1]))
        {
            length--;
        }

        return first[..length];
    }
}
