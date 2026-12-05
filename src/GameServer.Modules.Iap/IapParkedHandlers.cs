using GameServer.Actors;
using GameServer.Commands;
using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

/// <summary>GM permissions owned by the IAP module (SEC-07 catalog).</summary>
public static class IapPermissions
{
    /// <summary>Remove a parked purchase after support refunded it in the store console (slice 023 FR-008).</summary>
    public const string PurchaseDiscard = "purchase.discard";
}

/// <summary>Request of <c>iap.deliver_parked</c>: no field.</summary>
public sealed record IapDeliverParkedCommand;

/// <summary>
/// A parked entry delivered by <c>iap.deliver_parked</c>; <paramref name="Grants"/> leaves out the resources the catalog marks hidden
/// (027 review r1 M2).
/// </summary>
public sealed record DeliveredPurchase(string ParkedId, string Store, string ProductId, IReadOnlyList<IapGrant> Grants);

/// <summary>Result of <c>iap.deliver_parked</c>: the entries delivered, in parked order, and how many stay parked.</summary>
public sealed record IapDeliverParkedResult(IReadOnlyList<DeliveredPurchase> Delivered, int Remaining);

/// <summary>
/// <c>iap.deliver_parked</c> (Player, slice 023 FR-006, FR-007): for each parked entry in order, grants all of it when it fits now
/// (<see cref="EconomyOperations.Fits"/>) with the ledger source of its purchase (<c>iap</c>, the payment's transaction id, the order id)
/// and removes it; an entry that does not fit stays and never blocks a later one. An entry naming a resource missing from the catalog,
/// or whose grants of one resource add up to more than its maxQuantity now, is kept and reported (support discards it after a refund).
/// Always OK, an empty delivery included; no second <c>payment</c> record.
/// </summary>
public sealed class IapDeliverParkedHandler(ResourceCatalog resources, IIapReporter? reporter = null)
    : ICommandHandler<IapDeliverParkedCommand, IapDeliverParkedResult>
{
    public const string Operation = "iap.deliver_parked";

    private readonly IIapReporter _reporter = reporter ?? SilentIapReporter.Instance;

    public static CommandDescriptor Descriptor { get; } =
        new(Operation, touches: [EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap]);

    public ValueTask<CommandOutcome<IapDeliverParkedResult>> HandleAsync(IapDeliverParkedCommand request, ICommandContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var state = context.Get<IapState>(IapAggregates.Iap);
        var delivered = new List<DeliveredPurchase>();
        var kept = new List<ParkedPurchase>();
        foreach (var entry in state.Parked)
        {
            if (entry.Grants.FirstOrDefault(g => resources.Find(g.Resource) is null) is { } unknown)
            {
                _reporter.ParkedResourceUnknown(context.Actor.PlayerId ?? string.Empty, entry.Id, unknown.Resource);
                kept.Add(entry);
                continue;
            }

            // Slice 027 FR-042: retired after the purchase was parked. Kept and reported in every run until support un-retires the
            // resource (then it is delivered) or refunds and discards the entry.
            if (entry.Grants.FirstOrDefault(g => resources.Find(g.Resource) is { Retired: true }) is { } retired)
            {
                _reporter.ParkedResourceRetired(context.Actor.PlayerId ?? string.Empty, entry.Id, retired.Resource);
                kept.Add(entry);
                continue;
            }

            // Review r1 M1: a cap lowered after the purchase was parked. Kept (never discarded automatically) and reported in every run.
            if (IapGrantLimits.OverCap(entry.Grants, resources) is { } over)
            {
                _reporter.ParkedNeverFits(context.Actor.PlayerId ?? string.Empty, entry.Id, over.Resource, over.Total, over.MaxQuantity);
                kept.Add(entry);
                continue;
            }

            // Fits reads the balances of this command's view, so it counts what earlier entries of this run already granted.
            if (!EconomyOperations.Fits(context, resources, entry.Grants.Select(g => (g.Resource, g.Quantity))))
            {
                kept.Add(entry);
                continue;
            }

            IapGrants.Apply(context, resources, entry.Grants, new LedgerSource(IapPurchaseHandler.LedgerSourceType, entry.TransactionId, entry.OrderId));
            // 027 review r1 M2: the result lists only the resources the client may see; everything was granted.
            delivered.Add(new DeliveredPurchase(entry.Id, entry.Store, entry.ProductId, IapClientViews.Grants(entry.Grants, resources)));
        }

        if (delivered.Count > 0)
        {
            context.Set(IapAggregates.Iap, state with { Parked = kept });
        }

        return ValueTask.FromResult(CommandOutcome<IapDeliverParkedResult>.Ok(new IapDeliverParkedResult(delivered, kept.Count)));
    }
}

/// <summary>Request of <c>iap.discard_parked</c>: the parked entry and the support reason (audit).</summary>
public sealed record IapDiscardParkedCommand(string ParkedId, string Reason);

/// <summary>Result of <c>iap.discard_parked</c>: the removed entry.</summary>
public sealed record IapDiscardParkedResult(ParkedPurchase Discarded);

/// <summary>
/// <c>iap.discard_parked</c> (GM, permission <c>purchase.discard</c>, slice 023 FR-008): removes a parked entry after support refunded
/// the purchase in the store console. Grants nothing; the audit entry holds the removed entry as <c>before</c>. An unknown id answers
/// <c>PARKED_PURCHASE_NOT_FOUND</c> and writes nothing.
/// </summary>
public sealed class IapDiscardParkedHandler : ICommandHandler<IapDiscardParkedCommand, IapDiscardParkedResult>
{
    public const string Operation = "iap.discard_parked";

    public static CommandDescriptor Descriptor { get; } =
        new(Operation, touches: [IapAggregates.Iap], profile: SecurityProfile.Gm, permission: IapPermissions.PurchaseDiscard);

    public ValueTask<CommandOutcome<IapDiscardParkedResult>> HandleAsync(IapDiscardParkedCommand request, ICommandContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var state = context.Get<IapState>(IapAggregates.Iap);
        if (state.Parked.FirstOrDefault(p => p.Id == request.ParkedId) is not { } entry)
        {
            return ValueTask.FromResult(CommandOutcome<IapDiscardParkedResult>.Reject(IapErrors.ParkedPurchaseNotFound));
        }

        context.Set(IapAggregates.Iap, state with { Parked = [.. state.Parked.Where(p => p.Id != entry.Id)] });
        context.AddAudit(IapPermissions.PurchaseDiscard, Operation, request.Reason, before: entry, after: null);
        return ValueTask.FromResult(CommandOutcome<IapDiscardParkedResult>.Ok(new IapDiscardParkedResult(entry)));
    }
}
