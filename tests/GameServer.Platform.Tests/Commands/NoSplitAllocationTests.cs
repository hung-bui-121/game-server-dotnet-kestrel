using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 026 review r1 m4: a game without a split pays nothing for the split-aware commit. The planner returns the handler's changes
/// unchanged without building a set when nothing is split and no touched document is stored at an older version, and loading a document
/// without a <c>splits</c> field allocates no carried-entry dictionary. The opt-in measurement (<c>GAMESERVER_PERF=1</c>) prints the bytes
/// one no-split command allocates on the calling thread (the in-memory store completes every await synchronously).
/// </summary>
public sealed class NoSplitAllocationTests(ITestOutputHelper output) : IDisposable
{
    private const string OptIn = "Opt-in: set GAMESERVER_PERF=1 to measure the bytes a no-split command allocates (026 review r1 m4).";
    private const int WarmUpRuns = 50;
    private const int MeasuredRuns = 500;

    private readonly RunnerHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task Write_backs_of_a_no_split_command_on_current_documents_allocate_nothing_and_return_the_changes()
    {
        (await _h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null))).Code.ShouldBe(CoreErrorCodes.Ok);
        var input = CounterInput(_h);
        var changes = AggregateWritePlanner.Changes(input);
        Func<IReadOnlyList<PlannedWrite>, bool> fits = _ => true;
        AggregateWritePlanner.WithWriteBacks(input, changes, enabled: true, fits);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var (writes, skipped) = AggregateWritePlanner.WithWriteBacks(input, changes, enabled: true, fits);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        writes.ShouldBeSameAs(changes);
        skipped.ShouldBeEmpty();
        allocated.ShouldBe(0);
    }

    /// <summary>
    /// r3 close review m1: in a game with a split, a command whose Touches are neither split sources nor targets (nor older documents)
    /// skips the write-back planning too (it ran for every command once any <c>SplitFrom</c> existed: +1.8 KB per command).
    /// </summary>
    [Fact]
    public async Task Write_backs_of_a_command_touching_no_split_aggregate_in_a_game_with_a_split_allocate_nothing()
    {
        using var h = new RunnerHarness(null, new DescriptorModule(SplitProbe.Describe()));
        h.Registry.Splits.IsEmpty.ShouldBeFalse();
        (await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null))).Code.ShouldBe(CoreErrorCodes.Ok);
        var input = CounterInput(h);
        var changes = AggregateWritePlanner.Changes(input);
        Func<IReadOnlyList<PlannedWrite>, bool> fits = _ => true;
        AggregateWritePlanner.WithWriteBacks(input, changes, enabled: true, fits);

        var before = GC.GetAllocatedBytesForCurrentThread();
        var (writes, skipped) = AggregateWritePlanner.WithWriteBacks(input, changes, enabled: true, fits);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        writes.ShouldBeSameAs(changes);
        skipped.ShouldBeEmpty();
        allocated.ShouldBe(0);
    }

    [Fact]
    public async Task A_document_without_splits_loads_with_the_shared_empty_carried_entries()
    {
        (await _h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null))).Code.ShouldBe(CoreErrorCodes.Ok);
        var document = await _h.Store.GetAsync(new DocumentKey("pa_counter", "p1"), CancellationToken.None);

        var first = _h.Serializer.Load(_h.Registry.GetAggregate("counter"), "p1", document);
        var second = _h.Serializer.Load(_h.Registry.GetAggregate("counter"), "p1", document);

        first.CarriedSplits.ShouldBeEmpty();
        first.CarriedSplits.ShouldBeSameAs(second.CarriedSplits);
    }

    [Fact]
    public async Task Measure_the_bytes_of_one_no_split_command()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("GAMESERVER_PERF") == "1", OptIn);
        for (var i = 0; i < WarmUpRuns; i++)
        {
            await _h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null));
        }

        var input = CounterInput(_h);
        var plannerBefore = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredRuns; i++)
        {
            var changes = AggregateWritePlanner.Changes(input);
            AggregateWritePlanner.WithWriteBacks(input, changes, enabled: true, receiptFits: _ => true);
        }

        var planner = (GC.GetAllocatedBytesForCurrentThread() - plannerBefore) / MeasuredRuns;

        var threadBefore = GC.GetAllocatedBytesForCurrentThread();
        var thread = Environment.CurrentManagedThreadId;
        for (var i = 0; i < MeasuredRuns; i++)
        {
            await _h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null));
        }

        Environment.CurrentManagedThreadId.ShouldBe(thread, "every await completed synchronously");
        var command = (GC.GetAllocatedBytesForCurrentThread() - threadBefore) / MeasuredRuns;
        output.WriteLine($"no-split command: {command} B/command; planner Changes + WithWriteBacks: {planner} B/command");
    }

    /// <summary>The planner input of an increment that changes the stored counter (current version, no split).</summary>
    private static AggregateWriteInput CounterInput(RunnerHarness harness)
    {
        var descriptor = harness.Registry.GetAggregate("counter");
        var document = harness.Store.GetAsync(new DocumentKey("pa_counter", "p1"), CancellationToken.None).GetAwaiter().GetResult();
        var loaded = harness.Serializer.Load(descriptor, "p1", document);
        var next = AggregateDocumentSerializer.SerializeState(new CounterState { Value = ((CounterState)loaded.State).Value + 1 }, descriptor);
        return new AggregateWriteInput(
            ["counter"],
            new Dictionary<string, LoadedAggregate>(StringComparer.Ordinal) { ["counter"] = loaded },
            new Dictionary<string, bool>(StringComparer.Ordinal),
            _ => next,
            harness.Registry.Splits,
            harness.Serializer,
            harness.Clock.UtcNow);
    }
}
