using System.Diagnostics.Metrics;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.Logging;
using Shouldly;
using IapWire = GameServer.Modules.Iap.Protocol.V1;
using Wire = SampleGame.Protocol.V1;

namespace SampleGame.Tests;

/// <summary>
/// Slice 024 T051 (FR-060, FR-061, SC-002) over HTTP with the fake verifier, on the committed sample config
/// (<c>samples/SampleHost/config</c>) and the sample host's IAP registration: the stage packs of <c>stage_packs.json</c> are sold by
/// <see cref="StagePackResolver"/> by the player's unlocked stage, the <c>iap.json</c> products as in 023. In-memory and File.
/// </summary>
public sealed class IapSelfGrantingHttpTests
{
    private const long GemCap = 1_000_000;
    private const long SwordCap = 10;
    private const int SwordPriceInGem = 50;

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_stage_pack_grants_by_stage_touching_only_the_wallet_and_iap(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();
        await ReachStageAsync(player, 3);
        var gemBefore = (await player.WalletAsync()).Balances.GetValueOrDefault("gem");
        var requestId = Guid.NewGuid().ToString();

        var bought = await player.IapAsync("google", "stage_pack", "valid:sp-1", requestId);

        bought.Code.ShouldBe("OK");
        Granted(bought).ShouldBe([("gem", 300L)]);
        bought.Updates.Select(u => u.Id).ShouldBe([EconomyAggregates.Wallet, IapAggregates.Iap], ignoreOrder: true);
        ((await player.WalletAsync()).Balances["gem"] - gemBefore).ShouldBe(300);
        var ledger = IapLedger(host, player).ShouldHaveSingleItem();
        ledger["resource"]!.GetValue<string>().ShouldBe("gem");
        var payment = Payments(host, player).ShouldHaveSingleItem();
        ledger["externalReference"]!.GetValue<string>().ShouldBe(payment["transactionID"]!.GetValue<string>());
        payment["productId"]!.GetValue<string>().ShouldBe("stage_pack");
        (await IapStateAsync(player)).PurchaseCounts["google:stage_pack"].ShouldBe(1);

        var replay = await player.IapAsync("google", "stage_pack", "valid:sp-1", requestId);
        replay.Replayed.ShouldBeTrue();
        replay.Result.ShouldBe(bought.Result);
        var again = await player.IapAsync("google", "stage_pack", "valid:sp-1");
        again.Code.ShouldBe("ALREADY_GRANTED");
        again.Details["granted_to"].ShouldBe("this_player");
        IapLedger(host, player).Count.ShouldBe(1, "neither the replay nor ALREADY_GRANTED grants");
        Payments(host, player).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_stage_bundle_grants_gems_and_potions_touching_the_inventory_too(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();
        await ReachStageAsync(player, 2);
        var potionBefore = (await player.InventoryAsync()).Items.GetValueOrDefault("potion"); // battle drops

        var bought = await player.IapAsync("google", "stage_bundle", "valid:sb-1");

        bought.Code.ShouldBe("OK");
        Granted(bought).ShouldBe([("gem", 100L), ("potion", 3L)]);
        bought.Updates.Select(u => u.Id).ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap], ignoreOrder: true);
        ((await player.InventoryAsync()).Items["potion"] - potionBefore).ShouldBe(3);
        IapLedger(host, player).Select(l => l["resource"]!.GetValue<string>()).ShouldBe(["gem", "potion"]);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_stage_pack_over_the_gem_cap_commits_nothing_and_is_granted_once_there_is_room(TestStoreKind store)
    {
        using var listener = new MeterListener();
        var counted = 0L;
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == IapMetrics.MeterName && instrument.Name == "iap_self_grant_rejected_total")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref counted, value));
        listener.Start();
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();
        await ReachStageAsync(player, 3);
        var gem = (await player.WalletAsync()).Balances.GetValueOrDefault("gem");
        (await player.CheatAsync("gem", GemCap - gem)).Code.ShouldBe("OK");

        var refused = await player.IapAsync("google", "stage_pack", "valid:cap-1");

        refused.Code.ShouldBe("QUANTITY_LIMIT_EXCEEDED");
        refused.ReceiptId.ShouldBeEmpty("nothing committed: the client must not acknowledge");
        host.Store.Peek(new DocumentKey(EconomyOperations.ClaimCollection, "extref::iap_google::cap-1")).ShouldBeNull();
        (await player.WalletAsync()).Balances["gem"].ShouldBe(GemCap);
        (await IapStateAsync(player)).PurchaseCounts.ShouldNotContainKey("google:stage_pack");
        Payments(host, player).ShouldBeEmpty();
        var line = host.LogEntries.Where(e => e.Message.StartsWith("iap purchase refused by the self-granting resolver", StringComparison.Ordinal))
            .ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Warning);
        line.Message.ShouldContain("google:stage_pack");
        line.Message.ShouldContain("QUANTITY_LIMIT_EXCEEDED");
        Interlocked.Read(ref counted).ShouldBe(1);

        (await player.BuyAsync("sword", 6)).Code.ShouldBe("OK", $"six swords at {SwordPriceInGem} gem make room for 300 gem");
        var granted = await player.IapAsync("google", "stage_pack", "valid:cap-1");

        granted.Code.ShouldBe("OK", "the claim stayed free: the store's next delivery of the purchase is granted");
        Granted(granted).ShouldBe([("gem", 300L)]);
        Payments(host, player).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task The_iap_json_products_answer_as_in_023_on_this_host(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();
        await ReachStageAsync(player, 3);

        var gems = await player.IapAsync("google", "gems_100", "valid:js-1");
        gems.Code.ShouldBe("OK");
        Granted(gems).ShouldBe([("gem", 100L)], "iap.json grants do not depend on the stage");

        var swords = (await player.InventoryAsync()).Items.GetValueOrDefault("sword");
        (await player.CheatAsync("sword", SwordCap - swords)).Code.ShouldBe("OK");
        var parked = await player.IapAsync("google", "starter_pack", "valid:js-2");
        parked.Code.ShouldBe("PURCHASE_PARKED");
        var result = IapWire.IapPurchaseResult.Parser.ParseFrom(parked.Result);
        result.Granted.ShouldBeEmpty();
        result.Parked.Select(g => (g.Resource, g.Quantity)).ShouldBe([("gold", 500L), ("sword", 1L)]);
        Payments(host, player).Count.ShouldBe(2);
    }

    private static Task<TestHost> StartAsync(TestStoreKind store) => GameHttp.StartSampleHostAsync(storeKind: store);

    /// <summary>Wins the battles of stage 1 up to <paramref name="stage"/> - 1 (each win unlocks the next stage).</summary>
    private static async Task ReachStageAsync(GamePlayer player, int stage)
    {
        for (var current = 1; current < stage; current++)
        {
            var battleId = Wire.StartBattleResult.Parser.ParseFrom((await player.StartBattleAsync(current)).Result).BattleId;
            (await player.EndBattleAsync(battleId, won: true)).Code.ShouldBe("OK");
        }

        (await player.ProgressionAsync()).Stage.ShouldBe(stage);
    }

    private static (string Resource, long Quantity)[] Granted(CommandResponse response) =>
        [.. IapWire.IapPurchaseResult.Parser.ParseFrom(response.Result).Granted.Select(g => (g.Resource, g.Quantity))];

    private static async Task<IapWire.IapState> IapStateAsync(GamePlayer player) =>
        IapWire.IapState.Parser.ParseFrom((await player.SnapshotAsync()).Sections.Single(s => s.Id == IapAggregates.Iap).Payload);

    private static List<System.Text.Json.Nodes.JsonObject> Payments(TestHost host, GamePlayer player) =>
        [.. host.Analytics.OfEvent(IapAnalytics.Payment.Name).Where(d => d["userID"]?.GetValue<string>() == player.PlayerId)];

    private static List<System.Text.Json.Nodes.JsonObject> IapLedger(TestHost host, GamePlayer player) =>
        [.. host.Ledger(player.PlayerId).Where(d => d["sourceType"]!.GetValue<string>() == IapPurchaseHandler.LedgerSourceType)];
}
