using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Errors;
using GameServer.Platform.Commands;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 026 T030, T031, T035 (FR-020..FR-025): the runner reads a split target with its source and probes the targets of a touched source;
/// a written source carries the split state of every absent target, prunes the entry of a stored one, and a target's first write starts
/// from its split state. A carry that cannot be built fails the command and writes nothing.
/// </summary>
public sealed class CommandRunnerSplitTests : IDisposable
{
    private const string StatsDocFields = "schemaVersion,rev,updatedAtUtc,state,splits";
    private const string BadgesEntry = """{"schemaVersion":1,"state":{"items":["a","b"]}}""";
    private const string StreakEntry = """{"schemaVersion":2,"state":{"current":5,"best":9}}""";

    private readonly RunnerHarness _h = SplitDocs.Harness();
    private readonly MetricCollector _metrics;

    public CommandRunnerSplitTests()
    {
        _h.Registry.Validate(_h.Options, null).ShouldBeEmpty();
        _metrics = new MetricCollector(_h.Metrics);
    }

    public void Dispose()
    {
        _metrics.Dispose();
        _h.Dispose();
    }

    [Theory]
    [InlineData("split.badges", "pa_badges,pa_stats,receipts")]
    [InlineData("split.stats", "pa_stats,pa_badges,pa_streak,receipts")]
    [InlineData("split.both", "pa_stats,pa_badges,pa_streak,receipts")]
    [InlineData("split.badges_read", "pa_split_note,pa_badges,pa_stats,receipts")]
    public async Task The_transaction_reads_the_hidden_source_and_the_probes_before_the_receipt(string operation, string collections)
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));
        var recording = new RecordingStore(_h.Store);

        var execution = await _h.RunAsync(operation, Request(operation), runner: _h.CreateRunner(recording));

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        string.Join(',', recording.ReadKeys.ShouldHaveSingleItem().Select(k => k.Collection)).ShouldBe(collections);
        recording.ReadKeys[0].Where(k => k.Collection != "receipts").ShouldAllBe(k => k.Key == SplitDocs.Player);
    }

    [Fact]
    public async Task The_receipt_lists_only_the_declared_aggregates()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        await _h.RunAsync("split.badges", new SplitBadgeRequest("w"));

        var receipt = _h.Store.All(ReceiptDocument.Collection).ShouldHaveSingleItem().Content;
        receipt["schemaVersions"]!.ToJsonString().ShouldBe("""{"badges":1}""");
    }

    [Fact]
    public async Task A_source_write_carries_the_targets_then_their_first_write_starts_from_the_entry_and_the_next_source_write_prunes_it()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        // (1) stats-only change on a v2 source: stored v3 with both entries (the split states at the targets' code versions).
        (await _h.RunAsync("split.stats", new SplitStatsRequest(1))).Code.ShouldBe(CoreErrorCodes.Ok);
        var stats = SplitDocs.Peek(_h, SplitProbe.Stats)!;
        string.Join(',', stats.Select(p => p.Key)).ShouldBe(StatsDocFields);
        (stats["schemaVersion"]!.GetValue<int>(), stats["rev"]!.GetValue<long>()).ShouldBe((3, 7L));
        stats["state"]!.ToJsonString().ShouldBe("""{"level":3,"xp":41}""");
        stats["splits"]!.ToJsonString().ShouldBe($$"""{"badges":{{BadgesEntry}},"streak":{{StreakEntry}}}""");
        _metrics.SumTagged("aggregate_split_writes_total", ("aggregateId", SplitProbe.Badges), ("kind", "carried")).ShouldBe(1);
        _metrics.SumTagged("aggregate_split_writes_total", ("aggregateId", SplitProbe.Streak), ("kind", "carried")).ShouldBe(1);

        // (2) badges-only change: inserted at rev 1 from the carried state; stats is not touched, so it is not written.
        var execution = await _h.RunAsync("split.badges", new SplitBadgeRequest("w"));
        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        var update = execution.Updates.ShouldHaveSingleItem();
        (update.AggregateId, update.BaseRev, update.NewRev).ShouldBe((SplitProbe.Badges, 0L, 1L));
        var badges = SplitDocs.Peek(_h, SplitProbe.Badges)!;
        (badges["schemaVersion"]!.GetValue<int>(), badges["rev"]!.GetValue<long>()).ShouldBe((1, 1L));
        badges["state"]!.ToJsonString().ShouldBe("""{"items":["a","b","w"]}""");
        SplitDocs.Peek(_h, SplitProbe.Stats)!.ToJsonString().ShouldBe(stats.ToJsonString());
        _metrics.SumTagged("aggregate_split_writes_total", ("aggregateId", SplitProbe.Badges), ("kind", "materialized")).ShouldBe(1);

        // (3) the next stats change prunes the entry of the stored target and keeps the other.
        (await _h.RunAsync("split.stats", new SplitStatsRequest(1))).Code.ShouldBe(CoreErrorCodes.Ok);
        SplitDocs.Peek(_h, SplitProbe.Stats)!["splits"]!.ToJsonString().ShouldBe($$"""{"streak":{{StreakEntry}}}""");
        _metrics.SumTagged("aggregate_split_writes_total", ("aggregateId", SplitProbe.Badges), ("kind", "pruned")).ShouldBe(1);
        SplitDocs.Peek(_h, SplitProbe.Badges)!["state"]!.ToJsonString().ShouldBe("""{"items":["a","b","w"]}""");
    }

    [Fact]
    public async Task A_command_writing_the_source_and_a_target_carries_only_the_other_target()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        // (4)
        (await _h.RunAsync("split.both", new SplitBothRequest(1, "x"))).Code.ShouldBe(CoreErrorCodes.Ok);

        SplitDocs.Peek(_h, SplitProbe.Badges)!["state"]!.ToJsonString().ShouldBe("""{"items":["a","b","x"]}""");
        SplitDocs.Peek(_h, SplitProbe.Stats)!["splits"]!.ToJsonString().ShouldBe($$"""{"streak":{{StreakEntry}}}""");
    }

    [Fact]
    public async Task A_carry_that_cannot_be_built_fails_the_command_and_writes_nothing()
    {
        // (5) InitialState throws: the moved part is never dropped.
        var badges = new PlayerAggregateDescriptor<SplitBadgesState>(SplitProbe.Badges, 1, clientVisible: true, () => new SplitBadgesState())
        {
            SplitFrom = new AggregateSplit(SplitProbe.Stats, SplitProbe.SourceSchemaVersion, _ => throw new InvalidOperationException("split bug")),
        };
        using var h = new RunnerHarness(null, new DescriptorModule(SplitProbe.Describe([SplitProbe.StatsDescriptor, badges, SplitProbe.StreakDescriptor, SplitProbe.NoteDescriptor])));
        SplitDocs.Put(h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));
        var stored = SplitDocs.Peek(h, SplitProbe.Stats)!.ToJsonString();

        var ex = await Should.ThrowAsync<GameServerException>(() => h.RunAsync("split.stats", new SplitStatsRequest(1)));

        ex.Code.ShouldBe(CoreErrorCodes.AggregateUnreadable);
        SplitDocs.Peek(h, SplitProbe.Stats)!.ToJsonString().ShouldBe(stored);
        h.Store.Count(ReceiptDocument.Collection).ShouldBe(0);
    }

    [Fact]
    public async Task A_source_whose_carries_exceed_its_hard_limit_is_refused_and_nothing_is_written()
    {
        // (6) the v3 state is small; the carried badges are not.
        var many = Enumerable.Range(0, 700).Select(i => i.ToString("D4") + new string('x', 96)).ToArray();
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitProbe.StatsV2(3, 40, many, 5, 9)));
        var stored = SplitDocs.Peek(_h, SplitProbe.Stats)!.ToJsonString();

        var execution = await _h.RunAsync("split.stats", new SplitStatsRequest(1));

        execution.Code.ShouldBe(CoreErrorCodes.AggregateTooLarge);
        SplitDocs.Peek(_h, SplitProbe.Stats)!.ToJsonString().ShouldBe(stored);
        SplitDocs.Peek(_h, SplitProbe.Badges).ShouldBeNull();
    }

    [Fact]
    public async Task A_source_with_no_target_needing_an_entry_has_no_splits_field()
    {
        // (7) a v2 source whose split states are the defaults (no badges, no streak block), and a source written for the first time.
        var empty = new JsonObject { ["level"] = 1, ["xp"] = 2, ["badges"] = new JsonArray() };
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, empty));

        (await _h.RunAsync("split.stats", new SplitStatsRequest(1))).Code.ShouldBe(CoreErrorCodes.Ok);
        (await _h.RunAsync("split.stats", new SplitStatsRequest(1), playerId: "p_new")).Code.ShouldBe(CoreErrorCodes.Ok);

        string.Join(',', SplitDocs.Peek(_h, SplitProbe.Stats)!.Select(p => p.Key)).ShouldBe("schemaVersion,rev,updatedAtUtc,state");
        string.Join(',', SplitDocs.Peek(_h, SplitProbe.Stats, "p_new")!.Select(p => p.Key)).ShouldBe("schemaVersion,rev,updatedAtUtc,state");
        _metrics.Sum("aggregate_split_writes_total").ShouldBe(0);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Two_first_writes_of_a_target_never_duplicate_it(bool file)
    {
        // T035: another command inserts badges between this command's read and its commit; this one re-runs its round on the stored target.
        using var split = SplitDocs.Open(file);
        var h = split.Harness;
        await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));
        var recording = new RecordingStore(split.Store);
        recording.AfterRead = async _ =>
        {
            recording.AfterRead = null;
            (await h.RunAsync("split.badges", new SplitBadgeRequest("y"))).Code.ShouldBe(CoreErrorCodes.Ok);
        };

        var execution = await h.RunAsync("split.badges", new SplitBadgeRequest("x"), runner: h.CreateRunner(recording));

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        recording.BodyRuns.ShouldBe(2, "the insert race re-runs the round");
        var badges = split.Peek(SplitProbe.Badges)!;
        badges["state"]!.ToJsonString().ShouldBe("""{"items":["a","b","y","x"]}""");
        badges["rev"]!.GetValue<long>().ShouldBe(2);
        split.Store.Count("pa_" + SplitProbe.Badges).ShouldBe(1);
    }

    private static object Request(string operation) => operation switch
    {
        "split.badges" => new SplitBadgeRequest("w"),
        "split.stats" => new SplitStatsRequest(1),
        "split.both" => new SplitBothRequest(1, "w"),
        _ => new SplitEmpty(),
    };
}
