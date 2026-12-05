using GameServer.Config;
using GameServer.Modules.Economy;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 027 T050 (FR-030, FR-040, US2-1, US3-1, US3-2, US4): <c>battle.end</c> on the kit's command-context double. A win counts each gold
/// reward into the hidden, unledgered <c>gold_earned</c> and grants trophies clamped at the cap; a loss takes trophies down to 0 and, at 0,
/// writes no wallet. Only gold, potion and trophy have ledger records.
/// </summary>
public sealed class EndBattleEconomyFlagsTests
{
    private const string BattleId = "b_1";

    private const string Resources = """
        {"resources": [
          {"id": "gold", "kind": "currency", "maxQuantity": 1000000000, "displayName": "Gold"},
          {"id": "gold_earned", "kind": "currency", "maxQuantity": 1000000000000000, "displayName": "Gold earned", "clientVisible": false, "ledger": false},
          {"id": "trophy", "kind": "currency", "maxQuantity": 100, "displayName": "Trophy"},
          {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"}
        ]}
        """;

    private const string Battle = """
        {"maxStage": 1, "trophies": {"win": 30, "loss": 5}, "stages": [
          {"stage": 1, "xp": 10, "rewards": [{"resource": "gold", "quantity": 50}], "drops": [{"resource": "potion", "quantity": 1}]}
        ]}
        """;

    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task A_win_counts_gold_into_the_hidden_counter_and_grants_trophies_with_ledger_only_for_ledgered_resources()
    {
        var (handler, context) = Arrange(new WalletState { Balances = Values(("gold", 10)) });

        var outcome = await handler.HandleAsync(new EndBattleCommand(BattleId, Won: true), context);

        outcome.IsOk.ShouldBeTrue();
        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances.ShouldBe(Values(("gold", 60), ("trophy", 30)), ignoreOrder: true);
        wallet.HiddenBalances.ShouldBe(Values(("gold_earned", 50)));
        EconomyPlacementTests.LedgerResources(context.Outbox).ShouldBe(["gold", "potion", "trophy"], ignoreOrder: true);
    }

    [Fact]
    public async Task A_win_near_the_trophy_cap_grants_up_to_the_cap()
    {
        var (handler, context) = Arrange(new WalletState { Balances = Values(("trophy", 90)) });

        (await handler.HandleAsync(new EndBattleCommand(BattleId, Won: true), context)).IsOk.ShouldBeTrue();

        context.Written<WalletState>(EconomyAggregates.Wallet)!.Balances["trophy"].ShouldBe(100);
        TrophyDeltas(context).ShouldBe([10L]);
    }

    [Fact]
    public async Task A_loss_takes_what_is_there_with_one_ledger_record()
    {
        var (handler, context) = Arrange(new WalletState { Balances = Values(("gold", 10), ("trophy", 3)) });

        (await handler.HandleAsync(new EndBattleCommand(BattleId, Won: false), context)).IsOk.ShouldBeTrue();

        context.Written<WalletState>(EconomyAggregates.Wallet)!.Balances.ShouldBe(Values(("gold", 10)));
        TrophyDeltas(context).ShouldBe([-3L]);
    }

    [Fact]
    public async Task A_loss_at_zero_trophies_writes_no_wallet_and_no_ledger()
    {
        var (handler, context) = Arrange(new WalletState { Balances = Values(("gold", 10)) });

        (await handler.HandleAsync(new EndBattleCommand(BattleId, Won: false), context)).IsOk.ShouldBeTrue();

        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull();
        EconomyPlacementTests.LedgerResources(context.Outbox).ShouldBeEmpty();
        context.Written<BattleState>(SampleGameAggregates.Battle)!.Stats.Lost.ShouldBe(1);
    }

    private static (EndBattleHandler Handler, CommandContextDouble Context) Arrange(WalletState wallet)
    {
        var config = TestGameConfig.FromJson(new Dictionary<string, string>
        {
            [ResourceCatalog.ConfigFile] = Resources,
            [BattleCatalog.ConfigFile] = Battle,
            [ShopCatalog.ConfigFile] = """{"items": {}}""",
        });
        var handler = new EndBattleHandler(BattleCatalog.Load(config), ResourceCatalog.Load(config), new EligibilityOnlyResultPolicy());
        var active = new ActiveBattle
        {
            BattleId = BattleId,
            Stage = 1,
            StartedAtUtc = Now,
            ExpiresAtUtc = Now.AddHours(1),
            Seed = 1,
            ConfigVersion = "test",
            Xp = 10,
            Rewards = [new RewardLine("gold", 50)],
            Drops = [new RewardLine("potion", 1)],
        };
        var context = CommandContextDouble.Create(EndBattleHandler.Operation, new EconomyModule(), new SampleGameModule())
            .AsPlayer("p_1")
            .At(Now)
            .WithConfig(config)
            .Seed(SampleGameAggregates.Battle, new BattleState { ActiveBattle = active })
            .Seed(EconomyAggregates.Wallet, wallet)
            .Seed(EconomyAggregates.Inventory, new InventoryState());
        return (handler, context);
    }

    private static IEnumerable<long> TrophyDeltas(CommandContextDouble context) =>
        context.Outbox
            .Where(e => e.Payload!["event"]!.GetValue<string>() == "ledger" && e.Payload!["fields"]!["resource"]!.GetValue<string>() == "trophy")
            .Select(e => e.Payload!["fields"]!["delta"]!.GetValue<long>());

    private static Dictionary<string, long> Values(params (string Key, long Value)[] entries)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            values[key] = value;
        }

        return values;
    }
}
