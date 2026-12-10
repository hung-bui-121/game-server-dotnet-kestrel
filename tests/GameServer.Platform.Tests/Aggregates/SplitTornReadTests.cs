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
/// returned. A read with nothing uncarried, a read whose uncarried source was written outside the torn window (review r2 M1), and every
/// read of a game without a split, run no transaction. The re-read reads every requested target of the source (r2 M2), honours the request's
/// token and fails as a read (r2 m1).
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
        _reader = new PlayerSnapshotReader(_h.Registry, _spy, _h.Serializer, _h.Clock);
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

    /// <summary>
    /// Review r2 M1: the default of an uncarried target is confirmed in a read-only transaction only while the source's commit may still be
    /// half visible: written within <see cref="AggregateReadSet.TornWindow"/> of the reader's clock (or ahead of it), or with an
    /// <c>updatedAtUtc</c> that cannot be read. A source written earlier has no commit in flight: no transaction, the default stays.
    /// </summary>
    [Theory]
    [InlineData("long ago", 0)]
    [InlineData("exactly the torn window ago", 0)]
    [InlineData("within the torn window", 1)]
    [InlineData("ahead of the reader's clock", 1)]
    [InlineData("unparsable", 1)]
    [InlineData("absent", 1)]
    public async Task An_uncarried_default_is_read_again_only_when_its_source_was_written_within_the_torn_window(string written, int transactions)
    {
        var now = _h.Clock.UtcNow;
        var source = SplitDocs.Doc(3, 7, new JsonObject { ["level"] = 3, ["xp"] = 40 }, updatedAtUtc: written switch
        {
            "long ago" => SplitDocs.WrittenLongAgo,
            "exactly the torn window ago" => AggregateDocumentSerializer.FormatTime(now - AggregateReadSet.TornWindow),
            "within the torn window" => AggregateDocumentSerializer.FormatTime(now - AggregateReadSet.TornWindow + TimeSpan.FromSeconds(1)),
            "ahead of the reader's clock" => AggregateDocumentSerializer.FormatTime(now + TimeSpan.FromMinutes(1)),
            _ => "not a time",
        });
        if (written == "absent")
        {
            source.Remove("updatedAtUtc");
        }

        SplitDocs.Put(_h, SplitProbe.Stats, source);
        var attempts = _h.Store.TransactionAttempts;

        var badges = await ReadBadgesAsync("snapshot");

        ((SplitBadgesState)badges.State).Items.ShouldBeEmpty();
        badges.FromSplit.ShouldBeFalse();
        (_h.Store.TransactionAttempts - attempts).ShouldBe(transactions);
        _h.Store.Peek(SplitDocs.Key(SplitProbe.Badges)).ShouldBeNull("nothing written");
    }

    /// <summary>
    /// Review r2 M2: source <c>stats</c> → <c>badges</c> (uncarried, the re-read's cause) and <c>streak</c> (carried). Commands store
    /// <c>streak</c> and drop its entry from <c>stats</c> between the plain read and the transaction: the transaction's <c>stats</c> (no entry) must come with
    /// the transaction's <c>streak</c> (stored), never with the plain read's absent one (which would show <c>streak</c>'s default at rev 0).
    /// </summary>
    [Fact]
    public async Task The_re_read_reads_every_requested_target_of_its_source_so_a_carried_target_stored_meanwhile_is_shown()
    {
        var streakEntry = new JsonObject { [SplitProbe.Streak] = SplitDocs.Entry(1, new JsonObject { ["days"] = 2, ["best"] = 7 }) };
        SplitDocs.Put(
            _h,
            SplitProbe.Stats,
            SplitDocs.Doc(3, 7, new JsonObject { ["level"] = 3, ["xp"] = 40 }, streakEntry, AggregateDocumentSerializer.FormatTime(_h.Clock.UtcNow)));
        _spy.BeforeNextTransaction = async () =>
        {
            // A command touching streak stores it (write-back of a split state), then a stats write prunes the entry of the stored target.
            (await _h.RunAsync("split.targets_noop", new SplitEmpty())).Code.ShouldBe(CoreErrorCodes.Ok);
            (await _h.RunAsync("split.stats", new SplitStatsRequest(1))).Code.ShouldBe(CoreErrorCodes.Ok);
        };

        var sections = (await _reader.ReadAvailableAsync(SplitDocs.Player, [SplitProbe.Badges, SplitProbe.Streak], CancellationToken.None)).Sections;

        var plain = _spy.LastPlainRead.ShouldNotBeNull();
        plain[SplitDocs.Key(SplitProbe.Streak)].ShouldBeNull("the plain read saw streak before the command stored it");
        ((JsonObject)plain[SplitDocs.Key(SplitProbe.Stats)].ShouldNotBeNull().Content["splits"]!).ContainsKey(SplitProbe.Streak).ShouldBeTrue();
        SplitDocs.Peek(_h, SplitProbe.Stats).ShouldNotBeNull()["splits"].ShouldBeNull("the command dropped the entry");
        var streak = sections.Single(s => s.Descriptor.AggregateId == SplitProbe.Streak);
        streak.State.ShouldBe(new SplitStreakState { Current = 2, Best = 7 });
        streak.Exists.ShouldBeTrue();
        streak.Rev.ShouldBe(1);
        ((SplitBadgesState)sections.Single(s => s.Descriptor.AggregateId == SplitProbe.Badges).State).Items.ShouldBeEmpty();
    }

    /// <summary>Review r2 m1: the read-only transaction honours the request's token.</summary>
    [Fact]
    public async Task The_re_read_stops_on_the_request_s_cancellation()
    {
        PutUncarriedSourceWrittenNow();
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => _reader.ReadAvailableAsync(SplitDocs.Player, [SplitProbe.Badges], cancelled.Token));
    }

    /// <summary>
    /// Review r2 m1: a read-only transaction that fails or expires is a failed read (the store's exception inside), never a transaction
    /// outcome a caller could map as a command's conflict. A cause that passes on its own (out of time on conflicts, a failure the
    /// store marked transient) is a <see cref="TransientStoreException"/>, as a plain read the store did not answer.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_re_read_that_failed_for_a_passing_reason_is_a_transient_read_not_a_transaction_outcome(bool expired)
    {
        PutUncarriedSourceWrittenNow();
        Exception cause = expired
            ? new TransactionConflictExpiredException("injected")
            : new TransactionFailedException("injected", new IOException("the store's timeout")) { IsTransient = true };
        _spy.FailTransactions = cause;

        var ex = await Should.ThrowAsync<TransientStoreException>(() => _reader.ReadAvailableAsync(SplitDocs.Player, [SplitProbe.Badges], CancellationToken.None));

        ex.InnerException.ShouldBeSameAs(cause);
        ex.Message.ShouldStartWith($"Reading split aggregates of player {SplitDocs.Player} again in a read-only transaction failed (sources pa_stats/p1; targets pa_badges/p1; bound 3 s): injected");
    }

    /// <summary>
    /// A failure the store did not mark transient (permissions, an unknown collection) is not retryable: it stays the exception the
    /// error middleware logs as an Error and answers <c>INTERNAL</c>, not the Warning and <c>REQUEST_TIMEOUT</c> of a transient read.
    /// </summary>
    [Fact]
    public async Task A_re_read_that_failed_for_a_lasting_reason_is_not_a_transient_read()
    {
        PutUncarriedSourceWrittenNow();
        var cause = new TransactionFailedException("injected", new UnauthorizedAccessException("no permission"));
        _spy.FailTransactions = cause;

        var ex = await Should.ThrowAsync<TimeoutException>(() => _reader.ReadAvailableAsync(SplitDocs.Player, [SplitProbe.Badges], CancellationToken.None));

        ex.InnerException.ShouldBeSameAs(cause);
        ex.Message.ShouldStartWith($"Reading split aggregates of player {SplitDocs.Player} again in a read-only transaction failed (sources pa_stats/p1; targets pa_badges/p1; bound 3 s): injected");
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

        var snapshot = await new PlayerSnapshotReader(plain.Registry, recording, plain.Serializer, plain.Clock).ReadAvailableAsync("p1", null, CancellationToken.None);

        snapshot.Sections.ShouldNotBeEmpty();
        recording.KeyValueReads.ShouldHaveSingleItem();
        plain.Store.TransactionAttempts.ShouldBe(attempts);
    }

    private void PutUncarriedSourceWrittenNow() =>
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(3, 7, new JsonObject { ["level"] = 3, ["xp"] = 40 }, updatedAtUtc: AggregateDocumentSerializer.FormatTime(_h.Clock.UtcNow)));

    private async Task<LoadedAggregate> ReadBadgesAsync(string reader) => reader switch
    {
        "snapshot" => (await _reader.ReadAvailableAsync(SplitDocs.Player, [SplitProbe.Badges], CancellationToken.None)).Sections.ShouldHaveSingleItem(),
        "gm" => (await _reader.ReadAllAvailableAsync(SplitDocs.Player, CancellationToken.None)).Sections.Single(s => s.Descriptor.AggregateId == SplitProbe.Badges),
        _ => await _reader.ReadOneAsync(SplitDocs.Player, SplitProbe.Badges, CancellationToken.None),
    };

    /// <summary>
    /// Forwards to the in-memory store and keeps the documents of the last plain (non-transactional) <c>GetManyAsync</c>; runs
    /// <see cref="BeforeNextTransaction"/> once before the next transaction, and fails every transaction with <see cref="FailTransactions"/>.
    /// </summary>
    private sealed class PlainReadSpy(ITransactionalDocumentStore inner) : ITransactionalDocumentStore
    {
        public IReadOnlyDictionary<DocumentKey, StoredDocument?>? LastPlainRead { get; private set; }

        /// <summary>One-shot: e.g. a command that commits between the plain read and the read-only transaction (taken before it runs).</summary>
        public Func<Task>? BeforeNextTransaction { get; set; }

        public Exception? FailTransactions { get; set; }

        public async Task<T> RunTransactionAsync<T>(Func<ITransactionContext, Task<T>> body, TransactionRunOptions options)
        {
            if (FailTransactions is { } failure)
            {
                throw failure;
            }

            if (BeforeNextTransaction is { } before)
            {
                BeforeNextTransaction = null;
                await before();
            }

            return await inner.RunTransactionAsync(body, options);
        }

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
