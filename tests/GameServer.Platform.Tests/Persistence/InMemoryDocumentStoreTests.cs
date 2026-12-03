using GameServer.Platform.LocalStore;
using GameServer.Platform.Persistence;
using Shouldly;

namespace GameServer.Platform.Tests.Persistence;

public sealed class InMemoryStoreConformanceTests : StoreConformanceTests
{
    private readonly InMemoryDocumentStore _store = new();

    protected override ITransactionalDocumentStore Store => _store;
}

/// <summary>Fault injection behaviour specific to the in-memory store.</summary>
public sealed class InMemoryDocumentStoreFaultTests
{
    /// <summary>Slice 019 review r1 M4: a store restricted to its declared collections answers others with the typed exception.</summary>
    [Fact]
    public async Task A_reference_query_on_an_undeclared_collection_throws_collection_not_provisioned()
    {
        _store.UseCollections(["d"]);

        var missing = await Should.ThrowAsync<CollectionNotProvisionedException>(
            () => _store.QueryReferencesAsync(new ReferenceQuery("ledger", "playerId", "p1", 10), CancellationToken.None));

        missing.Collection.ShouldBe("ledger");
    }

    private readonly InMemoryDocumentStore _store = new();
    private static readonly TransactionRunOptions Options = new(TimeSpan.FromSeconds(10));

    private Task Insert(DocumentKey key) => _store.RunTransactionAsync(async tx =>
    {
        await tx.InsertAsync(key, new() { ["v"] = 1 });
        return true;
    }, Options);

    [Fact]
    public async Task Ambiguous_after_commit_commits()
    {
        var key = new DocumentKey("d", "a");
        _store.Faults.Enqueue(StoreFault.AmbiguousAfterCommit);

        await Should.ThrowAsync<TransactionCommitAmbiguousException>(() => Insert(key));
        _store.Peek(key).ShouldNotBeNull();
    }

    [Fact]
    public async Task Ambiguous_before_commit_does_not_commit()
    {
        var key = new DocumentKey("d", "b");
        _store.Faults.Enqueue(StoreFault.AmbiguousBeforeCommit);

        await Should.ThrowAsync<TransactionCommitAmbiguousException>(() => Insert(key));
        _store.Peek(key).ShouldBeNull();
    }

    [Fact]
    public async Task Fail_before_commit_does_not_commit()
    {
        var key = new DocumentKey("d", "c");
        _store.Faults.Enqueue(StoreFault.FailBeforeCommit);

        await Should.ThrowAsync<TransactionFailedException>(() => Insert(key));
        _store.Peek(key).ShouldBeNull();
    }

    [Fact]
    public async Task Conflict_is_retried_then_commits()
    {
        var key = new DocumentKey("d", "e");
        _store.Faults.Enqueue(StoreFault.ConflictOnce, 2);

        await Insert(key);
        _store.Peek(key).ShouldNotBeNull();
        _store.TransactionAttempts.ShouldBe(3);
    }

    [Fact]
    public async Task Unprovisioned_collections_are_rejected_once_collections_are_declared()
    {
        _store.UseCollections(["d"]);

        await Insert(new DocumentKey("d", "ok"));
        await Should.ThrowAsync<InvalidOperationException>(() => Insert(new DocumentKey("undeclared", "x")));
        await Should.ThrowAsync<InvalidOperationException>(() => _store.GetAsync(new DocumentKey("undeclared", "x"), CancellationToken.None));
    }

    [Fact]
    public async Task Faults_can_target_one_collection()
    {
        _store.Faults.OnlyWhenWritingCollection = "receipts";
        _store.Faults.Enqueue(StoreFault.FailBeforeCommit);

        await Insert(new DocumentKey("other", "x"));
        _store.Faults.Pending.ShouldBe(1);
        await Should.ThrowAsync<TransactionFailedException>(() => Insert(new DocumentKey("receipts", "x")));
    }
}
