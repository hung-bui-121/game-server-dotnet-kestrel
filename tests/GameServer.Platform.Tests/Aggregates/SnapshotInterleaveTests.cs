using GameServer.Platform.Tests.Infrastructure;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>
/// Slice 022 T051 (FG-031, SC-004): on the local store a test reproduces what Couchbase's parallel key reads can return — a
/// snapshot whose sections come from different commits — by placing a command's commit between two keys of the snapshot read.
/// </summary>
public sealed class SnapshotInterleaveTests : IDisposable
{
    private const string PlayerId = "p_skew";

    private readonly RunnerHarness _h = new();

    /// <summary>Changes both sections (a new probe size, counter + 1): each commit moves both revisions.</summary>
    private Task GrowAsync(int probeBytes) => _h.RunAsync(GrowHandler.Descriptor.Operation, new GrowRequest(probeBytes, 0, 1), PlayerId);

    [Fact]
    public async Task A_command_committing_between_two_keys_gives_a_snapshot_with_mixed_revisions()
    {
        await GrowAsync(8);
        string[] sections = [CounterAggregates.Counter, ProbeAggregates.Probe];
        var before = await _h.Snapshots.ReadAvailableAsync(PlayerId, sections, CancellationToken.None);
        before.Sections.Select(s => s.Rev).ShouldBe([1L, 1L]);

        _h.Store.Faults.InterleaveNextGetMany(1, () => GrowAsync(16));
        var skewed = await _h.Snapshots.ReadAvailableAsync(PlayerId, sections, CancellationToken.None);

        skewed.Sections.Select(s => s.Rev).ShouldBe([1L, 2L], "counter read before the commit, probe after it");
        ((CounterState)skewed.Sections[0].State).Value.ShouldBe(1);
        _h.Store.Faults.Pending.ShouldBe(0);

        var after = await _h.Snapshots.ReadAvailableAsync(PlayerId, sections, CancellationToken.None);
        after.Sections.Select(s => s.Rev).ShouldBe([2L, 2L], "without an entry the snapshot read is atomic");
    }

    public void Dispose() => _h.Dispose();
}
