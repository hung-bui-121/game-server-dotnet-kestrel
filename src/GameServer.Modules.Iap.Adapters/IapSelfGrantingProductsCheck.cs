using GameServer.Commands;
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
/// (DAT-09 at the first purchase): plans come from <c>EconomyAggregates.TouchesFor</c> and a kit test per product. Every <c>iap.json</c>
/// key that <c>Products</c> does not list is planned too: <c>Plan</c> wins at run time, so a non-null plan there is the same "also in
/// iap.json" line (024 review S1). A <c>Plan</c> that throws is a line on that product and the others are still checked (review N1).
/// Never throws; skipped with a warning when the game config is not loaded (provision mode, or a config failure already reported),
/// and when it loaded with errors (FG-065): a catalog the resolver takes may not be built, and the config line is already in the report.
/// </summary>
internal sealed class IapSelfGrantingProductsCheck(IServiceProvider services, Type resolverType) : IStartupCheck
{
    private const string AlsoInIapJson = "is also in iap.json";

    private const string AlsoInIapJsonFix =
        "sell each product one way: remove it from iap.json in the same config change, or stop listing it in the resolver (BC-3)";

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

        if (!status.DeclarationsPassed)
        {
            // FG-065: the resolver is not created. Its constructor may take a declared catalog that was not built, and that would
            // add a second line (pointing at the resolver) for a config error that already has its own.
            result.Warnings.Add(
                $"[module iap] self-granting resolver {resolverType.FullName}: the per-product startup check did not run: the game config " +
                "has errors (reported above), so a catalog the resolver takes may not be built. Fix: correct the config lines above; the " +
                "check runs on the next start (FG-065).");
            return;
        }

        try
        {
            CheckProducts(result.Errors, config, status);
        }
        catch (Exception ex)
        {
            // A throwing constructor or Products: one line naming the resolver; the start fails before traffic (a throwing Plan is a
            // line on its product, TryPlan).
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
        var listed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var key in (resolver.Products(config) ?? []).Distinct())
        {
            if (key is null)
            {
                errors.Add(Line("<null>", "is a null product key", "list every product as new IapProductKey(store, productId)"));
                continue;
            }

            var name = $"{key.Store}:{key.ProductId}";
            listed.Add(name);
            if (!IapConfigRules.IsValidKey(name))
            {
                errors.Add(Line(name, "is not a valid product key", $"use store google or apple and a product id of 1..{IapConfigRules.MaxProductIdLength} characters"));
                continue;
            }

            if (!TryPlan(resolver, key.Store, key.ProductId, config, errors, out var plan))
            {
                continue;
            }

            if (plan is null)
            {
                errors.Add(Line(name, "has no plan (Plan returned null)", "list in Products exactly the products Plan answers for"));
                continue;
            }

            if (ScopeProblem(scope, bound, key, config) is { } problem)
            {
                errors.Add(Line(name, $"plans a purchase scope the runner refuses: {problem}", "plan only aggregates declared with UseSelfGrantingResolver (mayTouch, mayRead), at most 3 Touches, never 'iap'"));
            }

            if (iapJson?.Find(key.Store, key.ProductId) is not null)
            {
                errors.Add(Line(name, AlsoInIapJson, AlsoInIapJsonFix));
            }
        }

        // 024 review S1: a product Plan answers for wins over iap.json at run time (FR-041), so one Products does not list is still a
        // second price source. Every iap.json key Plan answers for is the same line as a listed one.
        foreach (var name in iapJson?.Products.Keys.Where(k => !listed.Contains(k)).Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>())
        {
            var colon = name.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && TryPlan(resolver, name[..colon], name[(colon + 1)..], config, errors, out var plan) && plan is not null)
            {
                errors.Add(Line(name, AlsoInIapJson + " (Plan answers for it although Products does not list it)", AlsoInIapJsonFix));
            }
        }
    }

    /// <summary>
    /// <see cref="IIapSelfGrantingResolver.Plan"/> of one product; an exception is a line on that product and the other products are still
    /// checked (024 review N1).
    /// </summary>
    private bool TryPlan(IIapSelfGrantingResolver resolver, string store, string productId, IGameConfig config, List<string> errors, out IapGrantPlan? plan)
    {
        try
        {
            plan = resolver.Plan(store, productId, config);
            return true;
        }
        catch (Exception ex)
        {
            errors.Add(Line($"{store}:{productId}", $"could not be planned: Plan threw {ex.GetType().Name}: {ex.Message}", "Plan reads config only and must not throw"));
            plan = null;
            return false;
        }
    }

    /// <summary>The scope problem of a listed product through the request's own scope code and the runner's rule; null when none.</summary>
    private static string? ScopeProblem(IapPurchaseScope scope, CommandDescriptor bound, IapProductKey key, IGameConfig config)
    {
        try
        {
            var purchase = new VerifiedPurchase(true, key.Store, key.ProductId, "startup-check", null, null);
            return CommandScopes.TryApply(bound, scope.Resolve(new IapPurchaseCommand(purchase), config), out var outside) is null
                ? CommandScopes.Violation(bound.Operation, typeof(IapPurchaseScope), outside!)
                : null;
        }
        catch (Exception ex)
        {
            // IapPurchaseScope's own plan line; any other exception comes from a second Plan call that threw (Plan must be pure).
            return ex is InvalidOperationException ? ex.Message : $"{ex.GetType().Name}: {ex.Message}";
        }
    }

    private string Line(string product, string problem, string fix) =>
        $"[module iap] self-granting resolver {resolverType.FullName}: product '{product}' {problem}. Fix: {fix} (FG-057).";
}
