using GameServer.Actors;
using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

/// <summary>
/// The self-granting path of <c>iap.purchase</c> (slice 024 FR-026..FR-029), after the claim: the resolver grants through a context that
/// refuses <c>iap</c>, then the framework counts the purchase and writes <c>payment</c> after the resolver's outbox entries.
/// </summary>
internal static class IapSelfGrant
{
    /// <summary>The fix of a resolver whose <c>Plan</c> answered differently for the request's scope and in the handler (024 review N4, r2).</summary>
    private const string PurityFix =
        "Plan must be pure: answer from the store, the product id and the config only, the same on every call (it runs for the " +
        "request's scope before the transaction and again in the handler)";

    public static async ValueTask<CommandOutcome<IapPurchaseResult>> RunAsync(
        IIapSelfGrantingResolver resolver,
        IapGrantPlan plan,
        VerifiedPurchase purchase,
        ICommandContext context,
        ResourceCatalog resources,
        IIapReporter reporter)
    {
        // 024 review N4: Plan ran for the request's scope before the transaction and again here; a different answer would otherwise
        // surface as a misleading DAT-09 / DAT-11 inside GrantAsync.
        if (context.Scope is { } scope && Difference(plan, scope) is { } difference)
        {
            throw Bug(resolver, purchase, difference, PurityFix);
        }

        var state = context.Get<IapState>(IapAggregates.Iap);
        var countKey = IapState.CountKey(purchase.Store, purchase.ProductId);
        var transactionId = IapAnalytics.TransactionId(purchase);

        // Owner decision 3 (2026-12-04): the ledger source of the iap.json path, handed to the game (never the purchase token, LOG-05).
        var ledger = new LedgerSource(IapPurchaseHandler.LedgerSourceType, transactionId, string.IsNullOrEmpty(purchase.OrderId) ? null : purchase.OrderId);
        var request = new IapSelfGrantRequest(purchase, plan, ledger, state.PurchaseCounts.GetValueOrDefault(countKey));
        var outcome = await resolver.GrantAsync(request, new IapSelfGrantContext(context, resolver));
        if (!outcome.IsOk)
        {
            var code = outcome.Error ?? throw Bug(resolver, purchase, "no outcome (default IapSelfGrantOutcome)", "return IapSelfGrantOutcome.Ok or .Reject");
            if (code.HttpStatus != 200 || code.Name is "OK" || code.Name == EconomyErrors.AlreadyGranted.Name || code.Name == IapErrors.PurchaseParked.Name)
            {
                throw Bug(
                    resolver,
                    purchase,
                    $"the rejection code {code.Name} (HTTP {code.HttpStatus})",
                    "reject with a business code (HTTP 200) other than OK, ALREADY_GRANTED and PURCHASE_PARKED, which would make the client " +
                    "acknowledge a purchase nothing was committed for");
            }

            // Reported in the attempt that ends with the rejection: an attempt retried after a write conflict reports again (023 r1 m6).
            reporter.SelfGrantRejected(context.Actor.PlayerId ?? string.Empty, purchase.Store, purchase.ProductId, transactionId, code.Name);
            return CommandOutcome<IapPurchaseResult>.Reject(code, outcome.Details);
        }

        IapGrant[] granted = [.. outcome.Granted];
        if (Problem(granted) is { } problem)
        {
            throw Bug(
                resolver,
                purchase,
                problem,
                $"return at most {IapGrantRequest.MaxGrants} granted lines, each with a non-empty resource and a quantity of at least 1");
        }

        // A reported line may be a label of the game; one that names a catalog resource says the purchase granted it, and a paid
        // grant keeps its ledger record (iap.json refuses the same grant at startup, IapConfigRules).
        if (granted.FirstOrDefault(line => resources.Find(line.Resource) is { Ledger: false }) is { } unledgered)
        {
            throw Bug(
                resolver,
                purchase,
                $"the unledgered resource '{unledgered.Resource}'",
                "sell only resources that keep their ledger record: remove \"ledger\": false from the resource in resources.json, or do not " +
                "report it as granted by a purchase");
        }

        context.Set(IapAggregates.Iap, state with { PurchaseCounts = IapPurchaseHandler.Incremented(state.PurchaseCounts, countKey) });

        // After every outbox entry of the resolver: the payment record's entry index is deterministic as long as the resolver is (CMD-04).
        context.AddAnalyticsEvent(IapAnalytics.Payment, IapAnalytics.Fields(purchase));
        // 027 review r1 M2: the resolver's lines as the client may see them (no resource the catalog marks hidden).
        return CommandOutcome<IapPurchaseResult>.Ok(new IapPurchaseResult(IapClientViews.Grants(granted, resources)));
    }

