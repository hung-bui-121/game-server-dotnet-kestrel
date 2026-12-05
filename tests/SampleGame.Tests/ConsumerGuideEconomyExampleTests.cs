using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules.Economy;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Grants cash a battle earned and counts it into the lifetime counter CASH_EARNED (hidden, unledgered). The consumer guide §19.3
/// example, compiled as written (renamed from <c>GameCash</c>).
/// </summary>
public static class GuideGameCash
{
    public const string Cash = "CASH";
    public const string CashEarned = "CASH_EARNED";

    public static ErrorCode? GrantEarned(ICommandContext context, ResourceCatalog resources, long amount, LedgerSource source)
    {
        if (EconomyOperations.Grant(context, resources, Cash, amount, source) is { } error)
        {
            return error;
        }

        // Counted right after the grant it counts, clamped at the counter's cap; "ledger": false, so no ledger record.
        return EconomyOperations.GrantUpTo(context, resources, CashEarned, amount, source).Error;
    }

    public static long Earned(ICommandContext context, ResourceCatalog resources) => EconomyOperations.Balance(context, resources, CashEarned);
}

/// <summary>
/// Slice 027 T062: the consumer guide §19 example and its §19.6 kit test (the guide's <c>BattleEndHandler</c> / <c>GameModule</c> are the
/// sample's <see cref="EndBattleHandler"/> / <see cref="SampleGameModule"/> here), plus the counter at its cap.
/// </summary>
public sealed class ConsumerGuideEconomyExampleTests
{
    private static readonly ResourceCatalog Resources = new(
    [
        new ResourceDefinition("CASH", ResourceKind.Currency, 1_000_000_000, "Cash"),
        new ResourceDefinition("CASH_EARNED", ResourceKind.Currency, 1_000_000_000_000_000, "Cash earned") { ClientVisible = false, Ledger = false },
    ]);

    [Fact]
    public void Earned_cash_is_counted_hidden_and_unledgered()
    {
        var context = CommandContextDouble.Create(EndBattleHandler.Operation, new EconomyModule(), new SampleGameModule())
            .Seed(EconomyAggregates.Wallet, new WalletState());

        GuideGameCash.GrantEarned(context, Resources, 50, new LedgerSource("battle")).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances["CASH"].ShouldBe(50);
        wallet.HiddenBalances!["CASH_EARNED"].ShouldBe(50); // never sent to the client
        context.Outbox.Count(e => e.Payload!["event"]!.GetValue<string>() == "ledger").ShouldBe(1); // CASH only
        GuideGameCash.Earned(context, Resources).ShouldBe(50);
    }

    [Fact]
    public void A_full_counter_stops_counting_without_failing_the_grant()
    {
        var context = CommandContextDouble.Create(EndBattleHandler.Operation, new EconomyModule(), new SampleGameModule())
            .Seed(EconomyAggregates.Wallet, new WalletState
            {
                HiddenBalances = new Dictionary<string, long>(StringComparer.Ordinal) { ["CASH_EARNED"] = 1_000_000_000_000_000 },
            });

        GuideGameCash.GrantEarned(context, Resources, 50, new LedgerSource("battle")).ShouldBeNull();

        var wallet = context.Written<WalletState>(EconomyAggregates.Wallet)!;
        wallet.Balances["CASH"].ShouldBe(50);
        wallet.HiddenBalances!["CASH_EARNED"].ShouldBe(1_000_000_000_000_000);
    }
}
