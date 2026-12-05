using GameServer.Modules.Economy;
using GameServer.Tests.Shared;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 027 T032, T033 (FR-024, FR-030..FR-034, US3-4, US4-1, US4-2): a debit is never refused for maxQuantity; a retired resource
/// refuses every grant with <c>RESOURCE_RETIRED</c> and can still be debited.
/// </summary>
public sealed class EconomyRetiredTests
{
    private static readonly LedgerSource Source = new("test");

    private static readonly ResourceCatalog Catalog = new(
    [
        new ResourceDefinition("gem", ResourceKind.Currency, 10, "Gem"),
        new ResourceDefinition("old", ResourceKind.Item, 10, "Old") { Retired = true },
        new ResourceDefinition("ghost", ResourceKind.Currency, 10, "Ghost") { Retired = true, ClientVisible = false },
    ]);

    // ---- T032: debit above a lowered cap ----

    [Fact]
    public void A_balance_above_a_lowered_cap_can_be_debited_but_not_granted()
    {
        // The cap was 100 when the player reached 50; it is 10 now.
        var context = Context(wallet: ("gem", 50));

        EconomyOperations.Debit(context, Catalog, "gem", 5, Source).ShouldBeNull();
        EconomyOperations.Balance(context, Catalog, "gem").ShouldBe(45);
        EconomyOperations.Grant(context, Catalog, "gem", 1, Source).ShouldBe(EconomyErrors.QuantityLimitExceeded);
        EconomyOperations.Fits(context, Catalog, [("gem", 1)]).ShouldBeFalse();
    }

    [Fact]
    public void A_debit_below_zero_is_still_insufficient_funds()
    {
        var context = Context(wallet: ("gem", 3));

        EconomyOperations.Debit(context, Catalog, "gem", 5, Source).ShouldBe(EconomyErrors.InsufficientFunds);
        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull();
    }

    // ---- T033: retired ----

    [Fact]
    public void A_grant_of_a_retired_resource_is_refused_and_writes_nothing()
    {
        var context = Context(item: ("old", 4));

        EconomyOperations.Grant(context, Catalog, "old", 1, Source).ShouldBe(EconomyErrors.ResourceRetired);
        EconomyOperations.Grant(context, Catalog, "old", 0, Source).ShouldBe(EconomyErrors.InvalidQuantity, "INVALID_QUANTITY is checked first");
        context.Written<InventoryState>(EconomyAggregates.Inventory).ShouldBeNull();
        context.Outbox.ShouldBeEmpty();
    }

    [Fact]
    public void A_retired_resource_can_be_debited_and_its_key_goes_at_zero()
    {
        var context = Context(item: ("old", 4));

        EconomyOperations.Balance(context, Catalog, "old").ShouldBe(4);
        EconomyOperations.Debit(context, Catalog, "old", 4, Source).ShouldBeNull();

        context.Written<InventoryState>(EconomyAggregates.Inventory)!.Items.ShouldNotContainKey("old");
        EconomyPlacementTests.LedgerResources(context.Outbox).ShouldBe(["old"]);
    }

    [Fact]
    public void Fits_is_false_for_a_retired_grant()
    {
        EconomyOperations.Fits(Context(), Catalog, [("gem", 1), ("old", 1)]).ShouldBeFalse();
        EconomyOperations.Fits(Context(), Catalog, [("gem", 1)]).ShouldBeTrue();
    }

    [Fact]
    public void A_retired_hidden_resource_stays_hidden_after_a_debit()
    {
        var context = CommandContextDouble.Create(CheatGrantHandler.Operation, new EconomyModule(), new CheatModule())
            .Seed(EconomyAggregates.Wallet, new WalletState
            {
                Balances = new Dictionary<string, long>(StringComparer.Ordinal) { ["gem"] = 1 },
                HiddenBalances = new Dictionary<string, long>(StringComparer.Ordinal) { ["ghost"] = 5 },
            });

        EconomyOperations.Debit(context, Catalog, "ghost", 2, Source).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.HiddenBalances.ShouldBe(new Dictionary<string, long> { ["ghost"] = 3 });
        wallet.Balances.ShouldBe(new Dictionary<string, long> { ["gem"] = 1 });
    }

    [Fact]
    public void The_error_code_is_11006_resource_retired_in_the_economy_range()
    {
        EconomyErrors.ResourceRetired.Number.ShouldBe(11006);
        EconomyErrors.ResourceRetired.Name.ShouldBe("RESOURCE_RETIRED");
        EconomyErrors.ResourceRetired.HttpStatus.ShouldBe(200);
        EconomyErrors.ResourceRetired.Retryable.ShouldBeFalse();
        EconomyErrors.All.Codes.ShouldContain(EconomyErrors.ResourceRetired);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task Cheat_grant_of_a_retired_resource_answers_resource_retired(TestStoreKind store)
    {
        using var config = new SeededConfig().With(ResourceCatalog.ConfigFile, """
            {"resources": [
              {"id": "gold", "kind": "currency", "maxQuantity": 1000000000, "displayName": "Gold"},
              {"id": "gem", "kind": "currency", "maxQuantity": 1000000, "displayName": "Gem"},
              {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"},
              {"id": "sword", "kind": "item", "maxQuantity": 10, "displayName": "Sword"},
              {"id": "old_key", "kind": "item", "maxQuantity": 10, "displayName": "Old key", "retired": true}
            ]}
            """);
        await using var host = await SampleTestHost.StartAsync(modules: GameHttp.FullGame, settings: config.Apply, storeKind: store);
        var (player, _) = await host.NewPlayerAsync();

        var response = await player.CheatAsync("old_key", 1);

        response.Code.ShouldBe("RESOURCE_RETIRED");
        response.CodeNumber.ShouldBe(11006);
        response.ReceiptId.ShouldBeEmpty();
    }

    private static CommandContextDouble Context((string Resource, long Balance)? wallet = null, (string Resource, long Quantity)? item = null)
    {
        var balances = new Dictionary<string, long>(StringComparer.Ordinal);
        if (wallet is { } w)
        {
            balances[w.Resource] = w.Balance;
        }

        var items = new Dictionary<string, long>(StringComparer.Ordinal);
        if (item is { } i)
        {
            items[i.Resource] = i.Quantity;
        }

        return CommandContextDouble.Create(CheatGrantHandler.Operation, new EconomyModule(), new CheatModule())
            .Seed(EconomyAggregates.Wallet, new WalletState { Balances = balances })
            .Seed(EconomyAggregates.Inventory, new InventoryState { Items = items });
    }
}
