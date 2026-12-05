using System.Globalization;
using GameServer.Modules.Economy;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 027 T031 (FR-021, US1-2, US3-1, US3-2): <see cref="EconomyOperations.GrantUpTo"/> stops at maxQuantity and
/// <see cref="EconomyOperations.DebitUpTo"/> at 0; nothing applied means nothing written and no ledger record.
/// </summary>
public sealed class EconomyClampTests
{
    private static readonly LedgerSource Source = new("battle", "b-1");

    private static readonly ResourceCatalog Catalog = new(
    [
        new ResourceDefinition("counter", ResourceKind.Currency, 1_000, "Counter"),
        new ResourceDefinition("trophy", ResourceKind.Currency, 1_000_000, "Trophy"),
        new ResourceDefinition("big", ResourceKind.Currency, long.MaxValue, "Big"),
        new ResourceDefinition("stat", ResourceKind.Currency, 100, "Stat") { ClientVisible = false },
        new ResourceDefinition("old", ResourceKind.Item, 10, "Old") { Retired = true },
    ]);

    [Fact]
    public void Grant_up_to_applies_what_fits_below_the_cap()
    {
        var context = Context(("counter", 990));

        var change = EconomyOperations.GrantUpTo(context, Catalog, "counter", 500, Source);

        change.ShouldBe(new EconomyChange(null, 10, 1_000));
        change.IsOk.ShouldBeTrue();
        EconomyOperations.Balance(context, Catalog, "counter").ShouldBe(1_000);
        Ledger(context).ShouldBe([("counter", 10L, 1_000L)]);
    }

    [Fact]
    public void Grant_up_to_applies_everything_when_it_fits()
    {
        var context = Context();

        EconomyOperations.GrantUpTo(context, Catalog, "counter", 500, Source).ShouldBe(new EconomyChange(null, 500, 500));
        Ledger(context).ShouldBe([("counter", 500L, 500L)]);
    }

    [Fact]
    public void Grant_up_to_at_the_cap_applies_nothing_and_writes_nothing()
    {
        var context = Context(("counter", 1_000));

        EconomyOperations.GrantUpTo(context, Catalog, "counter", 5, Source).ShouldBe(new EconomyChange(null, 0, 1_000));

        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull();
        context.Outbox.ShouldBeEmpty();
    }

    [Fact]
    public void Grant_up_to_above_a_lowered_cap_applies_nothing()
    {
        var context = Context(("counter", 5_000));

        EconomyOperations.GrantUpTo(context, Catalog, "counter", 5, Source).ShouldBe(new EconomyChange(null, 0, 5_000));
        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull();
    }

    [Fact]
    public void Grant_up_to_with_long_max_value_is_clamped_without_overflow()
    {
        var context = Context(("big", long.MaxValue - 3), ("counter", 1));

        EconomyOperations.GrantUpTo(context, Catalog, "big", long.MaxValue, Source).ShouldBe(new EconomyChange(null, 3, long.MaxValue));
        EconomyOperations.GrantUpTo(context, Catalog, "counter", long.MaxValue, Source).ShouldBe(new EconomyChange(null, 999, 1_000));
    }

    [Fact]
    public void Debit_up_to_takes_what_is_there()
    {
        var context = Context(("trophy", 3));

        EconomyOperations.DebitUpTo(context, Catalog, "trophy", 5, Source).ShouldBe(new EconomyChange(null, 3, 0));

        context.Written<WalletState>(EconomyAggregates.Wallet)!.Balances.ShouldNotContainKey("trophy");
        Ledger(context).ShouldBe([("trophy", -3L, 0L)]);
    }

    [Fact]
    public void Debit_up_to_at_zero_applies_nothing_and_writes_nothing()
    {
        var context = Context();

        EconomyOperations.DebitUpTo(context, Catalog, "trophy", 5, Source).ShouldBe(new EconomyChange(null, 0, 0));

        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull();
        context.Outbox.ShouldBeEmpty();
    }