    /// <summary>
    /// 024 review r2: the handler's <c>Plan</c> answered null for a purchase whose request scope is not the <c>iap.json</c> path's
    /// (<see cref="IapPurchaseScope.CatalogScope"/>), so the scope came from a plan: the resolver's Plan is not pure. Without this the
    /// purchase would take the <c>iap.json</c> path (a misleading <c>PRODUCT_NOT_CONFIGURED</c>, or catalog grants on the plan's scope).
    /// Null when the scope is the <c>iap.json</c> path's or the command is unscoped. A plan whose scope equals the <c>iap.json</c> path's
    /// (Touches <c>wallet</c> and <c>inventory</c>, Reads exactly the read-only resolver's) cannot be told apart from it: that purchase
    /// takes the <c>iap.json</c> path on exactly the aggregates that path loads.
    /// </summary>
    public static InvalidOperationException? PlanVanished(
        IIapSelfGrantingResolver resolver,
        VerifiedPurchase purchase,
        CommandScope? scope,
        IapPurchaseScopeSettings settings)
    {
        if (scope is null)
        {
            return null;
        }

        var catalog = IapPurchaseScope.CatalogScope(settings);
        return SameSet(catalog.Touches, scope.Touches) && SameSet(catalog.Reads, scope.Reads)
            ? null
            : Bug(
                resolver,
                purchase,
                $"no plan although the request's scope came from one (scope Touches {List(scope.Touches)}, Reads {List(scope.Reads)}; the " +
                $"iap.json path's scope is Touches {List(catalog.Touches)}, Reads {List(catalog.Reads)})",
                PurityFix);
    }

    /// <summary>
    /// What differs between the handler's plan and the request's scope (plan Touches + <c>iap</c>, plan Reads; compared as sets, the
    /// runner keeps the bound's order); null when they agree.
    /// </summary>
    private static string? Difference(IapGrantPlan plan, CommandScope scope)
    {
        string[] touches = [.. plan.Touches ?? [], IapAggregates.Iap];
        IReadOnlyList<string> reads = plan.Reads ?? [];
        return SameSet(touches, scope.Touches) && SameSet(reads, scope.Reads)
            ? null
            : $"a plan different from the request's scope (plan Touches {List(touches)}, Reads {List(reads)}; scope Touches {List(scope.Touches)}, " +
              $"Reads {List(scope.Reads)})";
    }

    private static bool SameSet(IReadOnlyList<string> a, IReadOnlyList<string> b) =>
        a.ToHashSet(StringComparer.Ordinal).SetEquals(b);

    private static string List(IReadOnlyList<string> ids) => $"[{string.Join(", ", ids)}]";

    private static string? Problem(IapGrant[] granted)
    {
        if (granted.Length > IapGrantRequest.MaxGrants)
        {
            return $"{granted.Length} granted lines (at most {IapGrantRequest.MaxGrants})";
        }

        foreach (var line in granted)
        {
            if (line is null)
            {
                return "a null granted line";
            }

            if (string.IsNullOrEmpty(line.Resource))
            {
                return "a granted line without a resource";
            }

            if (line.Quantity < 1)
            {
                return $"quantity {line.Quantity} of '{line.Resource}' (at least 1)";
            }
        }

        return null;
    }

    /// <summary>A programming error of the game: the runner answers INTERNAL with this message; nothing commits, the claim stays free.</summary>
    internal static InvalidOperationException Bug(IIapSelfGrantingResolver resolver, VerifiedPurchase purchase, string what, string fix) =>
        new($"IAP self-granting resolver {resolver.GetType().FullName} returned {what} for '{purchase.Store}:{purchase.ProductId}'. Fix: {fix} (FG-057).");
}

/// <summary>
/// The command context the self-granting resolver writes through (slice 024 FR-027): every member is the purchase's context, except
/// that <c>iap</c> belongs to the framework. A second claim fails on the command's one claim (DAT-04); an aggregate outside the plan
/// fails on the request's scope (DAT-09/DAT-11).
/// </summary>
internal sealed class IapSelfGrantContext(ICommandContext inner, IIapSelfGrantingResolver resolver) : ICommandContext
{
    public ActorContext Actor => inner.Actor;

    public DateTimeOffset Now => inner.Now;

    public string ConfigVersion => inner.ConfigVersion;

    public IGameConfig Config => inner.Config;

    public CommandScope? Scope => inner.Scope;

    public TState Get<TState>(string aggregateId)
        where TState : class => inner.Get<TState>(aggregateId);

    public void Set<TState>(string aggregateId, TState state)
        where TState : class
    {
        if (string.Equals(aggregateId, IapAggregates.Iap, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"IAP self-granting resolver {resolver.GetType().FullName} wrote aggregate '{IapAggregates.Iap}': the iap aggregate belongs to the " +
                "framework (purchase counts, parked purchases). Fix: keep game state in the game's own aggregates (FG-057).");
        }

        inner.Set(aggregateId, state);
    }

    /// <summary>Slice 026 FR-051: forwarded.</summary>
    public AggregatePresence Presence(string aggregateId) => inner.Presence(aggregateId);

    public ValueTask<bool> TryClaimAsync(string collection, string claimKey) => inner.TryClaimAsync(collection, claimKey);

    public ValueTask<bool> TryClaimAsync(string collection, string claimKey, IReadOnlyDictionary<string, string>? attributes) =>
        inner.TryClaimAsync(collection, claimKey, attributes);

    public ValueTask<ClaimOwner> TryClaimWithOwnerAsync(string collection, string claimKey) => inner.TryClaimWithOwnerAsync(collection, claimKey);

    public void AddOutbox(string kind, object payload) => inner.AddOutbox(kind, payload);

    public string NewId(string purpose) => inner.NewId(purpose);

    public long NewSeed(string purpose) => inner.NewSeed(purpose);
}
