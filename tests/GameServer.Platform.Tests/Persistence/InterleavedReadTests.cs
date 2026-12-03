using GameServer.Platform.LocalStore;
using GameServer.Platform.Persistence;
using Shouldly;

namespace GameServer.Platform.Tests.Persistence;

/// <summary>
/// Slice 022 T050 (FG-031, FR-040, FR-041): <c>StoreFaultInjector.InterleaveNextGetMany</c> splits the next matching
/// non-transactional multi-key read around an action, so a test can place a commit between two keys of one read; everything else
/// still reads every key of one call atomically.
/// </summary>
public sealed class InterleavedReadTests
{
    private static readonly TransactionRunOptions Options = new(TimeSpan.FromSeconds(10));
    private static readonly DocumentKey A = new("d", "a");
    private static readonly DocumentKey B = new("d", "b");
    private static readonly DocumentKey C = new("w", "c");

    private readonly InMemoryDocumentStore _store = new();

    private async Task SeedAsync()
    {
        foreach (var key in new[] { A, B, C })
        {
            await _store.RunTransactionAsync(async tx =>
            {
                await tx.InsertAsync(key, new() { ["v"] = 1 });
                return true;
            }, Options);
        }
    }

    /// <summary>One transaction that sets <c>v</c> of every key to 2 (the "command" committing between two reads).</summary>
    private Task CommitAllAsync() => _store.RunTransactionAsync(async tx =>
    {
        var docs = await tx.GetManyAsync([A, B, C]);
        foreach (var doc in docs)
        {
            await tx.ReplaceAsync(doc!, new() { ["v"] = 2 });
        }

        return true;
    }, Options);

    private Task<IReadOnlyList<StoredDocument?>> ReadAllAsync() => _store.GetManyAsync([A, B, C], CancellationToken.None);

    private static int[] Values(IReadOnlyList<StoredDocument?> docs) => [.. docs.Select(d => d!.Content["v"]!.GetValue<int>())];

    [Fact]
    public async Task The_keys_after_the_split_see_the_action_s_commit()
    {
        await SeedAsync();
        _store.Faults.InterleaveNextGetMany(1, CommitAllAsync);
        _store.Faults.Pending.ShouldBe(1);

        var mixed = await ReadAllAsync();

        Values(mixed).ShouldBe([1, 2, 2]);
        _store.Faults.Pending.ShouldBe(0);
        Values(await ReadAllAsync()).ShouldBe([2, 2, 2], "one-shot: the next read is atomic again");
    }

    [Fact]
    public async Task Without_an_entry_the_read_is_atomic()
    {
        await SeedAsync();

        Values(await ReadAllAsync()).ShouldBe([1, 1, 1]);
    }

    [Fact]
    public async Task A_read_of_no_more_keys_than_after_keys_leaves_the_entry_queued()
    {
        await SeedAsync();
        var runs = 0;
        _store.Faults.InterleaveNextGetMany(2, () => { runs++; return Task.CompletedTask; });

        await _store.GetManyAsync([A, B], CancellationToken.None);
        await _store.GetManyAsync([A], CancellationToken.None);

        runs.ShouldBe(0);
        _store.Faults.Pending.ShouldBe(1);
        await ReadAllAsync();
        runs.ShouldBe(1);
    }

    [Fact]
    public async Task A_collection_entry_waits_for_a_read_with_a_key_in_that_collection()
    {
        await SeedAsync();
        _store.Faults.InterleaveNextGetMany(1, CommitAllAsync, collection: "w");

        Values(await _store.GetManyAsync([A, B], CancellationToken.None)).ShouldBe([1, 1]);
        _store.Faults.Pending.ShouldBe(1);

        Values(await ReadAllAsync()).ShouldBe([1, 2, 2]);
        _store.Faults.Pending.ShouldBe(0);
    }

    [Fact]
    public async Task Only_the_oldest_entry_is_checked()
    {
        await SeedAsync();
        var second = 0;
        _store.Faults.InterleaveNextGetMany(1, CommitAllAsync, collection: "w");
        _store.Faults.InterleaveNextGetMany(1, () => { second++; return Task.CompletedTask; });

        await _store.GetManyAsync([A, B], CancellationToken.None);

        second.ShouldBe(0, "the second entry would match, but the oldest does not, so nothing is taken");
        _store.Faults.Pending.ShouldBe(2);
    }

    [Fact]
    public async Task Transactional_reads_and_single_key_reads_never_take_an_entry()
    {
        await SeedAsync();
        _store.Faults.InterleaveNextGetMany(1, CommitAllAsync);

        await _store.RunTransactionAsync(async tx => await tx.GetManyAsync([A, B, C]), Options);
        await _store.GetAsync(A, CancellationToken.None);

        _store.Faults.Pending.ShouldBe(1);
    }

    [Fact]
    public async Task A_multi_key_read_inside_the_action_does_not_take_the_same_entry()
    {
        await SeedAsync();
        var runs = 0;
        IReadOnlyList<StoredDocument?>? inner = null;
        _store.Faults.InterleaveNextGetMany(1, async () =>
        {
            runs++;
            inner = await ReadAllAsync();
        });

        await ReadAllAsync();

        runs.ShouldBe(1);
        Values(inner.ShouldNotBeNull()).ShouldBe([1, 1, 1], "the nested read is atomic");
        _store.Faults.Pending.ShouldBe(0);
    }

    [Fact]
    public async Task Clear_drops_queued_entries()
    {
        _store.Faults.InterleaveNextGetMany(1, () => Task.CompletedTask);
        _store.Faults.Enqueue(StoreFault.ConflictOnce);
        _store.Faults.Pending.ShouldBe(2);

        _store.Faults.Clear();

        _store.Faults.Pending.ShouldBe(0);
        await SeedAsync();
        Values(await ReadAllAsync()).ShouldBe([1, 1, 1]);
    }

    /// <summary>Review r1 m6: the second half of the read checks the store again after the action.</summary>
    [Fact]
    public async Task A_store_made_unavailable_by_the_action_fails_the_second_half()
    {
        await SeedAsync();
        _store.Faults.InterleaveNextGetMany(1, () =>
        {
            _store.Faults.Unavailable = true;
            return Task.CompletedTask;
        });

        await Should.ThrowAsync<InvalidOperationException>(ReadAllAsync);
    }

    [Fact]
    public void Arguments_are_checked()
    {
        Should.Throw<ArgumentOutOfRangeException>(() => _store.Faults.InterleaveNextGetMany(0, () => Task.CompletedTask));
        Should.Throw<ArgumentNullException>(() => _store.Faults.InterleaveNextGetMany(1, null!));
        _store.Faults.Pending.ShouldBe(0);
    }
}
