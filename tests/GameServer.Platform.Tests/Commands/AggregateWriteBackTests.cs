using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 026 T041, T042 (FR-040..FR-045): a committed command also writes each aggregate of its Touches that it left unchanged and that is
/// stored at an older version or is a split target built from its source; a write-back never changes the outcome (dropped over its hard
/// limit or when only it would push the receipt over its limit). Per-document counters: <c>aggregate_upgrade_writes_total{writer}</c>,
/// <c>aggregate_split_writes_total{kind}</c>, <c>aggregate_upgrade_writes_skipped_total{reason}</c>.
/// </summary>
public sealed class AggregateWriteBackTests
{
    private const string Big = "wb_big";
    private static readonly DocumentKey CounterKey = new("pa_counter", SplitDocs.Player);

    [Fact]
    public async Task An_old_version_aggregate_left_unchanged_is_written_at_the_code_version()
    {
        // (1)
        using var h = Harness();
        using var metrics = new MetricCollector(h.Metrics);
        SeedCounterV1(h);

        var execution = await h.RunAsync(NoChangeHandler.Descriptor.Operation, Unit.Value);

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        var stored = h.Store.Peek(CounterKey)!;
        (stored["schemaVersion"]!.GetValue<int>(), stored["rev"]!.GetValue<long>()).ShouldBe((2, 4L));
        stored["state"]!.ToJsonString().ShouldBe("""{"value":7,"increments":0}""");
        Receipt(h)["aggregates"]!.ToJsonString().ShouldBe("""[{"aggregateId":"counter","newRev":4}]""");
        var update = execution.Updates.ShouldHaveSingleItem();
        (update.AggregateId, update.BaseRev, update.NewRev, update.State).ShouldBe(("counter", 3L, 4L, (object)new CounterState { Value = 7, Increments = 0 }));
        metrics.SumTagged("aggregate_upgrade_writes_total", ("aggregateId", "counter"), ("writer", "write_back")).ShouldBe(1);
        metrics.SumTagged("aggregate_upgrade_writes_total", ("aggregateId", "counter"), ("writer", "command")).ShouldBe(0);
    }

    [Fact]
    public async Task The_setting_off_writes_only_what_the_handler_changed()
    {
        // (2)
        using var h = Harness(o => o.Aggregates.WriteBackUpgrades = false);
        using var metrics = new MetricCollector(h.Metrics);
        SeedCounterV1(h);
        var before = h.Store.Peek(CounterKey)!.ToJsonString();

        var execution = await h.RunAsync(NoChangeHandler.Descriptor.Operation, Unit.Value);

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        execution.Updates.ShouldBeEmpty();
        h.Store.Peek(CounterKey)!.ToJsonString().ShouldBe(before);
        Receipt(h)["aggregates"]!.AsArray().ShouldBeEmpty();
        metrics.Sum("aggregate_upgrade_writes_total").ShouldBe(0);
    }

