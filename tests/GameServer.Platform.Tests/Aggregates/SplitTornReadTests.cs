using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>
/// Slice 026 review r1 M1: a read outside a transaction may see a commit half-visible (Couchbase makes a transaction's documents visible one by
/// one): the source rewritten without its carried entry, the target it inserted still absent. The read set reads such a pair again inside a
/// read-only transaction, so no reader shows the default of a split target that has data. The store double is the in-memory store with an
/// interleaved read (its first key read before a command commits, the rest after: the torn state), wrapped to keep what the plain read
/// returned. A read with nothing uncarried, and every read of a game without a split, runs no transaction.
/// </summary>
public sealed class SplitTornReadTests : IDisposable
{
    private readonly RunnerHarness _h = SplitDocs.Harness();
    private readonly PlainReadSpy _spy;
    private readonly PlayerSnapshotReader _reader;

    public SplitTornReadTests()
    {
        _h.Registry.Validate(_h.Options, null).ShouldBeEmpty();
        _spy = new PlainReadSpy(_h.Store);
        _reader = new PlayerSnapshotReader(_h.Registry, _spy, _h.Serializer);
    }

    public void Dispose() => _h.Dispose();

    public static TheoryData<string> Readers => ["snapshot", "gm", "one"];

    [Theory]
    [MemberData(nameof(Readers))]
    public async Task A_target_inserted_while_its_source_is_read_is_shown_with_its_data_not_the_default(string reader)
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        // The badges key is read before split.both commits (absent), the stats key after it (v3, carrying streak only): the torn state.
        _h.Store.Faults.InterleaveNextGetMany(1, async () => (await _h.RunAsync("split.both", new SplitBothRequest(1, "w"))).Code.ShouldBe(CoreErrorCodes.Ok));
        var attempts = _h.Store.TransactionAttempts;

        var badges = await ReadBadgesAsync(reader);

        var plain = _spy.LastPlainRead.ShouldNotBeNull();
        plain[SplitDocs.Key(SplitProbe.Badges)].ShouldBeNull("the plain read saw the target before the commit");
        var stats = plain[SplitDocs.Key(SplitProbe.Stats)].ShouldNotBeNull().Content;
        stats["schemaVersion"]!.GetValue<int>().ShouldBe(3);
        ((JsonObject)stats["splits"]!).ContainsKey(SplitProbe.Badges).ShouldBeFalse("and the source after it, without the badges entry");
        ((SplitBadgesState)badges.State).Items.ShouldBe(["a", "b", "w"]);
        badges.Rev.ShouldBe(1);
        badges.Exists.ShouldBeTrue();
        (_h.Store.TransactionAttempts - attempts).ShouldBe(2, "the command and one read-only transaction");
    }

    [Fact]
    public async Task A_source_without_an_entry_for_an_absent_target_is_read_again_and_the_default_stays()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(3, 7, new JsonObject { ["level"] = 3, ["xp"] = 40 }));
        var attempts = _h.Store.TransactionAttempts;

        var badges = await ReadBadgesAsync("snapshot");

        ((SplitBadgesState)badges.State).Items.ShouldBeEmpty();
        badges.FromSplit.ShouldBeFalse();
        (_h.Store.TransactionAttempts - attempts).ShouldBe(1, "the default of an uncarried target is confirmed in a read-only transaction");
        _h.Store.Peek(SplitDocs.Key(SplitProbe.Badges)).ShouldBeNull("nothing written");
    }

    [Theory]
    [InlineData("pre-split source")]
    [InlineData("carried entry")]
    [InlineData("stored target")]
    [InlineData("no source")]
    public async Task A_read_with_nothing_uncarried_runs_no_transaction(string stored)
    {
        switch (stored)
        {
            case "pre-split source":
                SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));
                break;
            case "carried entry":
                SplitDocs.Put(
                    _h,
                    SplitProbe.Stats,
                    SplitDocs.Doc(
                        3,
                        7,
                        new JsonObject { ["level"] = 3, ["xp"] = 40 },
                        new JsonObject { [SplitProbe.Badges] = SplitDocs.Entry(1, new JsonObject { ["items"] = new JsonArray("a") }) }));
                break;
            case "stored target":
                SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(3, 7, new JsonObject { ["level"] = 3, ["xp"] = 40 }));
                SplitDocs.Put(_h, SplitProbe.Badges, SplitDocs.Doc(1, 1, new JsonObject { ["items"] = new JsonArray("a") }));
                break;
        }

        var attempts = _h.Store.TransactionAttempts;

        await ReadBadgesAsync("snapshot");

        _h.Store.TransactionAttempts.ShouldBe(attempts);
    }

    [Fact]
    public async Task A_game_without_a_split_reads_once_and_runs_no_transaction()
    {
        using var plain = new RunnerHarness();
        (await plain.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null))).Code.ShouldBe(CoreErrorCodes.Ok);
        var recording = new RecordingStore(plain.Store);
        var attempts = plain.Store.TransactionAttempts;

        var snapshot = await new PlayerSnapshotReader(plain.Registry, recording, plain.Serializer).ReadAvailableAsync("p1", null, CancellationToken.None);

        snapshot.Sections.ShouldNotBeEmpty();
        recording.KeyValueReads.ShouldHaveSingleItem();
        plain.Store.TransactionAttempts.ShouldBe(attempts);
    }

    private async Task<LoadedAggregate> ReadBadgesAsync(string reader) => reader switch
    {
        "snapshot" => (await _reader.ReadAvailableAsync(SplitDocs.Player, [SplitProbe.Badges], CancellationToken.None)).Sections.ShouldHaveSingleItem(),
        "gm" => (await _reader.ReadAllAvailableAsync(SplitDocs.Player, CancellationToken.None)).Sections.Single(s => s.Descriptor.AggregateId == SplitProbe.Badges),
        _ => await _reader.ReadOneAsync(SplitDocs.Player, SplitProbe.Badges, CancellationToken.None),
    };

    /// <summary>Forwards to the in-memory store and keeps the documents of the last plain (non-transactional) <c>GetManyAsync</c>.</summary>
    private sealed class PlainReadSpy(ITransactionalDocumentStore inner) : ITransactionalDocumentStore
    {
        public IReadOnlyDictionary<DocumentKey, StoredDocument?>? LastPlainRead { get; private set; }

        public Task<T> RunTransactionAsync<T>(Func<ITransactionContext, Task<T>> body, TransactionRunOptions options) => inner.RunTransactionAsync(body, options);

        public Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken) => inner.GetAsync(key, cancellationToken);

        public async Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys, CancellationToken cancellationToken)
        {
            var documents = await inner.GetManyAsync(keys, cancellationToken);
            LastPlainRead = keys.Select((key, i) => (key, i)).ToDictionary(k => k.key, k => documents[k.i]);
            return documents;
        }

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
}
