using GameServer.Modules.Economy;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 024 T030 (FR-055): the public resource → aggregate rule, the one <see cref="EconomyOperations"/> grants and reads balances with.
/// </summary>
public sealed class EconomyAggregatesTests
{
    private static readonly ResourceCatalog Catalog = new(
    [
        new ResourceDefinition("gem", ResourceKind.Currency, 1_000, "Gem"),
        new ResourceDefinition("gold", ResourceKind.Currency, 1_000, "Gold"),
        new ResourceDefinition("sword", ResourceKind.Item, 10, "Sword"),
    ]);

    [Theory]
    [InlineData("gem", EconomyAggregates.Wallet)]
    [InlineData("sword", EconomyAggregates.Inventory)]
    [InlineData("unknown", null)]
    public void For_answers_the_aggregate_holding_a_resource(string resource, string? expected)
    {
        EconomyAggregates.For(Catalog, resource).ShouldBe(expected);
    }

    [Fact]
    public void TouchesFor_dedupes_and_orders_wallet_then_inventory()
    {
        EconomyAggregates.TouchesFor(Catalog, ["sword", "gem", "gold", "sword"]).ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory]);
        EconomyAggregates.TouchesFor(Catalog, ["gem", "gold"]).ShouldBe([EconomyAggregates.Wallet]);
        EconomyAggregates.TouchesFor(Catalog, ["sword"]).ShouldBe([EconomyAggregates.Inventory]);
        EconomyAggregates.TouchesFor(Catalog, []).ShouldBeEmpty();
    }

    [Fact]
    public void TouchesFor_names_an_unknown_resource()
    {
        Should.Throw<ArgumentException>(() => EconomyAggregates.TouchesFor(Catalog, ["gem", "potion"]))
            .Message.ShouldStartWith("Resource 'potion' is not in resources.json. Fix: add it to resources.json or name a known resource.");
    }

    [Fact]
    public void A_grant_writes_the_aggregate_For_names()
    {
        var context = CommandContextDouble.Create(CheatGrantHandler.Operation, new EconomyModule(), new CheatModule());

        EconomyOperations.Grant(context, Catalog, "gem", 5, new LedgerSource("test")).ShouldBeNull();
        EconomyOperations.Grant(context, Catalog, "sword", 1, new LedgerSource("test")).ShouldBeNull();

        context.Writes.Select(w => w.AggregateId).ShouldBe([EconomyAggregates.For(Catalog, "gem"), EconomyAggregates.For(Catalog, "sword")]);
        EconomyOperations.Balance(context, Catalog, "gem").ShouldBe(5);
        EconomyOperations.Balance(context, Catalog, "sword").ShouldBe(1);
        EconomyOperations.Balance(context, Catalog, "unknown").ShouldBe(0);
    }
}
