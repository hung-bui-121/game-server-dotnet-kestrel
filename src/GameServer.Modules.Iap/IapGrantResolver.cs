using GameServer.Actors;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

/// <summary>
/// The game's rule for what a store purchase grants (slice 023 FR-040, FG-043), registered with
/// <c>new IapModule(o =&gt; o.UseGrantResolver&lt;T&gt;(reads: [...]))</c>. <c>iap.purchase</c> calls it once per attempt, after the
/// claim (never for <c>ALREADY_GRANTED</c>, a replay or a rejection before the claim) and before the fit check: its grants are granted,
/// or parked when they do not fit, and they are what the receipt replays. Pure like a handler (CMD-04): read the context, return grants;
/// no I/O, no clock, no randomness but <see cref="IIapGrantContext.NewSeed"/>.
/// </summary>
public interface IIapGrantResolver
{
    /// <summary>
    /// The grants of <paramref name="request"/>: null keeps <see cref="IapGrantRequest.CatalogGrants"/>; otherwise 1 to
    /// <see cref="IapGrantRequest.MaxGrants"/> grants of known resources, each quantity at least 1 and the quantities of one resource
    /// adding up to at most its <c>maxQuantity</c> (more could never be delivered), none retired and none with <c>"ledger": false</c>
    /// (a paid grant keeps its ledger record). Anything else is a programming error: the purchase fails with <c>INTERNAL</c> and
    /// nothing commits.
    /// </summary>
    ValueTask<IReadOnlyList<IapGrant>?> ResolveAsync(IapGrantRequest request, IIapGrantContext context);
}

/// <summary>The verified purchase and the grants <c>iap.json</c> configures for its product (the product must be configured, FR-043).</summary>
public sealed record IapGrantRequest(VerifiedPurchase Purchase, IReadOnlyList<IapGrant> CatalogGrants)
{
    /// <summary>
    /// Most grants a resolver may return (review r1 m3): the list is kept in a parked entry and in the command result, so it is
    /// bounded like the rest of the player's state. More answers <c>INTERNAL</c>.
    /// </summary>
    public const int MaxGrants = 32;
}

/// <summary>
/// Read-only view of the purchase's command context (FR-040): no write, claim or outbox member. <see cref="Get{TState}"/> reads
/// <c>wallet</c>, <c>inventory</c>, <c>iap</c> and the aggregates declared with <c>UseGrantResolver</c>, as they are before this purchase.
/// </summary>
public interface IIapGrantContext
{
    ActorContext Actor { get; }

    /// <summary>Server time fixed for this attempt.</summary>
    DateTimeOffset Now { get; }

    IGameConfig Config { get; }

    /// <summary>A fresh copy of a readable aggregate (default state if missing); any other id throws like the command context.</summary>
    TState Get<TState>(string aggregateId)
        where TState : class;

    /// <summary>
    /// Earlier committed purchases (granted or parked) of the product by this player, counted from slice 023 on: purchases made before
    /// the framework kept counts are not included (FR-045).
    /// </summary>
    long PurchaseCount(string store, string productId);

    /// <summary>Deterministic seed for <paramref name="purpose"/>, in a namespace of its own (never equal to a seed of the module).</summary>
    long NewSeed(string purpose);
}

/// <summary>The <see cref="IIapGrantContext"/> of one <c>iap.purchase</c> attempt.</summary>
internal sealed class IapGrantContext(ICommandContext inner, IapState state) : IIapGrantContext
{
    /// <summary>Prefix of the resolver's seed purposes.</summary>
    internal const string SeedPurposePrefix = "iap.grant_resolver:";

    public ActorContext Actor => inner.Actor;

    public DateTimeOffset Now => inner.Now;

    public IGameConfig Config => inner.Config;

    public TState Get<TState>(string aggregateId)
        where TState : class => inner.Get<TState>(aggregateId);

    public long PurchaseCount(string store, string productId)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(productId);
        return state.PurchaseCounts.GetValueOrDefault(IapState.CountKey(store, productId));
    }

    public long NewSeed(string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return inner.NewSeed(SeedPurposePrefix + purpose);
    }
}

/// <summary>Runs the resolver of <c>iap.purchase</c> and checks its answer (FR-042, FR-046).</summary>
internal static class IapGrantResolution
{
    public static async ValueTask<IReadOnlyList<IapGrant>> ResolveAsync(
        IIapGrantResolver? resolver,
        ResourceCatalog resources,
        VerifiedPurchase purchase,
        IReadOnlyList<IapGrant> catalogGrants,
        ICommandContext context,
        IapState state)
    {
        if (resolver is null)
        {
            return catalogGrants;
        }

        var resolved = await resolver.ResolveAsync(new IapGrantRequest(purchase, catalogGrants), new IapGrantContext(context, state));
        if (resolved is null)
        {
            return catalogGrants;
        }

        IapGrant[] grants = [.. resolved];
        if (Problem(grants, resources) is { } problem)
        {
            // A programming error of the game: the runner answers INTERNAL and logs this message, so it names the resolver; nothing
            // commits, the claim stays free and the client must not acknowledge (the store presents the purchase again).
            throw new InvalidOperationException(
                $"IAP grant resolver {resolver.GetType().FullName} returned {problem} for '{purchase.Store}:{purchase.ProductId}'. Fix: return " +
                $"null for the iap.json grants, or 1 to {IapGrantRequest.MaxGrants} grants of resources.json resources (not retired, not " +
                "\"ledger\": false) whose quantities, added up per resource, are from 1 to its maxQuantity (FR-046).");
        }

        return grants;
    }

    private static string? Problem(IapGrant[] grants, ResourceCatalog resources)
    {
        if (grants.Length == 0)
        {
            return "an empty grant list";
        }

        if (grants.Length > IapGrantRequest.MaxGrants)
        {
            return $"{grants.Length} grants (at most {IapGrantRequest.MaxGrants})";
        }

        foreach (var grant in grants)
        {
            if (grant is null)
            {
                return "a null grant";
            }

            if (resources.Find(grant.Resource) is not { } definition)
            {
                return $"the unknown resource '{grant.Resource}'";
            }

            if (definition.Retired)
            {
                // Slice 027 FR-041: a retired resource can never be granted, so the purchase could never be delivered (nor parked).
                return $"the retired resource '{grant.Resource}'";
            }

            if (!definition.Ledger)
            {
                // A paid grant keeps its ledger record: iap.json refuses such a grant at startup (IapConfigRules), a resolver here.
                return $"the unledgered resource '{grant.Resource}'";
            }

            if (grant.Quantity < 1 || grant.Quantity > definition.MaxQuantity)
            {
                return $"quantity {grant.Quantity} of '{grant.Resource}' (allowed 1..{definition.MaxQuantity})";
            }
        }

        // Review r1 M1: grants of one resource adding up past its maxQuantity could never be delivered, so they are not parked either.
        return IapGrantLimits.OverCap(grants, resources) is { } over
            ? $"grants of '{over.Resource}' adding up to {over.Total} (maxQuantity {over.MaxQuantity})"
            : null;
    }
}
