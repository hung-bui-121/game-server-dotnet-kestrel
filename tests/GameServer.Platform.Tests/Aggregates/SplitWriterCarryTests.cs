using GameServer.Platform.Aggregates;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>
/// Slice 026 T032 (FR-024): the single-aggregate writer does not probe the split targets, so a source it writes keeps its stored entries
/// and adds the ones of a pre-split source (conservative: an entry of a target stored meanwhile is pruned by the next command).
/// </summary>
public sealed class SplitWriterCarryTests : IDisposable
{
    private const string Entries = """{"badges":{"schemaVersion":1,"state":{"items":["a","b"]}},"streak":{"schemaVersion":2,"state":{"current":5,"best":9}}}""";

    private readonly RunnerHarness _h = SplitDocs.Harness();
    private readonly PlayerAggregateWriter _writer;

    public SplitWriterCarryTests()
    {
        _h.Registry.Validate(_h.Options, null).ShouldBeEmpty();
        _writer = new PlayerAggregateWriter(_h.Registry, _h.Store, _h.Serializer, _h.Clock, _h.Options, _h.Metrics);
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task A_pre_split_source_is_stored_at_the_new_version_with_both_entries()
    {
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        await _writer.UpdateAsync<SplitStatsState>(SplitDocs.Player, SplitProbe.Stats, s => s with { Xp = s.Xp + 1 }, CancellationToken.None);

        var stats = SplitDocs.Peek(_h, SplitProbe.Stats)!;
        stats["schemaVersion"]!.GetValue<int>().ShouldBe(3);
        stats["state"]!.ToJsonString().ShouldBe("""{"level":3,"xp":41}""");
        stats["splits"]!.ToJsonString().ShouldBe(Entries);
    }

    [Fact]
    public async Task A_source_with_entries_keeps_them_unchanged()
    {
        var splits = System.Text.Json.Nodes.JsonNode.Parse(Entries)!.AsObject();
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(3, 7, new() { ["level"] = 3, ["xp"] = 41 }, splits));

        await _writer.UpdateAsync<SplitStatsState>(SplitDocs.Player, SplitProbe.Stats, s => s with { Xp = s.Xp + 1 }, CancellationToken.None);

        var stats = SplitDocs.Peek(_h, SplitProbe.Stats)!;
        stats["rev"]!.GetValue<long>().ShouldBe(8);
        stats["splits"]!.ToJsonString().ShouldBe(Entries);
    }
}
