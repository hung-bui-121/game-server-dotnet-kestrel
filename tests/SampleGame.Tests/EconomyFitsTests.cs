using GameServer.Modules.Economy;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 T010 (FR-001): <see cref="EconomyOperations.Fits"/> answers what a set of grants would do, all at once, with the
/// arithmetic of <see cref="EconomyOperations.Grant"/>, and writes nothing.
/// </summary>
public sealed class EconomyFitsTests
{
    private const long GemCap = 1_000;
    private const long SwordCap = 10;

    private static readonly ResourceCatalog Catalog = new(
    [
        new ResourceDefinition("gem", ResourceKind.Currency, GemCap, "Gem"),
        new ResourceDefinition("sword", ResourceKind.Item, SwordCap, "Sword"),
        new ResourceDefinition("big", ResourceKind.Currency, long.MaxValue, "Big"),
    ]);

    private static CommandContextDouble Context(long gems = 0, long swords = 0, long big = 0) =>
        CommandContextDouble.Create(CheatGrantHandler.Operation, new EconomyModule(), new CheatModule())
            .Seed(EconomyAggregates.Wallet, new WalletState { Balances = new Dictionary<string, long> { ["gem"] = gems, ["big"] = big } })
            .Seed(EconomyAggregates.Inventory, new InventoryState { Items = new Dictionary<string, long> { ["sword"] = swords } });

    [Theory]
    [InlineData(GemCap, 1, false)]
    [InlineData(GemCap - 1, 1, true)]
    [InlineData(0, GemCap, true)]
    [InlineData(0, GemCap + 1, false)]
    public void A_currency_fits_up_to_its_cap(long balance, long quantity, bool fits) =>
        EconomyOperations.Fits(Context(gems: balance), Catalog, [("gem", quantity)]).ShouldBe(fits);

    [Theory]
    [InlineData(SwordCap, 1, false)]
    [InlineData(SwordCap - 1, 1, true)]
    public void An_item_fits_up_to_its_cap(long balance, long quantity, bool fits) =>
        EconomyOperations.Fits(Context(swords: balance), Catalog, [("sword", quantity)]).ShouldBe(fits);

    [Fact]
    public void Two_grants_of_one_resource_are_summed()
    {
        var context = Context(swords: 5);

        EconomyOperations.Fits(context, Catalog, [("sword", 3), ("sword", 2)]).ShouldBeTrue();
        EconomyOperations.Fits(context, Catalog, [("sword", 3), ("sword", 3)]).ShouldBeFalse();
    }

    [Fact]
    public void One_grant_that_does_not_fit_fails_the_whole_set()
    {
        EconomyOperations.Fits(Context(swords: SwordCap), Catalog, [("gem", 1), ("sword", 1)]).ShouldBeFalse();
    }

    [Fact]
    public void A_long_overflow_does_not_fit()
    {
        EconomyOperations.Fits(Context(), Catalog, [("big", long.MaxValue), ("big", 1)]).ShouldBeFalse("the sum of the grants overflows");
        EconomyOperations.Fits(Context(big: long.MaxValue), Catalog, [("big", 1)]).ShouldBeFalse("balance + grant overflows");
        EconomyOperations.Fits(Context(big: long.MaxValue - 1), Catalog, [("big", 1)]).ShouldBeTrue();
    }

    [Fact]
    public void An_unknown_resource_or_a_non_positive_quantity_does_not_fit()
    {
        EconomyOperations.Fits(Context(), Catalog, [("unknown", 1)]).ShouldBeFalse();
        EconomyOperations.Fits(Context(), Catalog, [("gem", 0)]).ShouldBeFalse();
        EconomyOperations.Fits(Context(), Catalog, [("gem", -1)]).ShouldBeFalse();
    }

    [Fact]
    public void Fits_writes_nothing_and_an_empty_set_fits()
    {
        var context = Context(gems: 10);

        EconomyOperations.Fits(context, Catalog, [("gem", 5), ("sword", 1)]).ShouldBeTrue();
        EconomyOperations.Fits(context, Catalog, []).ShouldBeTrue();

        context.Writes.ShouldBeEmpty();
        context.Outbox.ShouldBeEmpty();
    }

    [Fact]
    public void Fits_agrees_with_grant_at_the_cap()
    {
        var context = Context(gems: GemCap - 1);

        EconomyOperations.Fits(context, Catalog, [("gem", 2)]).ShouldBeFalse();
        EconomyOperations.Grant(context, Catalog, "gem", 2, new LedgerSource("test")).ShouldBe(EconomyErrors.QuantityLimitExceeded);
        EconomyOperations.Fits(context, Catalog, [("gem", 1)]).ShouldBeTrue();
        EconomyOperations.Grant(context, Catalog, "gem", 1, new LedgerSource("test")).ShouldBeNull();
    }
}
