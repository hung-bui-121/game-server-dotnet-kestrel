using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Aggregates.Maintenance;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Privacy;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>
/// Slice 026 T062, T063 (FR-062..FR-065): the bulk upgrade rewrites each old or carrying document at the code version, materializes the absent
/// targets with their split state next to the creation anchor, counts <c>writer="bulk"</c> / <c>kind="materialized"</c>, and a second pass writes
/// nothing. Conflicts re-run a document (3 rounds), a player being purged or without a profile is skipped, a damaged document is unreadable,
/// a command or a purge committing between the transaction's read and commit makes the document re-run — on the in-memory and the File store.
/// </summary>
public sealed class AggregateUpgraderTests
{
    private const string Me = "p-me";
    private const string Old = "p-old";
    private const string Carrying = "p-carry";
    private const string Fresh = "p-fresh";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_pass_upgrades_and_materializes_and_the_next_pass_writes_nothing(bool file)
    {
        using var split = SplitDocs.Open(file);
        using var metrics = new MetricCollector(split.Harness.Metrics);
        split.Harness.Options.Aggregates.Maintenance.PageSize = 2;
        foreach (var player in new[] { Me, Old, Carrying, Fresh })
        {
            await ProfileAsync(split, player);
        }

        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()), Me);
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(1, 2, SplitProbe.StatsV1(2, 5, [], 4)), Old);
        var streakEntry = new JsonObject { [SplitProbe.Streak] = SplitDocs.Entry(1, new JsonObject { ["days"] = 7, ["best"] = 8 }) };
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(3, 4, new JsonObject { ["level"] = 1, ["xp"] = 1 }, streakEntry), Carrying);
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(3, 9, new JsonObject { ["level"] = 9, ["xp"] = 9 }), Fresh);

        var first = await Upgrader(split).RunAsync(Stats(split), CancellationToken.None);

        first.ToLine().ShouldBe("upgrade stats: scanned 4; written 3; materialized badges=1, streak=3; rewritten none; current 1; unreadable 0; conflict 0; skipped 0");
        first.Clean.ShouldBeTrue();
        first.WroteNothing.ShouldBeFalse();
        State(split, SplitProbe.Stats, Me).ShouldBe("""{"schemaVersion":3,"rev":7,"state":{"level":3,"xp":40}}""");
        State(split, SplitProbe.Badges, Me).ShouldBe("""{"schemaVersion":1,"rev":1,"state":{"items":["a","b"]}}""");
        State(split, SplitProbe.Streak, Me).ShouldBe("""{"schemaVersion":2,"rev":1,"state":{"current":5,"best":9}}""");
        State(split, SplitProbe.Stats, Old).ShouldBe("""{"schemaVersion":3,"rev":3,"state":{"level":2,"xp":5}}""");
        split.Peek(SplitProbe.Badges, Old).ShouldBeNull("no badges in the old document: the default, nothing to store");
        State(split, SplitProbe.Streak, Old).ShouldBe("""{"schemaVersion":2,"rev":1,"state":{"current":4,"best":4}}""");
        State(split, SplitProbe.Stats, Carrying).ShouldBe("""{"schemaVersion":3,"rev":5,"state":{"level":1,"xp":1}}""");
        State(split, SplitProbe.Streak, Carrying).ShouldBe("""{"schemaVersion":2,"rev":1,"state":{"current":7,"best":8}}""");
        State(split, SplitProbe.Stats, Fresh).ShouldBe("""{"schemaVersion":3,"rev":9,"state":{"level":9,"xp":9}}""");
        metrics.SumTagged("aggregate_upgrade_writes_total", ("writer", AggregateMetricLabels.Bulk)).ShouldBe(2);
        metrics.SumTagged("aggregate_split_writes_total", ("kind", AggregateMetricLabels.Materialized)).ShouldBe(4);
        metrics.SumTagged("aggregate_split_writes_total", ("kind", AggregateMetricLabels.Pruned)).ShouldBe(1, "the carried streak entry");

        var second = await Upgrader(split).RunAsync(Stats(split), CancellationToken.None);

        second.ToLine().ShouldBe("upgrade stats: scanned 4; written 0; materialized none; rewritten none; current 4; unreadable 0; conflict 0; skipped 0");
        second.WroteNothing.ShouldBeTrue();
    }

    [Theory]
    [InlineData(2, "written 1", 0)]
    [InlineData(3, "written 0", 1)]
    public async Task A_conflict_re_reads_the_document_at_most_three_times(int conflicts, string written, int conflict)
    {
        using var split = SplitDocs.Open(file: false);
        await ProfileAsync(split, Me);
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()), Me);

        // Expiration 0: every injected conflict ends its transaction (TransactionConflictExpiredException), as a long CAS fight would.
        split.Harness.Options.Transactions.ExpirationSeconds = 0;
        split.Store.Faults.OnlyWhenWritingCollection = "pa_stats";
        split.Store.Faults.Enqueue(StoreFault.ConflictOnce, conflicts);

        var result = await Upgrader(split).RunAsync(Stats(split), CancellationToken.None);

        result.ToLine().ShouldContain($"; {written};");
        result.Conflict.ShouldBe(conflict);
        result.Clean.ShouldBe(conflict == 0);
    }

    [Fact]
    public async Task A_player_being_purged_or_without_a_profile_is_skipped_and_nothing_is_materialized()
    {
        using var split = SplitDocs.Open(file: false);
        await ProfileAsync(split, Me);
        split.Store.Seed(AccountDeletionRecord.KeyOf(Me), new JsonObject { ["playerId"] = Me, ["state"] = "purging" });
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()), Me);
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()), Old);

        // A target stored at an old version needs no profile: nothing is inserted.
        await split.PutAsync(SplitProbe.Streak, SplitDocs.Doc(1, 3, new JsonObject { ["days"] = 2, ["best"] = 3 }), Old);

        var stats = await Upgrader(split).RunAsync(Stats(split), CancellationToken.None);
        var streak = await Upgrader(split).RunAsync(split.Harness.Registry.GetAggregate(SplitProbe.Streak), CancellationToken.None);

        stats.ToLine().ShouldBe("upgrade stats: scanned 2; written 0; materialized none; rewritten none; current 0; unreadable 0; conflict 0; skipped 2");
        stats.Clean.ShouldBeFalse();
        foreach (var player in new[] { Me, Old })
        {
            split.Peek(SplitProbe.Stats, player)!["schemaVersion"]!.GetValue<int>().ShouldBe(2);
            split.Peek(SplitProbe.Badges, player).ShouldBeNull();
        }

        streak.ToLine().ShouldBe("upgrade streak: scanned 1; written 1; materialized none; rewritten none; current 0; unreadable 0; conflict 0; skipped 0");
        State(split, SplitProbe.Streak, Old).ShouldBe("""{"schemaVersion":2,"rev":4,"state":{"current":2,"best":3}}""");
    }

    /// <summary>
    /// r3 close review n1: a stored target at an older version is rewritten in its source's transaction; the line counts it under
    /// <c>rewritten</c>, so a pass that wrote only such a target is not reported as one that wrote nothing.
    /// </summary>
    [Fact]
    public async Task A_stored_target_rewritten_during_the_source_pass_is_counted_and_the_pass_is_not_complete()
    {
        using var split = SplitDocs.Open(file: false);
        await ProfileAsync(split, Me);
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()), Me);
        await split.PutAsync(SplitProbe.Streak, SplitDocs.Doc(1, 3, new JsonObject { ["days"] = 2, ["best"] = 3 }), Me);

        var result = await Upgrader(split).RunAsync(Stats(split), CancellationToken.None);

        result.ToLine().ShouldBe("upgrade stats: scanned 1; written 1; materialized badges=1; rewritten streak=1; current 0; unreadable 0; conflict 0; skipped 0");
        result.DocumentsWritten.ShouldBe(3);
        result.WroteNothing.ShouldBeFalse();
        State(split, SplitProbe.Streak, Me).ShouldBe("""{"schemaVersion":2,"rev":4,"state":{"current":2,"best":3}}""", "the stored target wins over the split");
    }

    [Fact]
    public async Task A_damaged_document_or_one_ahead_of_the_code_is_unreadable_and_left_as_it_is()
    {
        using var split = SplitDocs.Open(file: false);
        await ProfileAsync(split, Me);
        var damaged = new JsonObject { ["schemaVersion"] = 2, ["rev"] = 1, ["state"] = "x" };
        await split.PutAsync(SplitProbe.Stats, damaged, Me);
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(4, 1, new JsonObject()), Old);
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 1, new JsonObject { ["level"] = "not a number" }), Carrying);

        var result = await Upgrader(split).RunAsync(Stats(split), CancellationToken.None);

        result.ToLine().ShouldBe("upgrade stats: scanned 3; written 0; materialized none; rewritten none; current 0; unreadable 3; conflict 0; skipped 0");
        split.Peek(SplitProbe.Stats, Me)!.ToJsonString().ShouldBe(damaged.ToJsonString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_command_committing_between_the_read_and_the_commit_makes_the_document_re_run(bool file)
    {
        using var split = SplitDocs.Open(file);
        await ProfileAsync(split, Me);
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()), Me);
        split.Store.Faults.OnlyWhenWritingCollection = "pa_badges";
        split.Store.Faults.CommitDelay = TimeSpan.FromMilliseconds(200);
        split.Store.Faults.Enqueue(StoreFault.DelayCommit);

        // The bulk transaction has read and staged its writes and waits in its commit; the command commits meanwhile (it carries the targets).
        var upgrade = Upgrader(split).RunAsync(Stats(split), CancellationToken.None);
        (await split.Harness.RunAsync("split.stats", new SplitStatsRequest(1), Me)).Code.ShouldBe(CoreErrorCodes.Ok);
        var result = await upgrade;

        result.ToLine().ShouldBe("upgrade stats: scanned 1; written 1; materialized badges=1, streak=1; rewritten none; current 0; unreadable 0; conflict 0; skipped 0");
        State(split, SplitProbe.Stats, Me).ShouldBe("""{"schemaVersion":3,"rev":8,"state":{"level":3,"xp":41}}""", "the command's xp, no carried entry");
        State(split, SplitProbe.Badges, Me).ShouldBe("""{"schemaVersion":1,"rev":1,"state":{"items":["a","b"]}}""");
        State(split, SplitProbe.Streak, Me).ShouldBe("""{"schemaVersion":2,"rev":1,"state":{"current":5,"best":9}}""");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_purge_starting_between_the_read_and_the_commit_leaves_no_target_for_the_purged_player(bool file)
    {
        using var split = SplitDocs.Open(file);
        var h = split.Harness;
        var profiles = new PlayerAggregateWriter(h.Registry, h.TransactionalStore, h.Serializer, h.Clock, h.Options, h.Metrics);
        await profiles.UpdateAsync<ProfileState>(
            Me,
            IdentityAggregates.Profile,
            p => p with { DisplayName = "Leaving", Deleted = new DeletionInfo { RequestedAtUtc = h.Clock.UtcNow, PurgeAfterUtc = h.Clock.UtcNow } },
            CancellationToken.None);
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()), Me);
        split.Store.Faults.OnlyWhenWritingCollection = "pa_badges";
        split.Store.Faults.CommitDelay = TimeSpan.FromMilliseconds(200);
        split.Store.Faults.Enqueue(StoreFault.DelayCommit);
        var purge = new AccountPurgeWriter(h.Registry, new PurgeTargets(h.Registry), h.TransactionalStore, h.Serializer, h.Clock, h.Options, h.Metrics);

        var upgrade = Upgrader(split).RunAsync(Stats(split), CancellationToken.None);
        var ticket = await purge.BeginAsync<ProfileState>(
            Me,
            1,
            profile => AccountPurgeStart.Decide(profile, h.Clock.UtcNow) is { Deleted: { } deleted } marked
                ? new PurgeStart<ProfileState>(marked, deleted.RequestedAtUtc, deleted.PurgeAfterUtc)
                : null,
            CancellationToken.None);
        var result = await upgrade;

        ticket.ShouldNotBeNull("the purge commits; the bulk transaction's unchanged profile rewrite conflicts with it and re-runs");
        result.ToLine().ShouldBe("upgrade stats: scanned 1; written 0; materialized none; rewritten none; current 0; unreadable 0; conflict 0; skipped 1");
        split.Peek(SplitProbe.Badges, Me).ShouldBeNull();
        split.Peek(SplitProbe.Streak, Me).ShouldBeNull();
    }

    [Fact]
    public async Task The_pacer_keeps_the_rate_on_the_clock_and_restarts_its_schedule_after_a_stall()
    {
        var clock = new GameServer.Platform.Testing.FakeClock();
        var waits = new List<TimeSpan>();
        var pacer = new AggregateUpgradePacer(clock, 4, (wait, _) =>
        {
            waits.Add(wait);
            clock.Advance(wait);
            return Task.CompletedTask;
        });

        for (var i = 0; i < 5; i++)
        {
            await pacer.WaitAsync(CancellationToken.None);
        }

        waits.ShouldBe([TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250)]);

        // A 10 s stall (slow store): the next documents keep the rate from now, not a burst for the 40 missed slots.
        clock.Advance(TimeSpan.FromSeconds(10));
        waits.Clear();
        await pacer.WaitAsync(CancellationToken.None);
        await pacer.WaitAsync(CancellationToken.None);
        waits.ShouldBe([TimeSpan.FromMilliseconds(250)]);
    }

    /// <summary>
    /// r3 close review m2: with transactions slower than 1 / rate the pacer never waits, so the token was seen only between pages. A
    /// cancellation during a document's (slow) commit now stops the pass before the next document of the same page; the transaction in
    /// flight completes (never torn), the other documents stay as they were, and the runner reports exit 6 for the cancellation.
    /// </summary>
    [Fact]
    public async Task A_cancellation_inside_a_page_stops_before_the_next_document_and_tears_no_transaction()
    {
        using var split = SplitDocs.Open(file: false);
        split.Harness.Options.Aggregates.Maintenance.PageSize = 10;
        var players = new[] { Me, Old, Carrying };
        foreach (var player in players)
        {
            await ProfileAsync(split, player);
            await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()), player);
        }

        split.Store.Faults.OnlyWhenWritingCollection = "pa_stats";
        split.Store.Faults.CommitDelay = TimeSpan.FromMilliseconds(200);
        split.Store.Faults.Enqueue(StoreFault.DelayCommit);
        using var cancellation = new CancellationTokenSource();

        // The pacer never delays (the schedule is behind): only the per-document check can see the token.
        var upgrade = Upgrader(split).RunAsync(Stats(split), cancellation.Token);
        await cancellation.CancelAsync();

        await Should.ThrowAsync<OperationCanceledException>(() => upgrade);
        var upgraded = players.Where(p => split.Peek(SplitProbe.Stats, p)!["schemaVersion"]!.GetValue<int>() == 3).ToArray();
        var done = upgraded.ShouldHaveSingleItem("the document in flight committed; the next one was never started");
        split.Peek(SplitProbe.Badges, done).ShouldNotBeNull("its transaction committed whole: the source and its targets");
        split.Peek(SplitProbe.Streak, done).ShouldNotBeNull();
        foreach (var player in players.Where(p => p != done))
        {
            split.Peek(SplitProbe.Stats, player)!["schemaVersion"]!.GetValue<int>().ShouldBe(2);
            split.Peek(SplitProbe.Badges, player).ShouldBeNull();
        }
    }

    [Fact]
    public async Task The_pacer_sees_a_cancelled_token_even_when_no_wait_is_due()
    {
        var clock = new GameServer.Platform.Testing.FakeClock();
        var pacer = new AggregateUpgradePacer(clock, 1, (_, _) => Task.CompletedTask);
        await pacer.WaitAsync(CancellationToken.None);
        clock.Advance(TimeSpan.FromSeconds(30));

        await Should.ThrowAsync<OperationCanceledException>(() => pacer.WaitAsync(new CancellationToken(canceled: true)));
    }

    [Fact]
    public async Task The_census_reads_each_page_only_when_its_documents_are_due()
    {
        // 026 review r1 m6: 5 stats documents, pages of 2, 4 documents per second: page 1 at once, page 2 after 0.5 s, page 3 after 0.5 s.
        using var split = SplitDocs.Open(file: false);
        for (var i = 0; i < 5; i++)
        {
            await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(3, 1, new JsonObject { ["level"] = i, ["xp"] = 0 }), "c" + i);
        }

        var clock = split.Harness.Clock;
        var waits = new List<TimeSpan>();
        var pacer = new AggregateUpgradePacer(clock, 4, (wait, _) =>
        {
            waits.Add(wait);
            clock.Advance(wait);
            return Task.CompletedTask;
        });
        var census = new AggregateCensus(split.Store, split.Harness.TransactionalStore, pageSize: 2, pacer);

        var result = await census.RunAsync(Stats(split), CancellationToken.None);

        result.Documents.ShouldBe(5);
        waits.ShouldBe([TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500)]);
    }

    [Fact]
    public async Task The_upgrade_reads_each_page_only_when_its_documents_are_due()
    {
        // A confirming pass (every document current) writes nothing, so only the read pacer slows it: 5 stats documents, pages of 2,
        // 4 documents per second: page 1 at once, page 2 after 0.5 s, page 3 after 0.5 s.
        using var split = SplitDocs.Open(file: false);
        split.Harness.Options.Aggregates.Maintenance.PageSize = 2;
        for (var i = 0; i < 5; i++)
        {
            await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(3, 1, new JsonObject { ["level"] = i, ["xp"] = 0 }), "c" + i);
        }

        var clock = split.Harness.Clock;
        var waits = new List<TimeSpan>();
        var readPacer = new AggregateUpgradePacer(clock, 4, (wait, _) =>
        {
            waits.Add(wait);
            clock.Advance(wait);
            return Task.CompletedTask;
        });

        var result = await Upgrader(split, readPacer).RunAsync(Stats(split), CancellationToken.None);

        result.ToLine().ShouldBe("upgrade stats: scanned 5; written 0; materialized none; rewritten none; current 5; unreadable 0; conflict 0; skipped 0");
        waits.ShouldBe([TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(500)]);
    }

    private static async Task ProfileAsync(SplitStore split, string player)
    {
        var h = split.Harness;
        var profiles = new PlayerAggregateWriter(h.Registry, h.TransactionalStore, h.Serializer, h.Clock, h.Options, h.Metrics);
        await profiles.UpdateAsync<ProfileState>(player, IdentityAggregates.Profile, p => p with { DisplayName = "P" }, CancellationToken.None);
    }

    private static GameServer.Aggregates.PlayerAggregateDescriptor Stats(SplitStore split) => split.Harness.Registry.GetAggregate(SplitProbe.Stats);

    private static AggregateUpgrader Upgrader(SplitStore split, AggregateUpgradePacer? readPacer = null)
    {
        var h = split.Harness;
        return new AggregateUpgrader(
            h.Registry,
            h.TransactionalStore,
            split.Store,
            h.Serializer,
            h.Clock,
            h.Options,
            h.Metrics,
            new AggregateUpgradePacer(h.Clock, 10000, (_, _) => Task.CompletedTask),
            readPacer ?? new AggregateUpgradePacer(h.Clock, 10000, (_, _) => Task.CompletedTask));
    }

    /// <summary>The stored envelope without its time (rev, version and state are what the pass decides).</summary>
    private static string State(SplitStore split, string aggregateId, string player)
    {
        var document = split.Peek(aggregateId, player).ShouldNotBeNull();
        document.Remove("updatedAtUtc");
        return document.ToJsonString();
    }
}
