using System.Text.Json.Nodes;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Shouldly;
using Economy = GameServer.Modules.Economy.Protocol.V1;

namespace SampleGame.Tests;

/// <summary>
/// r3 close verify m1: a store holding <c>v0.8.0</c> economy documents (<c>schemaVersion</c> 1, the shape pinned by
/// <see cref="EconomyStatePinTests"/>) next to a 027 server (version 2). The first command that touches them stores both at version 2 —
/// the changed one and the unchanged one written back (FR-040) — keeping every balance and item, the hidden ones included (a key of a
/// resource hidden since it was granted sits in the visible member of a version 1 document; the next write of that aggregate moves it).
/// The receipt lists the write-back and the command's <c>updates</c> carry its section. <c>cheat.grant</c> touches both aggregates, so
/// the parked <c>iap.purchase</c> runs on a second player whose wallet is still at version 1: it leaves the wallet unchanged and still
/// writes it back.
/// </summary>
public sealed class EconomyMixedStoreTests
{
    private const string HiddenCurrency = "stat";
    private const string HiddenItem = "relic";
    private const long GemCap = 1_000_000;
    private const long SeededRev = 4;
    private const string ReceiptRoute = "/api/v1/player/receipts/";

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task Version_1_economy_documents_are_written_back_at_version_2_keeping_hidden_balances_and_the_receipts_list_the_write_backs(
        TestStoreKind store)
    {
        using var config = new SeededConfig();
        config.With(ResourceCatalog.ConfigFile, WithHiddenResources(config));
        await using var host = await SampleTestHost.StartAsync(modules: GameHttp.FullGame, settings: config.Apply, storeKind: store);

        var (granter, _) = await host.NewPlayerAsync();
        Seed(host, granter.PlayerId, Values(("gold", 5), ("gem", 2), (HiddenCurrency, 7)), Values(("potion", 3), (HiddenItem, 2)));

        var visible = await granter.CheatAsync("gold", 10);

        visible.Code.ShouldBe("OK");
        Revs(await ReceiptAsync(granter, visible.ReceiptId)).ShouldBe(
            [(EconomyAggregates.Wallet, SeededRev + 1), (EconomyAggregates.Inventory, SeededRev + 1)],
            "the unchanged inventory is written back in the same transaction");
        Section<Economy.WalletState>(visible, EconomyAggregates.Wallet).Balances.ShouldBe(Values(("gem", 2), ("gold", 15)), ignoreOrder: true);
        Section<Economy.InventoryState>(visible, EconomyAggregates.Inventory).Items.ShouldBe(Values(("potion", 3)), ignoreOrder: true);
        ShouldBeStored(host, EconomyAggregates.Wallet, granter.PlayerId, Values(("gem", 2), ("gold", 15)), Values((HiddenCurrency, 7)), "the write moved the hidden key");
        ShouldBeStored(host, EconomyAggregates.Inventory, granter.PlayerId, Values(("potion", 3), (HiddenItem, 2)), null, "a write-back stores the state as read");

        var hidden = await granter.CheatAsync(HiddenItem, 1);

        hidden.Code.ShouldBe("OK");
        Economy.CheatGrantResult.Parser.ParseFrom(hidden.Result).BalanceAfter.ShouldBe(3);
        Revs(await ReceiptAsync(granter, hidden.ReceiptId)).ShouldBe(
            [(EconomyAggregates.Inventory, SeededRev + 2)], "the wallet is at version 2 now: nothing to write back");
        Section<Economy.InventoryState>(hidden, EconomyAggregates.Inventory).Items.ShouldBe(Values(("potion", 3)), ignoreOrder: true);
        ShouldBeStored(host, EconomyAggregates.Inventory, granter.PlayerId, Values(("potion", 3)), Values((HiddenItem, 3)), "the write moved the hidden key");
        ShouldBeStored(host, EconomyAggregates.Wallet, granter.PlayerId, Values(("gem", 2), ("gold", 15)), Values((HiddenCurrency, 7)), "not written again");

        var (buyer, _) = await host.NewPlayerAsync();
        Seed(host, buyer.PlayerId, Values(("gold", 5), ("gem", GemCap), (HiddenCurrency, 7)), Values((HiddenItem, 2)));

        var parked = await buyer.IapAsync("google", "gems_100", "valid:mixed-1");

        parked.Code.ShouldBe("PURCHASE_PARKED");
        Revs(await ReceiptAsync(buyer, parked.ReceiptId)).ShouldBe(
            [(EconomyAggregates.Wallet, SeededRev + 1), (EconomyAggregates.Inventory, SeededRev + 1), (IapAggregates.Iap, 1)],
            "the parked purchase changes only iap; the wallet and inventory it touched are written back");
        parked.Updates.Select(u => u.Id).ShouldContain(EconomyAggregates.Wallet);
        Section<Economy.WalletState>(parked, EconomyAggregates.Wallet).Balances.ShouldBe(Values(("gold", 5), ("gem", GemCap)), ignoreOrder: true);
        ShouldBeStored(
            host, EconomyAggregates.Wallet, buyer.PlayerId, Values(("gold", 5), ("gem", GemCap), (HiddenCurrency, 7)), null, "unchanged, only its version moved");
        ShouldBeStored(host, EconomyAggregates.Inventory, buyer.PlayerId, Values((HiddenItem, 2)), null, "unchanged, only its version moved");
    }

