using GameServer.Config;
using GameServer.Platform;
using GameServer.Platform.Commands;
using GameServer.Platform.Registry;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.Modules.Iap;

/// <summary>
/// Slice 024 FR-043, FR-050: every product the self-granting resolver lists must plan inside the bound of <c>iap.purchase</c> and must
/// not also be in <c>iap.json</c>, so a misconfigured product stops the deploy instead of a paying player. The plan goes through the
/// request's own scope code (<see cref="IapPurchaseScope"/>) and the runner's scope rule (<see cref="CommandScopes"/>), so a line reads
/// like the run-time failure. A plan that omits an aggregate its <c>GrantAsync</c> writes is inside the bound and cannot be seen here
/// (DAT-09 at the first purchase): plans come from <c>EconomyAggregates.TouchesFor</c> and a kit test per product. Never throws; skipped
/// with a warning when the game config is not loaded (provision mode, or a config failure already reported).
/// </summary>
internal sealed class IapSelfGrantingProductsCheck(IServiceProvider services, Type resolverType) : IStartupCheck
{
    public void Check(StartupCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);
        var status = services.GetRequiredService<GameConfigStatus>();
        if (!status.TryGetConfig(out var config))
        {
            result.Warnings.Add(
                $"[module iap] self-granting resolver {resolverType.FullName}: the per-product startup check did not run: the game config is " +
                $"{status.State} (provision mode does not load it; a config failure is reported above). Fix: none in provision mode (FG-057).");
            return;
        }

        try
        {
            CheckProducts(result.Errors, config, status);
        }
        catch (Exception ex)
        {
            // A throwing constructor, Products or Plan: one line naming the resolver; the start fails before traffic.
            result.Errors.Add(
                $"[module iap] self-granting resolver {resolverType.FullName}: the products could not be checked: {ex.GetType().Name}: {ex.Message}. " +
                "Fix: Products, Plan and the resolver's constructor read config only and must not throw (FG-057).");
        }
    }

    private void CheckProducts(List<string> errors, IGameConfig config, GameConfigStatus status)
    {
        var resolver = services.GetRequiredService<IIapSelfGrantingResolver>();
        var scope = new IapPurchaseScope(services.GetRequiredService<IapPurchaseScopeSettings>(), resolver);
        var bound = services.GetRequiredService<ModuleRegistry>().GetCommand(IapPurchaseHandler.Operation).Descriptor;
        var iapJson = status.TryGetCatalog<IapCatalog>(out var catalog) ? catalog : null;
        foreach (var key in (resolver.Products(config) ?? []).Distinct())
        {
            if (key is null)
            {
                errors.Add(Line("<null>", "is a null product key", "list every product as new IapProductKey(store, productId)"));
                continue;
            }

            var name = $"{key.Store}:{key.ProductId}";
            if (!IapConfigRules.IsValidKey(name))
            {
                errors.Add(Line(name, "is not a valid product key", $"use store google or apple and a product id of 1..{IapConfigRules.MaxProductIdLength} characters"));
                continue;
            }

            if (resolver.Plan(key.Store, key.ProductId, config) is null)
            {
                errors.Add(Line(name, "has no plan (Plan returned null)", "list in Products exactly the products Plan answers for"));
                continue;
            }

            string? problem;
            try
            {
                var purchase = new VerifiedPurchase(true, key.Store, key.ProductId, "startup-check", null, null);
                problem = CommandScopes.TryApply(bound, scope.Resolve(new IapPurchaseCommand(purchase), config), out var outside) is null
                    ? CommandScopes.Violation(bound.Operation, typeof(IapPurchaseScope), outside!)
                    : null;
            }
            catch (InvalidOperationException ex)
            {
                problem = ex.Message;
            }

            if (problem is not null)
            {
                errors.Add(Line(name, $"plans a purchase scope the runner refuses: {problem}", "plan only aggregates declared with UseSelfGrantingResolver (mayTouch, mayRead), at most 3 Touches, never 'iap'"));
            }

            if (iapJson?.Find(key.Store, key.ProductId) is not null)
            {
                errors.Add(Line(name, "is also in iap.json", "sell each product one way: remove it from iap.json in the same config change, or stop listing it in the resolver (BC-3)"));
            }
        }
    }

    private string Line(string product, string problem, string fix) =>
        $"[module iap] self-granting resolver {resolverType.FullName}: product '{product}' {problem}. Fix: {fix} (FG-057).";
}
