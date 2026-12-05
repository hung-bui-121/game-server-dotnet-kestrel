using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// 027 review r1 M2: what the client state filters of <c>wallet</c>, <c>inventory</c> and <c>iap</c> leave of a state — never a resource
/// the catalog marks hidden, whatever member holds it (a <c>clientVisible</c> flip leaves the key in the visible member until the next
/// economy write); the same instance when there is nothing to drop, so the payload of an account without hidden resources is unchanged.
/// </summary>
public sealed class EconomyClientViewTests
{
    private static readonly ResourceCatalog Catalog = new(
    [
        new ResourceDefinition("gold", ResourceKind.Currency, 1_000, "Gold"),
        new ResourceDefinition("stat", ResourceKind.Currency, long.MaxValue, "Stat") { ClientVisible = false },
        new ResourceDefinition("potion", ResourceKind.Item, 99, "Potion"),
        new ResourceDefinition("key", ResourceKind.Item, 10, "Key") { ClientVisible = false },
    ]);

    [Fact]
    public void A_wallet_without_hidden_resources_is_the_same_instance()
    {
        var wallet = new WalletState { Balances = Values(("gold", 5), ("unknown", 2)) };

        EconomyClientViews.Wallet(wallet, Catalog).ShouldBeSameAs(wallet, "a key missing from the catalog stays visible");
    }

    [Fact]
    public void A_hidden_key_left_in_balances_by_a_flip_is_dropped_and_the_hidden_member_goes()
    {
        var wallet = new WalletState { Balances = Values(("gold", 5), ("stat", 7)), HiddenBalances = Values(("stat", 1)) };

        var view = EconomyClientViews.Wallet(wallet, Catalog);

        view.Balances.ShouldBe(Values(("gold", 5)));
        view.HiddenBalances.ShouldBeNull();
        wallet.Balances.Count.ShouldBe(2, "the stored state is not changed");
    }

    [Fact]
    public void A_wallet_with_only_a_hidden_member_keeps_its_balances_dictionary()
    {
        var wallet = new WalletState { Balances = Values(("gold", 5)), HiddenBalances = Values(("stat", 7)) };

        var view = EconomyClientViews.Wallet(wallet, Catalog);

        view.Balances.ShouldBeSameAs(wallet.Balances);
        view.HiddenBalances.ShouldBeNull();
    }

    [Fact]
    public void An_inventory_drops_hidden_items_the_same_way()
    {
        var plain = new InventoryState { Items = Values(("potion", 3)) };
        var flipped = new InventoryState { Items = Values(("potion", 3), ("key", 1)), HiddenItems = Values(("key", 2)) };

        EconomyClientViews.Inventory(plain, Catalog).ShouldBeSameAs(plain);
        var view = EconomyClientViews.Inventory(flipped, Catalog);
        view.Items.ShouldBe(Values(("potion", 3)));
        view.HiddenItems.ShouldBeNull();
    }

    [Fact]
    public void Iap_grants_and_parked_entries_leave_out_hidden_resources()
    {
        IReadOnlyList<IapGrant> visible = [new IapGrant("gold", 5), new IapGrant("potion", 1)];
        var mixed = new ParkedPurchase(
            "p1", "google", "pack", "google:GPA.1", null, [new IapGrant("gold", 5), new IapGrant("stat", 9)], DateTimeOffset.UnixEpoch, ParkedPurchase.QuantityLimitReason);
        var plain = mixed with { Id = "p2", Grants = visible };
        var state = new IapState { Parked = [mixed, plain] };

        IapClientViews.Grants(visible, Catalog).ShouldBeSameAs(visible);
        IapClientViews.Grants(mixed.Grants, Catalog).ShouldBe([new IapGrant("gold", 5)]);
        var view = IapClientViews.State(state, Catalog);
        view.Parked.Select(p => p.Grants.Count).ShouldBe([1, 2]);
        view.Parked[1].ShouldBeSameAs(plain);
        state.Parked[0].Grants.Count.ShouldBe(2, "the stored entry keeps every grant");
        var onlyVisible = new IapState { Parked = [plain] };
        IapClientViews.State(onlyVisible, Catalog).ShouldBeSameAs(onlyVisible);
    }

    private static Dictionary<string, long> Values(params (string Key, long Value)[] values) =>
        values.ToDictionary(v => v.Key, v => v.Value, StringComparer.Ordinal);
}