    [Fact]
    public void Debit_up_to_with_long_max_value_takes_the_balance()
    {
        var context = Context(("big", long.MaxValue));

        EconomyOperations.DebitUpTo(context, Catalog, "big", long.MaxValue, Source).ShouldBe(new EconomyChange(null, long.MaxValue, 0));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(long.MinValue)]
    public void A_quantity_of_zero_or_less_is_invalid(long quantity)
    {
        var context = Context(("counter", 7));

        EconomyOperations.GrantUpTo(context, Catalog, "counter", quantity, Source).ShouldBe(new EconomyChange(EconomyErrors.InvalidQuantity, 0, 7));
        EconomyOperations.DebitUpTo(context, Catalog, "counter", quantity, Source).ShouldBe(new EconomyChange(EconomyErrors.InvalidQuantity, 0, 7));
        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull();
    }

    [Fact]
    public void An_unknown_resource_is_unknown_item()
    {
        var context = Context();

        EconomyOperations.GrantUpTo(context, Catalog, "missing", 1, Source).Error.ShouldBe(EconomyErrors.UnknownItem);
        EconomyOperations.DebitUpTo(context, Catalog, "missing", 1, Source).Error.ShouldBe(EconomyErrors.UnknownItem);
        context.Outbox.ShouldBeEmpty();
    }

    [Fact]
    public void Grant_up_to_of_a_retired_resource_is_refused_and_debit_up_to_works()
    {
        var context = WithItem(("old", 4));

        var grant = EconomyOperations.GrantUpTo(context, Catalog, "old", 1, Source);
        grant.ShouldBe(new EconomyChange(EconomyErrors.ResourceRetired, 0, 4));
        grant.IsOk.ShouldBeFalse();
        EconomyOperations.DebitUpTo(context, Catalog, "old", 9, Source).ShouldBe(new EconomyChange(null, 4, 0));
        context.Written<InventoryState>(EconomyAggregates.Inventory)!.Items.ShouldBeEmpty();
    }

    [Fact]
    public void A_clamped_grant_of_a_hidden_resource_is_placed_in_the_hidden_member()
    {
        var context = Context();

        EconomyOperations.GrantUpTo(context, Catalog, "stat", 500, Source).ShouldBe(new EconomyChange(null, 100, 100));

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances.ShouldBeEmpty();
        wallet.HiddenBalances.ShouldBe(new Dictionary<string, long> { ["stat"] = 100 });
    }

    /// <summary>
    /// 027 review r1 m3: a negative stored balance (only after a hand edit) would make <c>DebitUpTo</c> credit and <c>GrantUpTo</c>'s room
    /// wrap; both throw (the runner answers INTERNAL, nothing commits) and write nothing.
    /// </summary>
    [Theory]
    [InlineData(-3L)]
    [InlineData(long.MinValue)]
    public void A_negative_stored_balance_fails_both_clamped_operations_with_nothing_written(long stored)
    {
        var context = Context(("counter", stored));
        var expected = $"negative stored balance of 'counter' ({stored.ToString(CultureInfo.InvariantCulture)}); nothing is written.";

        Should.Throw<InvalidOperationException>(() => EconomyOperations.DebitUpTo(context, Catalog, "counter", 5, Source)).Message
            .ShouldStartWith(expected);
        Should.Throw<InvalidOperationException>(() => EconomyOperations.GrantUpTo(context, Catalog, "counter", 5, Source)).Message
            .ShouldStartWith(expected);
        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull();
        context.Outbox.ShouldBeEmpty();
    }

    private static CommandContextDouble Context(params (string Resource, long Balance)[] wallet) => WithItem(null, wallet);

    private static CommandContextDouble WithItem((string Resource, long Quantity)? inventory, params (string Resource, long Balance)[] wallet)
    {
        var balances = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (resource, balance) in wallet)
        {
            balances[resource] = balance;
        }

        var items = new Dictionary<string, long>(StringComparer.Ordinal);
        if (inventory is { } item)
        {
            items[item.Resource] = item.Quantity;
        }

        return CommandContextDouble.Create(CheatGrantHandler.Operation, new EconomyModule(), new CheatModule())
            .Seed(EconomyAggregates.Wallet, new WalletState { Balances = balances })
            .Seed(EconomyAggregates.Inventory, new InventoryState { Items = items });
    }

    private static IEnumerable<(string Resource, long Delta, long BalanceAfter)> Ledger(CommandContextDouble context) =>
        context.Outbox
            .Where(e => e.Payload!["event"]!.GetValue<string>() == "ledger")
            .Select(e => e.Payload!["fields"]!)
            .Select(f => (f["resource"]!.GetValue<string>(), f["delta"]!.GetValue<long>(), f["balanceAfter"]!.GetValue<long>()));
}
