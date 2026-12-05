using GameServer.Modules.Economy;
using GameServer.TestKit;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 027 T030 (FR-020, US1-1): a resource with <c>"ledger": false</c> gets no <c>ledger</c> analytics event from any economy write;
/// the ledgered resource beside it still gets its record.
/// </summary>
public sealed class EconomyLedgerFlagTests
{
    private static readonly LedgerSource Source = new("test");

    private static readonly ResourceCatalog Catalog = new(
    [
        new ResourceDefinition("gold", ResourceKind.Currency, 1_000, "Gold"),
        new ResourceDefinition("gold_earned", ResourceKind.Currency, 1_000_000_000_000_000, "Gold earned") { Ledger = false },
        new ResourceDefinition("medal", ResourceKind.Item, 10, "Medal") { Ledger = false, ClientVisible = false },
    ]);

    [Fact]
    public void A_grant_and_a_debit_of_an_unledgered_resource_write_no_ledger_record()
    {
        var context = Context();

        EconomyOperations.Grant(context, Catalog, "gold", 50, Source).ShouldBeNull();
        EconomyOperations.Grant(context, Catalog, "gold_earned", 50, Source).ShouldBeNull();
        EconomyOperations.Debit(context, Catalog, "gold_earned", 20, Source).ShouldBeNull();
        EconomyOperations.Grant(context, Catalog, "medal", 2, Source).ShouldBeNull();

        EconomyPlacementTests.LedgerResources(context.Outbox).ShouldBe(["gold"]);
        EconomyOperations.Balance(context, Catalog, "gold_earned").ShouldBe(30);
        context.Written<InventoryState>(EconomyAggregates.Inventory)!.HiddenItems.ShouldBe(new Dictionary<string, long> { ["medal"] = 2 });
    }

    [Fact]
    public void A_clamped_grant_of_an_unledgered_resource_writes_no_ledger_record()
    {
        var context = Context();

        EconomyOperations.GrantUpTo(context, Catalog, "gold_earned", 500, Source).Applied.ShouldBe(500);
        EconomyOperations.DebitUpTo(context, Catalog, "gold_earned", 600, Source).Applied.ShouldBe(500);

        context.Outbox.ShouldBeEmpty();
    }

    [Fact]
    public async Task An_account_initializer_grant_of_an_unledgered_resource_writes_no_ledger_record()
    {
        var unledgeredGold = new ResourceCatalog([new ResourceDefinition("gold", ResourceKind.Currency, 1_000, "Gold") { Ledger = false }]);
        var context = CommandContextDouble.ForAccountInitializer(SampleAccountInitializer.Name, new EconomyModule(), new SampleGameModule())
            .WithConfig(TestGameConfig.FromJson(new Dictionary<string, string> { [SampleAccountInitializer.ConfigFile] = """{"startingGold": 25}""" }));

        (await new SampleAccountInitializer(unledgeredGold).InitializeAsync(context)).ShouldBeNull();

        context.Written<WalletState>(EconomyAggregates.Wallet)!.Balances.ShouldBe(new Dictionary<string, long> { ["gold"] = 25 });
        context.Outbox.ShouldBeEmpty();
    }

    private static CommandContextDouble Context() =>
        CommandContextDouble.Create(CheatGrantHandler.Operation, new EconomyModule(), new CheatModule())
            .Seed(EconomyAggregates.Wallet, new WalletState())
            .Seed(EconomyAggregates.Inventory, new InventoryState());
}
