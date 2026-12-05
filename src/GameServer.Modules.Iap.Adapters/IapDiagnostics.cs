using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace GameServer.Modules.Iap;

/// <summary>IAP instruments (slice 023 FR-005). Player ids, products and tokens are never tags (OBS-02, LOG-05).</summary>
public sealed class IapMetrics : IDisposable
{
    public const string MeterName = "GameServer.Iap";

    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _parkingFull;
    private readonly Counter<long> _purchaseNeverFits;
    private readonly Counter<long> _parkedNeverFits;
    private readonly Counter<long> _selfGrantRejected;

    public IapMetrics()
    {
        _parkingFull = _meter.CreateCounter<long>(
            "iap_parking_full_total",
            description: "Paid purchases rejected because they did not fit and the parked list was full (QUANTITY_LIMIT_EXCEEDED)");
        _purchaseNeverFits = _meter.CreateCounter<long>(
            "iap_purchase_never_fits_total",
            description: "Paid purchases rejected because their grants of one resource exceed its maxQuantity (QUANTITY_LIMIT_EXCEEDED, not parked)");
        _parkedNeverFits = _meter.CreateCounter<long>(
            "iap_parked_never_fits_total",
            description: "Parked purchases kept by iap.deliver_parked because their grants of one resource now exceed its maxQuantity (per entry per run)");
        _selfGrantRejected = _meter.CreateCounter<long>(
            "iap_self_grant_rejected_total",
            description: "Purchases refused by the game's self-granting resolver (nothing committed, not acknowledged), by code (per attempt)");
    }

    public void ParkingFull() => _parkingFull.Add(1);

    public void PurchaseNeverFits() => _purchaseNeverFits.Add(1);

    public void ParkedNeverFits() => _parkedNeverFits.Add(1);

    /// <summary>Tagged with the business code only (never a player, product or token).</summary>
    public void SelfGrantRejected(string code) => _selfGrantRejected.Add(1, new KeyValuePair<string, object?>("code", code));

    public void Dispose() => _meter.Dispose();
}

/// <summary>
/// The module's <see cref="IIapReporter"/>: error lines for a payment the server could not grant or keep, a warning for a parked entry it
/// cannot deliver. Values are the store, the product id, the payment's transaction id and the player id, never a purchase token.
/// </summary>
internal sealed class IapReporter(ILogger<IapReporter> logger, IapMetrics metrics) : IIapReporter
{
    public void ProductNotConfigured(string store, string productId) =>
        logger.LogError(
            "iap purchase of a product missing from iap.json: {Store}:{ProductId} was paid and verified but answered PRODUCT_NOT_CONFIGURED. " +
            "Fix: add the product to iap.json; the store presents the unacknowledged purchase again (PCR iap).",
            store,
            productId);

    public void ParkingFull(string playerId, string store, string productId, string transactionId)
    {
        metrics.ParkingFull();
        logger.LogError(
            "iap purchase over cap and parking full: player {PlayerId}, product {Store}:{ProductId}, transactionID {TransactionId}; answered " +
            "QUANTITY_LIMIT_EXCEEDED with nothing committed ({MaxParked} parked purchases). Fix: support delivers or discards parked purchases " +
            "(iap.deliver_parked, GM iap.discard_parked) (PCR iap).",
            playerId,
            store,
            productId,
            transactionId,
            IapState.MaxParked);
    }

    public void ParkedResourceUnknown(string playerId, string parkedId, string resource) =>
        logger.LogWarning(
            "iap.deliver_parked kept parked purchase {ParkedId} of player {PlayerId}: resource '{Resource}' is not in resources.json. " +
            "Fix: support refunds it and discards it (GM iap.discard_parked) (PCR iap).",
            parkedId,
            playerId,
            resource);

    public void ParkedResourceRetired(string playerId, string parkedId, string resource) =>
        logger.LogWarning(
            "iap.deliver_parked kept parked purchase {ParkedId} of player {PlayerId}: resource '{Resource}' is retired in resources.json. " +
            "Fix: support un-retires it to deliver, or refunds and discards it (GM iap.discard_parked) (PCR iap).",
            parkedId,
            playerId,
            resource);

    public void PurchaseNeverFits(string playerId, string store, string productId, string transactionId, string resource, long total, long maxQuantity)
    {
        metrics.PurchaseNeverFits();
        logger.LogError(
            "iap purchase can never fit: player {PlayerId}, product {Store}:{ProductId}, transactionID {TransactionId} grants {Total} '{Resource}' " +
            "(maxQuantity {MaxQuantity}); answered QUANTITY_LIMIT_EXCEEDED with nothing committed and did not park it. Fix: correct the " +
            "grants of the product (iap.json or the game's grant resolver) or the maxQuantity (resources.json); the store presents the " +
            "unacknowledged purchase again or refunds it (PCR iap).",
            playerId,
            store,
            productId,
            transactionId,
            total,
            resource,
            maxQuantity);
    }

    public void SelfGrantRejected(string playerId, string store, string productId, string transactionId, string code)
    {
        metrics.SelfGrantRejected(code);
        logger.LogWarning(
            "iap purchase refused by the self-granting resolver: player {PlayerId}, product {Store}:{ProductId}, transactionID {TransactionId}, " +
            "answered {Code} with nothing committed (claim free, not acknowledged; the store presents the purchase again or refunds it) (PCR iap).",
            playerId,
            store,
            productId,
            transactionId,
            code);
    }

    public void ParkedNeverFits(string playerId, string parkedId, string resource, long total, long maxQuantity)
    {
        metrics.ParkedNeverFits();
        logger.LogWarning(
            "iap.deliver_parked kept parked purchase {ParkedId} of player {PlayerId}: it grants {Total} '{Resource}', more than its " +
            "maxQuantity {MaxQuantity} now, so no delivery can grant it. Fix: raise the maxQuantity in resources.json, or refund the " +
            "purchase in the store console and discard it (GM iap.discard_parked) (PCR iap).",
            parkedId,
            playerId,
            total,
            resource,
            maxQuantity);
    }
}