    [Fact]
    public async Task An_old_version_aggregate_only_read_is_not_written()
    {
        // (3)
        using var h = Harness();
        SeedCounterV1(h);
        var before = h.Store.Peek(CounterKey)!.ToJsonString();

        (await h.RunAsync(ReadCounterHandler.Descriptor.Operation, Unit.Value)).Code.ShouldBe(CoreErrorCodes.Ok);

        h.Store.Peek(CounterKey)!.ToJsonString().ShouldBe(before);
        Receipt(h)["aggregates"]!.AsArray().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_rejected_command_writes_nothing()
    {
        // (4)
        using var h = Harness();
        SeedCounterV1(h);
        var before = h.Store.Peek(CounterKey)!.ToJsonString();

        (await h.RunAsync(RejectCounterHandler.Descriptor.Operation, Unit.Value)).Code.ShouldBe(ProbeErrors.AlreadyClaimed);

        h.Store.Peek(CounterKey)!.ToJsonString().ShouldBe(before);
    }

    [Fact]
    public async Task A_write_back_over_the_hard_limit_is_skipped_and_the_command_commits()
    {
        // (5) a v1 document already over the hard limit (stored before the limit, or grown by its upgrade).
        using var h = Harness();
        using var metrics = new MetricCollector(h.Metrics);
        var key = new DocumentKey("pa_" + Big, SplitDocs.Player);
        h.Store.Seed(key, SplitDocs.Doc(1, 2, new JsonObject { ["blob"] = new string('x', 70 * 1024) }));
        var before = h.Store.Peek(key)!.ToJsonString();

        var execution = await h.RunAsync(TouchBigHandler.Descriptor.Operation, Unit.Value);

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        h.Store.Peek(key)!.ToJsonString().ShouldBe(before);
        metrics.SumTagged("aggregate_upgrade_writes_skipped_total", ("aggregateId", Big), ("reason", "too_large")).ShouldBe(1);
        metrics.Sum("aggregate_upgrade_writes_total").ShouldBe(0);
    }

    [Fact]
    public async Task Write_backs_that_alone_push_the_receipt_over_its_limit_are_dropped_and_the_answer_is_the_setting_off_one()
    {
        // (6) the receipt limit is the size the runner measured for the receipt without write-backs.
        const string RequestId = "8f0d3c55-4f1e-4d39-9a51-0c2f6b0e5d11";
        using var off = Harness(o => o.Aggregates.WriteBackUpgrades = false);
        using var offMetrics = new MetricCollector(off.Metrics);
        SeedCounterV1(off);
        var plain = await off.RunAsync(NoChangeHandler.Descriptor.Operation, Unit.Value, requestId: RequestId);
        var limit = (int)offMetrics.Values("receipt_size_bytes").ShouldHaveSingleItem();

        using var h = Harness(o => o.Commands.ReceiptMaxBytes = limit);
        using var metrics = new MetricCollector(h.Metrics);
        SeedCounterV1(h);
        var execution = await h.RunAsync(NoChangeHandler.Descriptor.Operation, Unit.Value, requestId: RequestId);

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        execution.Updates.ShouldBeEmpty();
        execution.Result.ShouldBe(plain.Result);
        Receipt(h).ToJsonString().ShouldBe(Receipt(off).ToJsonString());
        h.Store.Peek(CounterKey)!["schemaVersion"]!.GetValue<int>().ShouldBe(1);
        metrics.SumTagged("aggregate_upgrade_writes_skipped_total", ("aggregateId", "counter"), ("reason", "receipt_limit")).ShouldBe(1);
    }

    [Fact]
    public async Task A_no_op_touch_of_absent_split_targets_materializes_them_and_of_a_pre_split_source_settles_its_carry()
    {
        // (7)
        using var h = Harness();
        using var metrics = new MetricCollector(h.Metrics);
        SplitDocs.Put(h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        var targets = await h.RunAsync("split.targets_noop", new SplitEmpty());

        targets.Code.ShouldBe(CoreErrorCodes.Ok);
        SplitDocs.Peek(h, SplitProbe.Badges)!["state"]!.ToJsonString().ShouldBe("""{"items":["a","b"]}""");
        SplitDocs.Peek(h, SplitProbe.Streak)!["state"]!.ToJsonString().ShouldBe("""{"current":5,"best":9}""");
        targets.Updates.Select(u => (u.AggregateId, u.BaseRev, u.NewRev)).ShouldBe([(SplitProbe.Badges, 0L, 1L), (SplitProbe.Streak, 0L, 1L)]);
        metrics.SumTagged("aggregate_split_writes_total", ("aggregateId", SplitProbe.Badges), ("kind", "materialized")).ShouldBe(1);
        metrics.SumTagged("aggregate_split_writes_total", ("aggregateId", SplitProbe.Streak), ("kind", "materialized")).ShouldBe(1);

        // The source, touched and unchanged, is written at v3 without entries: both targets are stored now.
        (await h.RunAsync("split.stats_noop", new SplitEmpty())).Code.ShouldBe(CoreErrorCodes.Ok);
        var stats = SplitDocs.Peek(h, SplitProbe.Stats)!;
        (stats["schemaVersion"]!.GetValue<int>(), stats["rev"]!.GetValue<long>()).ShouldBe((3, 7L));
        stats.ContainsKey("splits").ShouldBeFalse();
        metrics.SumTagged("aggregate_upgrade_writes_total", ("aggregateId", SplitProbe.Stats), ("writer", "write_back")).ShouldBe(1);
    }

    [Fact]
    public async Task Current_version_documents_get_no_extra_write()
    {
        // (8)
        using var h = Harness();
        (await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null))).Code.ShouldBe(CoreErrorCodes.Ok);
        var before = h.Store.Peek(CounterKey)!.ToJsonString();

        var execution = await h.RunAsync(NoChangeHandler.Descriptor.Operation, Unit.Value);

        execution.Updates.ShouldBeEmpty();
        h.Store.Peek(CounterKey)!.ToJsonString().ShouldBe(before);
    }

