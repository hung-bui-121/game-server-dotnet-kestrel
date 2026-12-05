using GameServer.Platform.Aggregates;
using GameServer.Platform.Tests.Commands;
using GameServer.Platform.Tests.Infrastructure;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>
/// Slice 026 T002 (FR-016, SC-001): the key-value reads of every <see cref="PlayerSnapshotReader"/> member for a game without a split,
/// pinned before the reads became split-aware. One line per member: the member, then each store call (<c>get</c> or <c>getMany</c>) with
/// its keys in order. <c>UPDATE_GOLDEN=1</c> rewrites the fixture (only ever on the code it pins).
/// </summary>
public sealed class SnapshotReadKeysGoldenTests
{
    public const string Fixture = "tests/GameServer.Platform.Tests/Aggregates/Fixtures/snapshot-read-keys.txt";

    private const string PlayerId = "p_golden";

    [Fact]
    public async Task Every_reader_member_reads_the_pinned_keys()
    {
        using var harness = new RunnerHarness(null, GoldenModule.Create());
        var store = new RecordingStore(harness.Store);
        var reader = new PlayerSnapshotReader(harness.Registry, store, harness.Serializer, harness.Clock);
        var lines = new List<string>();

        async Task Record(string member, Func<Task> read)
        {
            store.KeyValueReads.Clear();
            await read();
            lines.Add(member + ": " + string.Join(" | ", store.KeyValueReads));
        }

        await Record("ReadAvailableAsync(all)", () => reader.ReadAvailableAsync(PlayerId, null, CancellationToken.None));
        await Record(
            "ReadAvailableAsync(list)",
            () => reader.ReadAvailableAsync(PlayerId, [GoldenModule.R, GoldenModule.A, GoldenModule.R], CancellationToken.None));
        await Record("ReadAllAvailableAsync", () => reader.ReadAllAvailableAsync(PlayerId, CancellationToken.None));
        await Record("ReadAsync(all)", () => reader.ReadAsync(PlayerId, null, CancellationToken.None));
        await Record("ReadAsync(list)", () => reader.ReadAsync(PlayerId, [GoldenModule.A], CancellationToken.None));
        await Record("ReadAllAsync", () => reader.ReadAllAsync(PlayerId, CancellationToken.None));
        await Record("ReadOneAsync", () => reader.ReadOneAsync(PlayerId, GoldenModule.B, CancellationToken.None));
        await Record("ReadClientVisibleAsync", () => reader.ReadClientVisibleAsync(PlayerId, GoldenModule.A, CancellationToken.None));

        GoldenFiles.Match(Fixture, string.Concat(lines.Select(l => l + "\n")));
    }
}
