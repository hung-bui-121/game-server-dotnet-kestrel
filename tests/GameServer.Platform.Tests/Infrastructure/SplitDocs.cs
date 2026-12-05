using System.Text.Json.Nodes;
using GameServer.Modules;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Persistence;
using GameServer.Platform.Testing;
using GameServer.Platform.Tests.Persistence;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Infrastructure;

/// <summary>Raw documents of the slice 026 split fixture (<see cref="SplitProbe"/>), written and read past the framework.</summary>
internal static class SplitDocs
{
    public const string Player = "p1";

    /// <summary>A harness with the split fixture module (and <paramref name="configure"/>d options).</summary>
    public static RunnerHarness Harness(Action<GameServerOptions>? configure = null) => new(configure, new DescriptorModule(SplitProbe.Describe()));

    /// <summary>The <c>updatedAtUtc</c> of <see cref="Doc"/> by default: long before the harness clock (written outside the torn window).</summary>
    public const string WrittenLongAgo = "2026-01-01T00:00:00.000Z";

    /// <summary>A stored envelope (slice 019) with an optional <c>splits</c> field and <c>updatedAtUtc</c> (default <see cref="WrittenLongAgo"/>).</summary>
    public static JsonObject Doc(int schemaVersion, long rev, JsonObject state, JsonObject? splits = null, string updatedAtUtc = WrittenLongAgo)
    {
        var document = new JsonObject
        {
            ["schemaVersion"] = schemaVersion,
            ["rev"] = rev,
            ["updatedAtUtc"] = updatedAtUtc,
            ["state"] = state.Parent is null ? state : state.DeepClone(),
        };
        if (splits is not null)
        {
            document["splits"] = splits.Parent is null ? splits : splits.DeepClone();
        }

        return document;
    }

    /// <summary>A <c>splits</c> entry.</summary>
    public static JsonObject Entry(int schemaVersion, JsonObject state) => new() { ["schemaVersion"] = schemaVersion, ["state"] = state };

    public static DocumentKey Key(string aggregateId, string player = Player) => new("pa_" + aggregateId, player);

    public static StoredDocument Stored(string aggregateId, JsonObject document, string player = Player) => new(Key(aggregateId, player), document, null);

    public static void Put(RunnerHarness harness, string aggregateId, JsonObject document, string player = Player) =>
        harness.Store.Seed(Key(aggregateId, player), document);

    public static JsonObject? Peek(RunnerHarness harness, string aggregateId, string player = Player) => harness.Store.Peek(Key(aggregateId, player));

    /// <summary>The v2 <c>stats</c> of the fixture's standard player: level 3, xp 40, badges a/b, streak 5 (best 9).</summary>
    public static JsonObject StatsV2() => SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9);

    /// <summary>
    /// A split harness on the in-memory store or on a file store in a temporary folder (<paramref name="file"/>): the runner, the readers
    /// and <see cref="SplitStore.Put"/> / <see cref="SplitStore.Peek"/> use the same store.
    /// </summary>
    public static SplitStore Open(bool file, params IGameModule[] extraModules) => new(file, extraModules);
}

/// <summary>A <see cref="RunnerHarness"/> with the split fixture over the in-memory or the file store (see <see cref="SplitDocs.Open"/>).</summary>
internal sealed class SplitStore : IDisposable
{
    private readonly FileStoreTestFolder? _folder;
    private readonly FileDocumentStore? _file;

    public SplitStore(bool file, IGameModule[] extraModules)
    {
        if (file)
        {
            _folder = new FileStoreTestFolder();
            _file = _folder.Open(new FakeClock());
        }

        Harness = new RunnerHarness(null, _file?.Store, [new DescriptorModule(SplitProbe.Describe()), .. extraModules]);
        Store = _file?.Store ?? Harness.Store;
    }

    public RunnerHarness Harness { get; }

    /// <summary>The store the runner uses (the file store's index with its commit writer, or the harness's in-memory store).</summary>
    public InMemoryDocumentStore Store { get; }

    /// <summary>Writes a raw document through the store (persisted on the file store).</summary>
    public async Task PutAsync(string aggregateId, JsonObject document, string player = SplitDocs.Player) =>
        (await Store.InsertIfAbsentAsync(SplitDocs.Key(aggregateId, player), document, CancellationToken.None)).ShouldBeTrue();

    public JsonObject? Peek(string aggregateId, string player = SplitDocs.Player) => Store.Peek(SplitDocs.Key(aggregateId, player));

    public void Dispose()
    {
        Harness.Dispose();
        _file?.Dispose();
        _folder?.Dispose();
    }
}