    [Fact]
    public async Task Each_writer_counts_an_upgraded_document_once()
    {
        // T042: the command that changes an old document (once, not per later command), then the single-aggregate writer.
        using var h = Harness();
        using var metrics = new MetricCollector(h.Metrics);
        SeedCounterV1(h);

        await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null));
        await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null));
        SeedCounterV1(h, "p2");
        var writer = new PlayerAggregateWriter(h.Registry, h.Store, h.Serializer, h.Clock, h.Options, h.Metrics);
        await writer.UpdateAsync<CounterState>("p2", "counter", c => c with { Value = c.Value + 1 }, CancellationToken.None);
        await writer.UpdateAsync<CounterState>("p2", "counter", c => c with { Value = c.Value + 1 }, CancellationToken.None);

        metrics.SumTagged("aggregate_upgrade_writes_total", ("aggregateId", "counter"), ("writer", "command")).ShouldBe(1);
        metrics.SumTagged("aggregate_upgrade_writes_total", ("aggregateId", "counter"), ("writer", "writer")).ShouldBe(1);
        metrics.Sum("aggregate_upgrade_writes_total").ShouldBe(2);
    }

    private static RunnerHarness Harness(Action<GameServerOptions>? configure = null) =>
        new(configure, new DescriptorModule(SplitProbe.Describe()), new DescriptorModule(WriteBackModule()));

    private static void SeedCounterV1(RunnerHarness h, string player = SplitDocs.Player) =>
        h.Store.Seed(CounterKey with { Key = player }, SplitDocs.Doc(1, 3, new JsonObject { ["value"] = 7 }));

    private static JsonObject Receipt(RunnerHarness h) => h.Store.All(ReceiptDocument.Collection).ShouldHaveSingleItem().Content;

    private static ModuleDescriptor WriteBackModule() => new()
    {
        Name = "test.write_back",
        DependsOn = ["counter", "probe"],
        Aggregates =
        [
            new PlayerAggregateDescriptor<ProbeState>(Big, 2, clientVisible: false, () => new ProbeState(), [new DelegateAggregateUpgrader(1, s => s)]),
        ],
        Commands =
        [
            Command.Define<Unit, Unit>(ReadCounterHandler.Descriptor).HandledBy<ReadCounterHandler>(),
            Command.Define<Unit, Unit>(RejectCounterHandler.Descriptor).HandledBy<RejectCounterHandler>(),
            Command.Define<Unit, Unit>(TouchBigHandler.Descriptor).HandledBy<TouchBigHandler>(),
        ],
    };

    /// <summary>Touches <c>probe</c> and reads <c>counter</c>; sets nothing.</summary>
    private sealed class ReadCounterHandler : ICommandHandler<Unit, Unit>
    {
        public static CommandDescriptor Descriptor { get; } = new("wb.read_counter", [ProbeAggregates.Probe], reads: ["counter"]);

        public ValueTask<CommandOutcome<Unit>> HandleAsync(Unit request, ICommandContext context) => ValueTask.FromResult(CommandOutcome<Unit>.Ok(Unit.Value));
    }

    /// <summary>Touches <c>counter</c> and rejects.</summary>
    private sealed class RejectCounterHandler : ICommandHandler<Unit, Unit>
    {
        public static CommandDescriptor Descriptor { get; } = new("wb.reject_counter", ["counter"]);

        public ValueTask<CommandOutcome<Unit>> HandleAsync(Unit request, ICommandContext context) =>
            ValueTask.FromResult(CommandOutcome<Unit>.Reject(ProbeErrors.AlreadyClaimed));
    }

    /// <summary>Touches <c>wb_big</c>; sets nothing.</summary>
    private sealed class TouchBigHandler : ICommandHandler<Unit, Unit>
    {
        public static CommandDescriptor Descriptor { get; } = new("wb.touch_big", [Big]);

        public ValueTask<CommandOutcome<Unit>> HandleAsync(Unit request, ICommandContext context) => ValueTask.FromResult(CommandOutcome<Unit>.Ok(Unit.Value));
    }
}
