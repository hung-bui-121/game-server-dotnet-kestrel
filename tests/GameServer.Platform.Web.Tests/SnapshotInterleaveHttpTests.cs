using System.Net;
using GameServer.Modules.Economy;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 022 T051 (FG-031, SC-004): over HTTP on the local store, a shop buy committing between the <c>inventory</c> and
/// <c>wallet</c> keys of one snapshot read gives a snapshot that mixes the two commits — what Couchbase's parallel key reads can
/// return — on the in-memory and the file store.
/// </summary>
public sealed class SnapshotInterleaveHttpTests
{
    private const string SnapshotRoute = "/api/v1/player/snapshot";

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_buy_committing_inside_the_snapshot_read_gives_sections_from_two_commits(TestStoreKind storeKind)
    {
        await using var host = await SampleTestHost.StartAsync(modules: GameHttp.FullGame, storeKind: storeKind);
        var (player, _) = await host.NewPlayerAsync();
        (await player.CheatAsync("gold", 1000)).Code.ShouldBe("OK");
        var before = await SnapshotAsync(player);

        // inventory (first key) is read before the buy commits, wallet after it.
        host.Store.Faults.InterleaveNextGetMany(
            1,
            async () => (await player.BuyAsync("potion_pack", 1)).Code.ShouldBe("OK"),
            collection: "pa_" + EconomyAggregates.Wallet);
        var skewed = await SnapshotAsync(player);
        var after = await SnapshotAsync(player);

        host.Store.Faults.Pending.ShouldBe(0);
        Rev(after, EconomyAggregates.Inventory).ShouldBeGreaterThan(Rev(before, EconomyAggregates.Inventory));
        Rev(after, EconomyAggregates.Wallet).ShouldBeGreaterThan(Rev(before, EconomyAggregates.Wallet));
        Rev(skewed, EconomyAggregates.Inventory).ShouldBe(Rev(before, EconomyAggregates.Inventory), "read before the commit");
        Rev(skewed, EconomyAggregates.Wallet).ShouldBe(Rev(after, EconomyAggregates.Wallet), "read after the commit");
        Payload(skewed, EconomyAggregates.Inventory).ShouldBe(Payload(before, EconomyAggregates.Inventory));
        Payload(skewed, EconomyAggregates.Wallet).ShouldBe(Payload(after, EconomyAggregates.Wallet));
    }

    private static async Task<SnapshotResponse> SnapshotAsync(GamePlayer player)
    {
        var request = new SnapshotRequest();
        request.Sections.Add([EconomyAggregates.Inventory, EconomyAggregates.Wallet]);
        var response = await player.Client.PostProtobufAsync(SnapshotRoute, request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadProtobufAsync<SnapshotResponse>();
    }

    private static long Rev(SnapshotResponse snapshot, string id) => snapshot.Sections.Single(s => s.Id == id).Rev;

    private static string Payload(SnapshotResponse snapshot, string id) => snapshot.Sections.Single(s => s.Id == id).Payload.ToBase64();
}