    private static string WithHiddenResources(SeededConfig config)
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(config.BasePath, ResourceCatalog.ConfigFile)))!;
        var resources = json["resources"]!.AsArray();
        resources.Add(new JsonObject
        {
            ["id"] = HiddenCurrency, ["kind"] = "currency", ["maxQuantity"] = 1_000_000_000_000_000, ["displayName"] = "Stat", ["clientVisible"] = false,
        });
        resources.Add(new JsonObject { ["id"] = HiddenItem, ["kind"] = "item", ["maxQuantity"] = 99, ["displayName"] = "Relic", ["clientVisible"] = false });
        return json.ToJsonString();
    }

    /// <summary>The <c>v0.8.0</c> documents: version 1, every key in the visible member (no hidden member existed).</summary>
    private static void Seed(TestHost host, string playerId, Dictionary<string, long> balances, Dictionary<string, long> items)
    {
        host.Store.Seed(Key(EconomyAggregates.Wallet, playerId), Document(new JsonObject { ["balances"] = Json(balances) }));
        host.Store.Seed(Key(EconomyAggregates.Inventory, playerId), Document(new JsonObject { ["items"] = Json(items) }));
    }

    private static JsonObject Document(JsonObject state) => new()
    {
        ["schemaVersion"] = 1,
        ["rev"] = SeededRev,
        ["updatedAtUtc"] = "2026-12-01T00:00:00.000Z",
        ["state"] = state,
    };

    /// <summary>The economy document is stored at version 2 with these visible and hidden members (null: no hidden member).</summary>
    private static void ShouldBeStored(
        TestHost host, string aggregateId, string playerId, Dictionary<string, long> visible, Dictionary<string, long>? hidden, string because)
    {
        var document = host.Store.Peek(Key(aggregateId, playerId)).ShouldNotBeNull();
        var state = document["state"]!.AsObject();
        var (visibleName, hiddenName) = aggregateId == EconomyAggregates.Wallet ? ("balances", "hiddenBalances") : ("items", "hiddenItems");
        document["schemaVersion"]!.GetValue<int>().ShouldBe(EconomyAggregates.SchemaVersion, $"{aggregateId}: {because}");
        Read(state[visibleName]).ShouldBe(visible, ignoreOrder: true, $"{aggregateId}.{visibleName}: {because}");
        if (hidden is null)
        {
            state[hiddenName].ShouldBeNull($"{aggregateId}.{hiddenName}: {because}");
        }
        else
        {
            Read(state[hiddenName]).ShouldBe(hidden, ignoreOrder: true, $"{aggregateId}.{hiddenName}: {because}");
        }
    }

    private static async Task<ReceiptView> ReceiptAsync(GamePlayer player, string receiptId)
    {
        receiptId.ShouldNotBeEmpty();
        var response = await player.Client.GetAsync(ReceiptRoute + receiptId);
        response.EnsureSuccessStatusCode();
        return ReceiptView.Parser.ParseFrom(await response.Content.ReadAsByteArrayAsync());
    }

    private static (string Id, long Rev)[] Revs(ReceiptView receipt) => [.. receipt.Aggregates.Select(a => (a.AggregateId, a.NewRev))];

    private static T Section<T>(CommandResponse response, string aggregateId)
        where T : Google.Protobuf.IMessage<T>, new() =>
        new Google.Protobuf.MessageParser<T>(() => new T()).ParseFrom(response.Updates.Single(u => u.Id == aggregateId).Payload);

    private static DocumentKey Key(string aggregateId, string playerId) => new("pa_" + aggregateId, playerId);

    private static JsonObject Json(Dictionary<string, long> values)
    {
        var json = new JsonObject();
        foreach (var (key, value) in values)
        {
            json[key] = value;
        }

        return json;
    }

    private static Dictionary<string, long> Read(JsonNode? node) =>
        node is null ? [] : node.AsObject().ToDictionary(p => p.Key, p => p.Value!.GetValue<long>(), StringComparer.Ordinal);

    private static Dictionary<string, long> Values(params (string Key, long Value)[] entries) =>
        entries.ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
}
