using System.Text.Json.Nodes;
using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Persistence;
using Shouldly;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// Slice 025 T014, VERIFY V-CB10 (FR-001..FR-004): <see cref="IKeyValueStore.TouchAsync"/> on Couchbase sets the expiry the server
/// serves back (an expiry over 30 days goes through the SDK's absolute-time path), clears it with null, reports a missing key
/// and changes the CAS. The conformance cases run on Couchbase in <c>CouchbaseStoreConformanceTests</c>.
/// </summary>
public sealed class CouchbaseTouchTests(CouchbaseFixture fixture) : IClassFixture<CouchbaseFixture>
{
    /// <summary>Allowed distance between the expiry the server serves and the one computed around the call.</summary>
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(30);

    private IKeyValueStore Store
    {
        get
        {
            fixture.RequireCouchbase();
            return (IKeyValueStore)fixture.Store;
        }
    }

    private static DocumentKey NewKey() => new("conf_docs", "touch-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task A_ninety_day_touch_is_served_back_as_the_document_expiry()
    {
        var store = Store;
        var key = NewKey();
        await store.InsertAsync(key, new JsonObject { ["value"] = 1 }, TimeSpan.FromHours(1), CancellationToken.None);

        var touchedAt = DateTime.UtcNow;
        (await store.TouchAsync(key, TimeSpan.FromDays(90), CancellationToken.None)).ShouldBeTrue();

        var expiry = (await CouchbaseReceiptExpiryTests.ExpiryOfAsync(fixture, key)).ShouldNotBeNull();
        expiry.ShouldBeInRange(touchedAt.AddDays(90) - Tolerance, touchedAt.AddDays(90) + Tolerance);
        (await store.GetAsync(key, CancellationToken.None))!.Content["value"]!.GetValue<int>().ShouldBe(1);
    }

    [Fact]
    public async Task A_touch_without_expiry_clears_it()
    {
        var store = Store;
        var key = NewKey();
        await store.InsertAsync(key, new JsonObject { ["value"] = 1 }, TimeSpan.FromHours(1), CancellationToken.None);
        (await CouchbaseReceiptExpiryTests.ExpiryOfAsync(fixture, key)).ShouldNotBeNull();

        (await store.TouchAsync(key, null, CancellationToken.None)).ShouldBeTrue();

        (await CouchbaseReceiptExpiryTests.ExpiryOfAsync(fixture, key)).ShouldBeNull();
    }

    [Fact]
    public async Task A_missing_key_is_reported_and_not_created()
    {
        var store = Store;
        var key = NewKey();

        (await store.TouchAsync(key, TimeSpan.FromHours(1), CancellationToken.None)).ShouldBeFalse();

        (await store.GetAsync(key, CancellationToken.None)).ShouldBeNull();
    }

    [Fact]
    public async Task A_touch_changes_the_cas()
    {
        var store = Store;
        var key = NewKey();
        await store.InsertAsync(key, new JsonObject { ["value"] = 1 }, TimeSpan.FromHours(1), CancellationToken.None);
        var before = (await store.GetAsync(key, CancellationToken.None))!;

        (await store.TouchAsync(key, TimeSpan.FromHours(2), CancellationToken.None)).ShouldBeTrue();

        var after = (await store.GetAsync(key, CancellationToken.None))!;
        after.Handle.ShouldNotBe(before.Handle);
        (await store.ReplaceAsync(before, new JsonObject { ["value"] = 2 }, null, CancellationToken.None)).ShouldBeFalse();
    }
}
