using System.Diagnostics;
using System.Globalization;
using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Persistence;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// Slice 025 T026, VERIFY V-CB11 / V-CB12 (FR-012..FR-016): the key scan on Couchbase beyond the conformance cases (which run in
/// <c>CouchbaseStoreConformanceTests</c>): an unknown collection, an expired document, the runtime data-only identity, and the
/// opt-in rate of a full pass over 100 000 keys (<c>GAMESERVER_PERF=1</c>; result written to
/// <c>keyscan-perf.txt</c> next to the test assembly, for PCR platform §27). A KV range scan reads the vbuckets' on-disk snapshots,
/// so the documents a case expects are written through <see cref="CouchbaseScanWrites"/>, which waits until a scan sees them.
/// </summary>
public sealed class CouchbaseKeyScanTests(CouchbaseFixture fixture) : IClassFixture<CouchbaseFixture>
{
    private const string Collection = "conf_docs";

    /// <summary>Longest wait for an expired document to read as missing (the server expires on access or by its pager).</summary>
    private static readonly TimeSpan ExpiryDeadline = TimeSpan.FromSeconds(20);

    private IMaintenanceScanStore Scans
    {
        get
        {
            fixture.RequireCouchbase();
            return (IMaintenanceScanStore)fixture.Store;
        }
    }

    private static string NewPrefix() => "cbscan-" + Guid.NewGuid().ToString("N") + "::";

    private static async Task<List<string>> ScanAsync(IMaintenanceScanStore scans, string collection, string prefix)
    {
        var keys = new List<string>();
        await foreach (var key in scans.ScanKeysAsync(new KeyScanQuery(collection, prefix), CancellationToken.None))
        {
            keys.Add(key);
        }

        return keys;
    }

    private Task InsertAsync(IEnumerable<string> keys, TimeSpan expiry, int parallel = 100, TimeSpan? timeout = null) =>
        CouchbaseScanWrites.InsertVisibleAsync(fixture, Collection, keys, parallel, expiry, timeout);

    [Fact]
    public async Task A_scan_of_an_unknown_collection_throws_collection_not_provisioned()
    {
        var scans = Scans;

        var missing = await Should.ThrowAsync<CollectionNotProvisionedException>(() => ScanAsync(scans, "no_such_collection", string.Empty));

        missing.Collection.ShouldBe("no_such_collection");
    }

    [Fact]
    public async Task An_expired_document_is_not_yielded()
    {
        var scans = Scans;
        var prefix = NewPrefix();
        await InsertAsync([prefix + "kept"], TimeSpan.FromHours(1));
        await InsertAsync([prefix + "expired"], TimeSpan.FromSeconds(2));
        var kv = (IKeyValueStore)fixture.Store;
        var watch = Stopwatch.StartNew();
        while (await kv.GetAsync(new DocumentKey(Collection, prefix + "expired"), CancellationToken.None) is not null)
        {
            watch.Elapsed.ShouldBeLessThan(ExpiryDeadline, "the document never expired");
            await Task.Delay(250);
        }

        // The scan reads the on-disk snapshot: the expiry reaches it once persisted (025 review r1 m6), within the bounded wait.
        await CouchbaseScanWrites.PollAsync(
            async () => !(await ScanAsync(scans, Collection, prefix)).Contains(prefix + "expired"),
            $"the expiry of '{prefix}expired'");
        (await ScanAsync(scans, Collection, prefix)).ShouldBe([prefix + "kept"]);
    }

    [Fact]
    public async Task The_runtime_data_only_identity_can_scan()
    {
        var scans = Scans;
        var prefix = NewPrefix();
        await InsertAsync([prefix + "1", prefix + "2"], TimeSpan.FromHours(1));
        await using var user = await DataOnlyUser.CreateAsync(fixture.GameServer.GameId);
        var options = IntegrationCluster.AdminOptions();
        options.Username = user.Name;
        options.Password = user.Password;
        await using var connection = new CouchbaseConnection(options, fixture.GameServer, NullLoggerFactory.Instance);

        var keys = await ScanAsync(new CouchbaseDocumentStore(connection), Collection, prefix);

        keys.ShouldBe([prefix + "1", prefix + "2"], ignoreOrder: true);
        (await ScanAsync(scans, Collection, prefix)).Count.ShouldBe(2);
    }

    [Fact]
    public async Task A_full_pass_over_one_hundred_thousand_keys_is_measured()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("GAMESERVER_PERF") == "1", "Opt-in: set GAMESERVER_PERF=1 to measure the key scan rate (V-CB11).");
        var scans = Scans;
        const int Count = 100_000;
        var prefix = NewPrefix();
        var insertWatch = Stopwatch.StartNew();
        await InsertAsync(Enumerable.Range(0, Count).Select(i => prefix + i.ToString(CultureInfo.InvariantCulture)), TimeSpan.FromHours(1), parallel: 500, CouchbaseScanWrites.BurstTimeout);
        insertWatch.Stop();

        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var pass = 1; pass <= 3; pass++)
        {
            seen.Clear();
            TimeSpan? firstKey = null;
            var watch = Stopwatch.StartNew();
            await foreach (var key in scans.ScanKeysAsync(new KeyScanQuery(Collection, prefix), CancellationToken.None))
            {
                firstKey ??= watch.Elapsed;
                seen.Add(key).ShouldBeTrue($"key {key} yielded twice");
            }

            watch.Stop();
            seen.Count.ShouldBe(Count);
            lines.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"pass {pass}: {Count} keys in {watch.Elapsed.TotalMilliseconds:F0} ms = {Count / watch.Elapsed.TotalSeconds:F0} keys/s; first key after {firstKey!.Value.TotalMilliseconds:F0} ms"));
        }

        lines.Insert(0, string.Create(CultureInfo.InvariantCulture, $"V-CB11 {DateTime.UtcNow:O}: insert {Count} keys (500 in flight) and wait until a scan sees them: {insertWatch.Elapsed.TotalSeconds:F1} s"));
        await File.WriteAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "keyscan-perf.txt"), lines);
    }
}
