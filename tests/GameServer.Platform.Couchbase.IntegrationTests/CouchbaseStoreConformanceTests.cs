using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Persistence;
using Shouldly;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>The same behaviour the in-memory store is tested for, on real Couchbase transactions.</summary>
public sealed class CouchbaseStoreConformanceTests(CouchbaseFixture fixture) : StoreConformanceTests, IClassFixture<CouchbaseFixture>
{
    protected override ITransactionalDocumentStore Store
    {
        get
        {
            fixture.RequireCouchbase();
            return fixture.Store;
        }
    }

    /// <summary>
    /// Slice 019 review r1 M4: a reference query on a collection the scope does not have (N1QL 12003 "keyspace not found") is the
    /// typed <see cref="CollectionNotProvisionedException"/>, which the account purge expects for a retired collection.
    /// </summary>
    [Fact]
    public async Task A_reference_query_on_a_missing_collection_throws_collection_not_provisioned()
    {
        var store = (IMaintenanceQueryStore)Store;

        var missing = await Should.ThrowAsync<CollectionNotProvisionedException>(
            () => store.QueryReferencesAsync(new ReferenceQuery("ledger", "playerId", "p_missing", 10), CancellationToken.None));

        missing.Collection.ShouldBe("ledger");
    }
}
