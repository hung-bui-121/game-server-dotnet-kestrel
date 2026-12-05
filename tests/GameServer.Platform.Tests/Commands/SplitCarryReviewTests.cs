using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Errors;
using GameServer.Platform.Commands;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 026 review r1 m3, m5 and the write-back nit: a source carrying the entry of a target that is no longer declared never loses it (the
/// command fails <c>split_failed</c>, nothing committed; a write-back of it is dropped and counted); planning a carry is not a split read; a
/// write-back dropped because its carry cannot be built is counted with reason <c>split_failed</c>.
/// </summary>
public sealed class SplitCarryReviewTests : IDisposable
{
    private const string Ghost = "ghost";

    private readonly RunnerHarness _h = SplitDocs.Harness();
    private readonly MetricCollector _metrics;

    public SplitCarryReviewTests()
    {
        _h.Registry.Validate(_h.Options, null).ShouldBeEmpty();
        _metrics = new MetricCollector(_h.Metrics);
    }

    public void Dispose()
    {
        _metrics.Dispose();
        _h.Dispose();
    }

    [Fact]
    public async Task A_source_carrying_an_undeclared_target_fails_the_command_and_commits_nothing()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, GhostCarryingStats());
        var stored = SplitDocs.Peek(_h, SplitProbe.Stats)!.ToJsonString();

        var ex = await Should.ThrowAsync<GameServerException>(() => _h.RunAsync("split.stats", new SplitStatsRequest(1)));

        ex.Code.ShouldBe(CoreErrorCodes.AggregateUnreadable);
        ex.Details!["aggregate"].ShouldBe(Ghost);
        SplitDocs.Peek(_h, SplitProbe.Stats)!.ToJsonString().ShouldBe(stored, "the entry, the only copy of the part, is kept");
        _h.Store.Count(ReceiptDocument.Collection).ShouldBe(0);
        _metrics.SumTagged("aggregate_read_failures_total", ("aggregateId", Ghost), ("reason", "split_failed")).ShouldBe(1);
    }

    [Fact]
    public async Task A_write_back_of_a_source_carrying_an_undeclared_target_is_dropped_and_counted()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, GhostCarryingStats());
        var stored = SplitDocs.Peek(_h, SplitProbe.Stats)!.ToJsonString();

        var execution = await _h.RunAsync("split.stats_noop", new SplitEmpty());

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        execution.Updates.ShouldBeEmpty();
        SplitDocs.Peek(_h, SplitProbe.Stats)!.ToJsonString().ShouldBe(stored);
        _metrics.SumTagged("aggregate_upgrade_writes_skipped_total", ("aggregateId", SplitProbe.Stats), ("reason", "split_failed")).ShouldBe(1);
    }

    [Fact]
    public async Task Planning_the_carry_of_a_source_write_is_not_a_split_read()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        (await _h.RunAsync("split.stats", new SplitStatsRequest(1))).Code.ShouldBe(CoreErrorCodes.Ok);

        SplitDocs.Peek(_h, SplitProbe.Stats)!["splits"]!.AsObject().Count.ShouldBe(2, "both targets carried");
        _metrics.Sum("aggregate_split_reads_total").ShouldBe(0);

        // A reader showing a target from its carried entry still counts.
        await _h.Snapshots.ReadAvailableAsync(SplitDocs.Player, [SplitProbe.Badges], CancellationToken.None);
        _metrics.SumTagged("aggregate_split_reads_total", ("aggregateId", SplitProbe.Badges)).ShouldBe(1);
    }

    [Fact]
    public async Task A_write_back_whose_carry_cannot_be_built_is_counted_as_split_failed()
    {
        var badges = new PlayerAggregateDescriptor<SplitBadgesState>(SplitProbe.Badges, 1, clientVisible: true, () => new SplitBadgesState())
        {
            SplitFrom = new AggregateSplit(SplitProbe.Stats, SplitProbe.SourceSchemaVersion, _ => throw new InvalidOperationException("split bug")),
        };
        using var h = new RunnerHarness(null, new DescriptorModule(SplitProbe.Describe([SplitProbe.StatsDescriptor, badges, SplitProbe.StreakDescriptor, SplitProbe.NoteDescriptor])));
        using var metrics = new MetricCollector(h.Metrics);
        SplitDocs.Put(h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));
        var stored = SplitDocs.Peek(h, SplitProbe.Stats)!.ToJsonString();

        var execution = await h.RunAsync("split.stats_noop", new SplitEmpty());

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        SplitDocs.Peek(h, SplitProbe.Stats)!.ToJsonString().ShouldBe(stored, "the stale source is not written without its carry");
        metrics.SumTagged("aggregate_upgrade_writes_skipped_total", ("aggregateId", SplitProbe.Stats), ("reason", "split_failed")).ShouldBe(1);
        metrics.SumTagged("aggregate_read_failures_total", ("aggregateId", SplitProbe.Badges), ("reason", "split_failed")).ShouldBe(1);
    }

    /// <summary><c>stats</c> v3 carrying an entry for <c>ghost</c>, an aggregate that is not a split target of it (its <c>SplitFrom</c> removed).</summary>
    private static JsonObject GhostCarryingStats() =>
        SplitDocs.Doc(3, 7, new JsonObject { ["level"] = 3, ["xp"] = 40 }, new JsonObject { [Ghost] = SplitDocs.Entry(1, new JsonObject { ["seen"] = true }) });
}
