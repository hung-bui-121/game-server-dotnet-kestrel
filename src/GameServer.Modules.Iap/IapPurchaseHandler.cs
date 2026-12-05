using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

public sealed record IapPurchaseCommand(VerifiedPurchase Purchase);

/// <summary>
/// Result of <c>iap.purchase</c>. Answer <c>OK</c>: <see cref="Granted"/> holds what was added. Answer <c>PURCHASE_PARKED</c>
/// (committed, slice 023 FR-003): <see cref="Granted"/> is empty, <see cref="Parked"/> holds the grants kept in the parked entry
/// <see cref="ParkedId"/>. Both leave out the resources the catalog marks <c>"clientVisible": false</c> (027 review r1 M2); the parked
/// entry itself keeps every grant.
/// </summary>
public sealed record IapPurchaseResult(IReadOnlyList<IapGrant> Granted)
{
    /// <summary>Grants kept in a parked entry (answer <c>PURCHASE_PARKED</c>); empty otherwise.</summary>
    public IReadOnlyList<IapGrant> Parked { get; init; } = [];

    /// <summary>Id of the parked entry (answer <c>PURCHASE_PARKED</c>); null otherwise.</summary>
    public string? ParkedId { get; init; }
}

/// <summary>
/// <c>iap.purchase</c> (SMP-04, IAP-02, ECO-08; slice 023): grants the catalog items once per external reference. The claim marker
/// <c>extref::iap_{store}::{reference}</c> commits with the grant and the receipt. Order (FR-042; slice 024 FR-025): verified, the
/// self-granting resolver's plan when one is registered, product configured (plan or <c>iap.json</c>), account binding
/// (<see cref="IapPurchaseSettings.AccountBinding"/>), claim (<c>ALREADY_GRANTED</c> says who holds it, FR-051). A planned product then
/// goes the self-granting way (the game grants, slice 024); any other the <c>iap.json</c> way: the game's <see cref="IIapGrantResolver"/>
/// when one is registered (null = catalog grants), fit check, then grant or park (all or nothing, FR-001). Both end with the purchase
/// count and the <c>payment</c> record. A purchase whose grants do not fit is parked and committed with <c>PURCHASE_PARKED</c>: the money
/// was taken, so the claim and the payment record commit too.
/// </summary>
/// <param name="scopeSettings">
/// The settings the request's scope was built with (<see cref="IapPurchaseScope"/>; the module registers them with the self-granting
/// resolver). Null = no read-only resolver reads, the settings of <c>new IapPurchaseScope(new IapPurchaseScopeSettings([]), resolver)</c>;
/// a kit test with a read-only resolver passes the settings it gives the scope.
/// </param>
public sealed class IapPurchaseHandler(
    IapCatalog catalog,
    ResourceCatalog resources,
    IIapReporter? reporter = null,
    IIapGrantResolver? grantResolver = null,
    IapPurchaseSettings? settings = null,
    IIapSelfGrantingResolver? selfGrantingResolver = null,
    IapPurchaseScopeSettings? scopeSettings = null)
    : ICommandHandler<IapPurchaseCommand, IapPurchaseResult>
{
    public const string Operation = "iap.purchase";
    public const string LedgerSourceType = "iap";

    /// <summary>Purpose of <c>NewId</c> for the id of a parked entry.</summary>
    public const string ParkedIdPurpose = "iap.parked";

    private readonly IIapReporter _reporter = reporter ?? SilentIapReporter.Instance;
    private readonly IapAccountBinding _binding = settings?.AccountBinding ?? IapAccountBinding.Off;
    private readonly IapPurchaseScopeSettings _scopeSettings = scopeSettings ?? new IapPurchaseScopeSettings([]);

    /// <summary>The descriptor without a grant resolver (no Reads).</summary>
    public static CommandDescriptor Descriptor { get; } = Reading([]);

    /// <summary>
    /// The descriptor of a module whose grant resolver reads <paramref name="reads"/> (FR-041): same operation, Touches and claim
    /// count, Reads added. The route keeps <see cref="Descriptor"/> (a route carries the operation, profile and permission only).
    /// </summary>
    public static CommandDescriptor Reading(IReadOnlyList<string> reads)
    {
        ArgumentNullException.ThrowIfNull(reads);
        return new(Operation, touches: [EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap], reads: reads, maxClaimMarkers: 1);
    }

    /// <summary>
    /// The bound of <c>iap.purchase</c> on a host with a self-granting resolver (slice 024 FR-022): Touches <c>wallet</c>,
    /// <c>inventory</c>, <c>iap</c> and the <paramref name="mayTouch"/> ids not already listed; Reads the read-only resolver's
    /// <paramref name="readOnlyResolverReads"/> and the <paramref name="mayRead"/> ids, each once and none that is touched; one claim. A
    /// request's scope narrows it (<see cref="IapPurchaseScope"/>); more than 4 Touches or an unknown id fail the start like any command.
    /// </summary>
    public static CommandDescriptor Bound(IReadOnlyList<string> readOnlyResolverReads, IReadOnlyList<string> mayTouch, IReadOnlyList<string> mayRead)
    {
        ArgumentNullException.ThrowIfNull(readOnlyResolverReads);
        ArgumentNullException.ThrowIfNull(mayTouch);
        ArgumentNullException.ThrowIfNull(mayRead);
        List<string> touches = [EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap];
        touches.AddRange(mayTouch.Where(id => !touches.Contains(id, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToArray());

        // A read-only resolver read that the self-granting resolver may touch is loaded once, as a touch (it stays readable).
        var reads = readOnlyResolverReads.Concat(mayRead).Distinct(StringComparer.Ordinal).Where(id => !touches.Contains(id, StringComparer.Ordinal)).ToArray();
        return new(Operation, touches: touches, reads: reads, maxClaimMarkers: 1);
    }

    public async ValueTask<CommandOutcome<IapPurchaseResult>> HandleAsync(IapPurchaseCommand request, ICommandContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var purchase = request.Purchase;
        if (!purchase.Valid)
        {
            return CommandOutcome<IapPurchaseResult>.Reject(IapErrors.InvalidReceipt);
        }

        // Slice 024 FR-041: the plan alone decides the path; a product the self-granting resolver plans never reads iap.json.
        var plan = selfGrantingResolver?.Plan(purchase.Store, purchase.ProductId, context.Config);
        if (plan is null
            && selfGrantingResolver is not null
            && IapSelfGrant.PlanVanished(selfGrantingResolver, purchase, context.Scope, _scopeSettings) is { } impure)
        {
            // 024 review r2: the scope came from a plan this call did not repeat. INTERNAL: nothing commits, the claim stays free.
            throw impure;
        }

        var catalogGrants = plan is null ? catalog.Find(purchase.Store, purchase.ProductId) : null;
        if (plan is null && catalogGrants is null)
        {
            // FR-009: a real payment of a product the server does not know. Not parked: once the config is fixed, the store presents
            // the unacknowledged purchase again and it is granted.
            _reporter.ProductNotConfigured(purchase.Store, purchase.ProductId);
            return CommandOutcome<IapPurchaseResult>.Reject(IapErrors.ProductNotConfigured);
        }

        // FR-053: before the claim, so a purchase refused here stays claimable by the player it was made for.
        // An actor without a player id matches no token (IapAccountToken refuses an empty id): a mismatch, not an exception (review r1 m5).
        if (_binding == IapAccountBinding.IfPresent
            && !string.IsNullOrEmpty(purchase.AccountToken)
            && !(context.Actor.PlayerId is { Length: > 0 } playerId && IapAccountToken.Matches(purchase.AccountToken, playerId)))
        {
            return CommandOutcome<IapPurchaseResult>.Reject(IapErrors.PurchaseAccountMismatch);
        }

        var owner = await EconomyOperations.ClaimExternalAsync(context, "iap_" + purchase.Store, purchase.ExternalReference);
        if (owner != ClaimOwner.Claimed)
        {
            return CommandOutcome<IapPurchaseResult>.Reject(EconomyErrors.AlreadyGranted, GrantedTo(owner));
        }

        if (plan is not null)
        {
            return await IapSelfGrant.RunAsync(selfGrantingResolver!, plan, purchase, context, resources, _reporter);
        }

        var transactionId = IapAnalytics.TransactionId(purchase);
        var orderId = string.IsNullOrEmpty(purchase.OrderId) ? null : purchase.OrderId;
        var state = context.Get<IapState>(IapAggregates.Iap);
        var grants = await IapGrantResolution.ResolveAsync(grantResolver, resources, purchase, catalogGrants!, context, state);
        if (IapGrantLimits.OverCap(grants, resources) is { } over)
        {
            // Review r1 M1: grants that cannot fit even from a zero balance could never be delivered. Parking would keep the money and
            // the claim for nothing, so nothing commits: the client does not acknowledge and the store refunds or presents it again.
            // Unreachable with a validated iap.json and resolver (both refuse such totals); kept for handlers built from other catalogs.
            _reporter.PurchaseNeverFits(context.Actor.PlayerId ?? string.Empty, purchase.Store, purchase.ProductId, transactionId, over.Resource, over.Total, over.MaxQuantity);
            return CommandOutcome<IapPurchaseResult>.Reject(EconomyErrors.QuantityLimitExceeded);
        }

        IapPurchaseResult result;
        ErrorCode? code = null;
        if (EconomyOperations.Fits(context, resources, grants.Select(g => (g.Resource, g.Quantity))))
        {
            // The ledger is an analytics stream (slice 019 FR-010) and analytics never carries a purchase token (LOG-05): the ledger
            // references the purchase by the transaction id of its payment record, the claim above keeps the store reference.
            IapGrants.Apply(context, resources, grants, new LedgerSource(LedgerSourceType, transactionId, orderId));
            result = new IapPurchaseResult(IapClientViews.Grants(grants, resources));
        }
        else
        {
            if (state.Parked.Count >= IapState.MaxParked)
            {
                _reporter.ParkingFull(context.Actor.PlayerId ?? string.Empty, purchase.Store, purchase.ProductId, transactionId);
                return CommandOutcome<IapPurchaseResult>.Reject(EconomyErrors.QuantityLimitExceeded);
            }

            var parked = new ParkedPurchase(
                context.NewId(ParkedIdPurpose),
                purchase.Store,
                purchase.ProductId,
                transactionId,
                orderId,
                grants,
                context.Now,
                ParkedReason(grants));
            state = state with { Parked = [.. state.Parked, parked] };

            // 027 review r1 M2: the entry keeps every grant; the client is told only about the resources it may see.
            result = new IapPurchaseResult([]) { Parked = IapClientViews.Grants(grants, resources), ParkedId = parked.Id };
            code = IapErrors.PurchaseParked;
        }

        context.Set(IapAggregates.Iap, state with { PurchaseCounts = Incremented(state.PurchaseCounts, IapState.CountKey(purchase.Store, purchase.ProductId)) });

        // Entry index = number of grants (ledger entries come first): deterministic across transaction attempts.
        context.AddAnalyticsEvent(IapAnalytics.Payment, IapAnalytics.Fields(purchase));
        return code is null ? CommandOutcome<IapPurchaseResult>.Ok(result) : CommandOutcome<IapPurchaseResult>.Commit(result, code);
    }

    /// <summary>
    /// Why grants that do not fit are parked (027 review r1 n2): a retired resource (only with a catalog the <c>iap.products</c> rule did not
    /// check, FR-043; delivery keeps the entry until support un-retires the resource or discards it) or, otherwise, a maxQuantity.
    /// </summary>
    private string ParkedReason(IReadOnlyList<IapGrant> grants) =>
        grants.Any(g => resources.Find(g.Resource) is { Retired: true }) ? ParkedPurchase.RetiredResourceReason : ParkedPurchase.QuantityLimitReason;

    /// <summary>The <c>details</c> of <c>ALREADY_GRANTED</c> (FR-051): absent when the owner is not known.</summary>
    private static Dictionary<string, string>? GrantedTo(ClaimOwner owner) => owner switch
    {
        ClaimOwner.ThisPlayer => new(StringComparer.Ordinal) { [IapGrantedTo.Detail] = IapGrantedTo.ThisPlayer },
        ClaimOwner.OtherPlayer => new(StringComparer.Ordinal) { [IapGrantedTo.Detail] = IapGrantedTo.OtherPlayer },
        _ => null,
    };

    /// <summary>The purchase counts with one more purchase of <paramref name="key"/> (both paths, slice 024 FR-045).</summary>
    internal static Dictionary<string, long> Incremented(IReadOnlyDictionary<string, long> counts, string key)
    {
        var copy = new Dictionary<string, long>(counts, StringComparer.Ordinal);
        copy[key] = copy.GetValueOrDefault(key) + 1;
        return copy;
    }
}

/// <summary>Grants of a purchase or a parked entry, applied after <see cref="EconomyOperations.Fits"/> said they all fit.</summary>
internal static class IapGrants
{
    /// <summary>
    /// One <see cref="EconomyOperations.Grant"/> per grant. A refusal here means the fit check and the grant disagree (a framework bug),
    /// never a business answer: it throws so nothing commits.
    /// </summary>
    public static void Apply(ICommandContext context, ResourceCatalog resources, IReadOnlyList<IapGrant> grants, LedgerSource source)
    {
        foreach (var grant in grants)
        {
            if (EconomyOperations.Grant(context, resources, grant.Resource, grant.Quantity, source) is { } error)
            {
                throw new InvalidOperationException(
                    $"Grant of {grant.Quantity} '{grant.Resource}' answered {error} after the fit check accepted it (EconomyOperations.Fits).");
            }
        }
    }
}
