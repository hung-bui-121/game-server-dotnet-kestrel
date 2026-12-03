using Wire = GameServer.Modules.Iap.Protocol.V1;

namespace GameServer.Modules.Iap;

/// <summary>Domain → wire mapping of the IAP module's results and section (slice 023).</summary>
internal static class IapWireMapping
{
    public static Wire.IapPurchaseResult Purchase(IapPurchaseResult result)
    {
        var wire = new Wire.IapPurchaseResult { ParkedId = result.ParkedId ?? string.Empty };
        wire.Granted.AddRange(result.Granted.Select(Grant));
        wire.Parked.AddRange(result.Parked.Select(Grant));
        return wire;
    }

    public static Wire.IapDeliverParkedResult Delivery(IapDeliverParkedResult result)
    {
        var wire = new Wire.IapDeliverParkedResult { Remaining = result.Remaining };
        foreach (var delivered in result.Delivered)
        {
            var entry = new Wire.DeliveredPurchase { ParkedId = delivered.ParkedId, Store = delivered.Store, ProductId = delivered.ProductId };
            entry.Grants.AddRange(delivered.Grants.Select(Grant));
            wire.Delivered.Add(entry);
        }

        return wire;
    }

    public static Wire.IapState State(IapState state)
    {
        var wire = new Wire.IapState();
        foreach (var parked in state.Parked)
        {
            var entry = new Wire.ParkedPurchase
            {
                Id = parked.Id,
                Store = parked.Store,
                ProductId = parked.ProductId,
                TransactionId = parked.TransactionId,
                OrderId = parked.OrderId ?? string.Empty,
                ParkedAtUtcMs = parked.ParkedAtUtc.ToUnixTimeMilliseconds(),
                Reason = parked.Reason,
            };
            entry.Grants.AddRange(parked.Grants.Select(Grant));
            wire.Parked.Add(entry);
        }

        wire.PurchaseCounts.Add(state.PurchaseCounts.ToDictionary());
        return wire;
    }

    private static Wire.GrantedResource Grant(IapGrant grant) => new() { Resource = grant.Resource, Quantity = grant.Quantity };
}
