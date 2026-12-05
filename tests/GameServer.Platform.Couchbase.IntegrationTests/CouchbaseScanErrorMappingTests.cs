using Couchbase.Core.Exceptions;
using Couchbase.KeyValue.RangeScan;
using Shouldly;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// 025 review r1 nit (FR-016, US2-6): a server without KV range scan (before 7.6) answers the scan with
/// <see cref="FeatureNotAvailableException"/>, mapped to <see cref="NotSupportedException"/> with a <c>Fix:</c>. Needs no server: the
/// SDK stream is a stand-in that throws, so this runs in every suite, also without Couchbase.
/// </summary>
public sealed class CouchbaseScanErrorMappingTests
{
    private static async IAsyncEnumerable<IScanResult> ThrowingStream(Exception exception)
    {
        await Task.Yield();
        throw exception;
#pragma warning disable CS0162 // An iterator needs a yield; the stream fails before any result.
        yield break;
#pragma warning restore CS0162
    }

    [Fact]
    public async Task A_server_without_range_scan_is_not_supported_with_a_fix()
    {
        var feature = new FeatureNotAvailableException("Range scan is not supported by this server.");

        var ex = await Should.ThrowAsync<NotSupportedException>(async () =>
        {
            await foreach (var _ in CouchbaseDocumentStore.ScanIdsAsync(ThrowingStream(feature), "conf_docs", CancellationToken.None))
            {
            }
        });

        ex.Message.ShouldBe(
            "Key scan of collection 'conf_docs' failed: KV range scan needs Couchbase Server 7.6 or later. " +
            "Fix: upgrade the cluster to Couchbase Server 7.6+, or list these documents with a field and an index (ReferenceQuery).");
        ex.InnerException.ShouldBeSameAs(feature);
    }
}
