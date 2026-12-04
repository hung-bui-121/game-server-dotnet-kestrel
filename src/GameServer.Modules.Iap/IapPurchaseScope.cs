using GameServer.Commands;
using GameServer.Config;
using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

/// <summary>The aggregates the read-only grant resolver reads (slice 023, <c>UseGrantResolver(reads)</c>); the module registers it.</summary>
public sealed record IapPurchaseScopeSettings(IReadOnlyList<string> ReadOnlyResolverReads);

/// <summary>
/// The request scope of <c>iap.purchase</c> on a host with a self-granting resolver (slice 024 FR-023): a product the resolver plans
/// loads its plan's Touches plus <c>iap</c> and its plan's Reads; any other purchase (an <c>iap.json</c> product, an invalid receipt)
/// loads exactly the 023 set — <c>wallet</c>, <c>inventory</c>, <c>iap</c> and the read-only resolver's reads — so its receipt is the
/// same as on a host without the resolver. Public so a kit test builds it: <c>WithScopeOf(new IapPurchaseScope(settings, resolver), command)</c>.
/// </summary>
public sealed class IapPurchaseScope(IapPurchaseScopeSettings settings, IIapSelfGrantingResolver? selfGranting = null)
    : ICommandScopeResolver<IapPurchaseCommand>
{
    public CommandScope Resolve(IapPurchaseCommand request, IGameConfig config)
    {
        ArgumentNullException.ThrowIfNull(request);
        var purchase = request.Purchase;
        if (!purchase.Valid || selfGranting?.Plan(purchase.Store, purchase.ProductId, config) is not { } plan)
        {
            // The handler answers INVALID_RECEIPT first for an invalid purchase; Plan is not asked for one.
            return CatalogScope(settings);
        }

        if (PlanProblem(plan) is { } problem)
        {
            throw new InvalidOperationException(
                $"IAP self-granting resolver {selfGranting.GetType().FullName} planned {problem} for '{purchase.Store}:{purchase.ProductId}'. " +
                $"Fix: plan 1 to {CommandDescriptor.MaxTouches - 1} Touches (EconomyAggregates.TouchesFor) and the Reads it needs, never " +
                $"'{IapAggregates.Iap}' (the framework adds it) (FG-057).");
        }

        return new CommandScope([.. plan.Touches, IapAggregates.Iap], plan.Reads ?? []);
    }

    /// <summary>
    /// The scope of every purchase the self-granting resolver does not plan (the <c>iap.json</c> path, an invalid receipt): the 023 set. The
    /// handler compares the request's scope with it when its own <c>Plan</c> answers null (024 review r2).
    /// </summary>
    internal static CommandScope CatalogScope(IapPurchaseScopeSettings settings) =>
        new([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap], settings.ReadOnlyResolverReads);

    /// <summary>What is wrong with a plan in itself (the bound is checked by the runner's scope rule); null when nothing.</summary>
    private static string? PlanProblem(IapGrantPlan plan)
    {
        if (plan.Touches is null)
        {
            return "null Touches";
        }

        if (plan.Touches.Count == 0)
        {
            return "no Touches";
        }

        return plan.Touches.Concat(plan.Reads ?? []).Any(id => string.Equals(id, IapAggregates.Iap, StringComparison.Ordinal))
            ? $"'{IapAggregates.Iap}' in its Touches or Reads"
            : null;
    }
}
