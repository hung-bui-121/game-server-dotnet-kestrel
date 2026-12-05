using GameServer.Modules.Economy;
using GameServer.Platform.Outbox;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 027 T020, T021 (FR-010..FR-013, US2-1, US2-5): hidden resources are held in <see cref="WalletState.HiddenBalances"/> /
/// <see cref="InventoryState.HiddenItems"/>, read through <see cref="WalletState.BalanceOf"/> / <see cref="InventoryState.QuantityOf"/>,
/// and every economy write normalizes the aggregate (a flag flip moves the key at the next write, without a balance change or a ledger
/// record).
/// </summary>
public sealed class EconomyPlacementTests
{
    private static readonly LedgerSource Source = new("test");

    private static readonly ResourceCatalog Catalog = new(
    [
        new ResourceDefinition("gold", ResourceKind.Currency, 1_000, "Gold"),
        new ResourceDefinition("stat", ResourceKind.Currency, long.MaxValue, "Stat") { ClientVisible = false },
        new ResourceDefinition("potion", ResourceKind.Item, 99, "Potion"),
        new ResourceDefinition("key", ResourceKind.Item, 10, "Key") { ClientVisible = false },
    ]);

    // ---- T020: readers ----

    [Fact]
    public void Balance_of_adds_the_visible_and_the_hidden_member()
    {
        var wallet = new WalletState { Balances = Values(("gold", 5), ("both", 1)), HiddenBalances = Values(("stat", 7), ("both", 2)) };

        wallet.BalanceOf("gold").ShouldBe(5);
        wallet.BalanceOf("stat").ShouldBe(7);
        wallet.BalanceOf("both").ShouldBe(3);
        wallet.BalanceOf("none").ShouldBe(0);
        new WalletState().BalanceOf("gold").ShouldBe(0);
    }

    [Fact]
    public void Quantity_of_adds_the_visible_and_the_hidden_member()
    {
        var inventory = new InventoryState { Items = Values(("potion", 2), ("both", 1)), HiddenItems = Values(("key", 4), ("both", 5)) };

        inventory.QuantityOf("potion").ShouldBe(2);
        inventory.QuantityOf("key").ShouldBe(4);
        inventory.QuantityOf("both").ShouldBe(6);
        inventory.QuantityOf("none").ShouldBe(0);
    }

    [Fact]
    public void A_sum_past_long_max_value_throws_overflow()
    {
        Should.Throw<OverflowException>(() => new WalletState { Balances = Values(("x", long.MaxValue)), HiddenBalances = Values(("x", 1)) }.BalanceOf("x"));
        Should.Throw<OverflowException>(() => new InventoryState { Items = Values(("x", long.MaxValue)), HiddenItems = Values(("x", 1)) }.QuantityOf("x"));
    }

    // ---- T021: placement ----

    [Fact]
    public void A_hidden_currency_lands_in_hidden_balances_and_a_visible_one_in_balances()
    {
        var context = Context();

        EconomyOperations.Grant(context, Catalog, "stat", 9, Source).ShouldBeNull();
        EconomyOperations.Grant(context, Catalog, "gold", 4, Source).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances.ShouldBe(Values(("gold", 4)));
        wallet.HiddenBalances.ShouldBe(Values(("stat", 9)));
        EconomyOperations.Balance(context, Catalog, "stat").ShouldBe(9);
    }

    [Fact]
    public void A_hidden_item_lands_in_hidden_items()
    {
        var context = Context();

        EconomyOperations.Grant(context, Catalog, "key", 2, Source).ShouldBeNull();

        var inventory = context.Written<InventoryState>(EconomyAggregates.Inventory)!;
        inventory.Items.ShouldBeEmpty();
        inventory.HiddenItems.ShouldBe(Values(("key", 2)));
        EconomyOperations.Balance(context, Catalog, "key").ShouldBe(2);
    }

    [Fact]
    public void Zero_removes_the_key_and_an_empty_hidden_member_becomes_null()
    {
        var context = Context(wallet: new WalletState { HiddenBalances = Values(("stat", 3)) });

        EconomyOperations.Debit(context, Catalog, "stat", 3, Source).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.HiddenBalances.ShouldBeNull();
        wallet.Balances.ShouldBeEmpty();
    }

