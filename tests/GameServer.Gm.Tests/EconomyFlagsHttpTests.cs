using GameServer.Modules.Economy;
using GameServer.Platform.Aggregates;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using BattleWire = SampleGame.Protocol.V1;
using WalletWire = GameServer.Modules.Economy.Protocol.V1.WalletState;

namespace GameServer.Gm.Tests;

/// <summary>
/// Slice 027 T051 (FR-050, FR-051, US2-1, US2-3, US3-2, US4-1, US4-2) over HTTP on the committed SampleHost config, in-memory and File:
/// a win counts gold into the hidden, unledgered <c>gold_earned</c> (not in the <c>wallet</c> section, in the GM view, no ledger record)
/// and grants trophies; a loss at 0 trophies changes nothing; the retired <c>old_key</c> is refused by <c>cheat.grant</c> and by a GM
/// <c>+1</c>, and a GM debit takes a held balance to 0. Here, not in SampleGame.Tests, because the GM client helpers live in this project.
/// </summary>
public sealed class EconomyFlagsHttpTests
{
    private const long StageOneGold = 50;
    private const long WinTrophies = 30;

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_win_counts_gold_earned_hidden_and_unledgered_and_grants_trophies(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var player = await host.NewPlayerAsync();

        var won = await player.EndBattleAsync(await StartBattleAsync(player), won: true);

        won.Code.ShouldBe("OK");
        var section = WalletWire.Parser.ParseFrom(won.Updates.Single(u => u.Id == EconomyAggregates.Wallet).Payload).Balances;
        section["gold"].ShouldBeGreaterThanOrEqualTo(StageOneGold);
        section["trophy"].ShouldBe(WinTrophies);
        section.ContainsKey("gold_earned").ShouldBeFalse();
        (await player.WalletAsync()).Balances.ContainsKey("gold_earned").ShouldBeFalse();

        var view = await (await host.GmClientAsync("support")).GetAsync($"/gm/v1/players/{player.PlayerId}").ShouldBeAsync(200);
        var wallet = view["aggregates"]!.AsArray().Single(a => a!["id"]!.GetValue<string>() == EconomyAggregates.Wallet)!["state"]!;
        wallet["hiddenBalances"]!["gold_earned"]!.GetValue<long>().ShouldBe(StageOneGold);

        BattleLedger(host, player).Select(l => l["resource"]!.GetValue<string>()).ShouldBe(["gold", "potion", "trophy"], ignoreOrder: true);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_loss_at_zero_trophies_changes_no_wallet(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var player = await host.NewPlayerAsync();
        var walletBefore = await player.WalletAsync();

        var lost = await player.EndBattleAsync(await StartBattleAsync(player), won: false);

        lost.Code.ShouldBe("OK");
        lost.Updates.Select(u => u.Id).ShouldNotContain(EconomyAggregates.Wallet);
        (await player.WalletAsync()).ShouldBe(walletBefore);
        BattleLedger(host, player).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task The_retired_key_is_never_granted_and_a_held_balance_is_debited_to_zero(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var player = await host.NewPlayerAsync();
        var gm = await host.GmClientAsync("econ");
        var adjust = EconomyModule.AdjustRoute.Replace("{playerId}", player.PlayerId, StringComparison.Ordinal);

        (await player.CheatAsync("old_key", 1)).Code.ShouldBe("RESOURCE_RETIRED");
        var granted = await gm.PostCommandAsync(adjust, new { resource = "old_key", delta = 1, reason = "test" }).ShouldBeAsync(200);
        granted["code"]!.GetValue<string>().ShouldBe("RESOURCE_RETIRED");

        // A key granted before it was retired (test seam: the aggregate writer).
        await host.Services.GetRequiredService<IPlayerAggregateWriter>().UpdateAsync<InventoryState>(
            player.PlayerId, EconomyAggregates.Inventory, s => s with { Items = new Dictionary<string, long>(s.Items) { ["old_key"] = 3 } }, CancellationToken.None);
        var debited = await gm.PostCommandAsync(adjust, new { resource = "old_key", delta = -3, reason = "retire vouchers" }).ShouldBeAsync(200);

        debited["code"]!.GetValue<string>().ShouldBe("OK");
        debited["result"]!["balanceAfter"]!.GetValue<long>().ShouldBe(0);
        (await player.InventoryAsync()).Items.ContainsKey("old_key").ShouldBeFalse();
    }

    private static Task<TestHost> StartAsync(TestStoreKind store) =>
        GmTestHost.StartAsync(settings: s => s[SeededConfig.ConfigPathKey] = StorageFootprint.SampleHostConfigPath(), storeKind: store);

    /// <summary>The player's ledger records of battles (the account's starting gold has one too).</summary>
    private static IEnumerable<System.Text.Json.Nodes.JsonObject> BattleLedger(TestHost host, GamePlayer player) =>
        host.Ledger(player.PlayerId).Where(l => l["sourceType"]!.GetValue<string>() == SampleGame.EndBattleHandler.LedgerSourceType);

    private static async Task<string> StartBattleAsync(GamePlayer player)
    {
        var started = await player.StartBattleAsync(1);
        started.Code.ShouldBe("OK");
        return BattleWire.StartBattleResult.Parser.ParseFrom(started.Result).BattleId;
    }
}