    [Fact]
    public void A_visible_key_of_a_now_hidden_resource_moves_at_the_next_write_of_another_resource()
    {
        // "stat" was visible when the player earned it; the catalog now hides it.
        var context = Context(wallet: new WalletState { Balances = Values(("gold", 10), ("stat", 40)) });

        EconomyOperations.Grant(context, Catalog, "gold", 1, Source).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances.ShouldBe(Values(("gold", 11)));
        wallet.HiddenBalances.ShouldBe(Values(("stat", 40)));
        LedgerResources(context.Outbox).ShouldBe(["gold"], "the move writes no ledger record");
    }

    [Fact]
    public void A_hidden_key_of_a_now_visible_resource_moves_back()
    {
        var context = Context(inventory: new InventoryState { HiddenItems = Values(("potion", 5)) });

        EconomyOperations.Grant(context, Catalog, "key", 1, Source).ShouldBeNull();

        var inventory = context.Written<InventoryState>(EconomyAggregates.Inventory)!;
        inventory.Items.ShouldBe(Values(("potion", 5)));
        inventory.HiddenItems.ShouldBe(Values(("key", 1)));
        LedgerResources(context.Outbox).ShouldBe(["key"]);
    }

    [Fact]
    public void A_key_missing_from_the_catalog_is_never_moved()
    {
        var context = Context(wallet: new WalletState { Balances = Values(("voucher", 2)), HiddenBalances = Values(("ghost", 3)) });

        EconomyOperations.Grant(context, Catalog, "gold", 1, Source).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances.ShouldBe(Values(("voucher", 2), ("gold", 1)));
        wallet.HiddenBalances.ShouldBe(Values(("ghost", 3)));
    }

    [Fact]
    public void A_key_in_both_members_is_merged_into_the_one_its_flag_names()
    {
        var context = Context(wallet: new WalletState { Balances = Values(("stat", 2), ("gold", 1)), HiddenBalances = Values(("stat", 3), ("gold", 4)) });

        EconomyOperations.Balance(context, Catalog, "gold").ShouldBe(5);
        EconomyOperations.Grant(context, Catalog, "gold", 1, Source).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances.ShouldBe(Values(("gold", 6)));
        wallet.HiddenBalances.ShouldBe(Values(("stat", 5)));
    }

    [Fact]
    public void A_merge_past_long_max_value_throws_naming_the_resource()
    {
        var context = Context(wallet: new WalletState { Balances = Values(("stat", long.MaxValue)), HiddenBalances = Values(("stat", 1)) });

        Should.Throw<InvalidOperationException>(() => EconomyOperations.Grant(context, Catalog, "gold", 1, Source)).Message.ShouldContain("'stat'");
        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull();
    }

    [Fact]
    public void A_state_needing_no_move_keeps_the_other_member_and_writes_equal_values()
    {
        var context = Context(wallet: new WalletState { Balances = Values(("gold", 1)), HiddenBalances = Values(("stat", 3)) });

        EconomyOperations.Grant(context, Catalog, "gold", 2, Source).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances.ShouldBe(Values(("gold", 3)));
        wallet.HiddenBalances.ShouldBe(Values(("stat", 3)));
    }

    [Fact]
    public void A_visible_write_without_hidden_resources_leaves_the_hidden_member_null()
    {
        var context = Context(wallet: new WalletState { Balances = Values(("gold", 1)) });

        EconomyOperations.Debit(context, Catalog, "gold", 1, Source).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances.ShouldBeEmpty();
        wallet.HiddenBalances.ShouldBeNull();
    }

    private static CommandContextDouble Context(WalletState? wallet = null, InventoryState? inventory = null) =>
        CommandContextDouble.Create(CheatGrantHandler.Operation, new EconomyModule(), new CheatModule())
            .Seed(EconomyAggregates.Wallet, wallet ?? new WalletState())
            .Seed(EconomyAggregates.Inventory, inventory ?? new InventoryState());

    private static Dictionary<string, long> Values(params (string Key, long Value)[] entries)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            values[key] = value;
        }

        return values;
    }

    internal static IEnumerable<string> LedgerResources(IReadOnlyList<OutboxEntry> outbox) =>
        outbox.Where(e => e.Payload!["event"]!.GetValue<string>() == "ledger").Select(e => e.Payload!["fields"]!["resource"]!.GetValue<string>());
}
