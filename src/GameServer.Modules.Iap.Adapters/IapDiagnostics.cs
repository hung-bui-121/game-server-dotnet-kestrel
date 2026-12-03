using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;

namespace GameServer.Modules.Iap;

/// <summary>IAP instruments (slice 023 FR-005). Player ids, products and tokens are never tags (OBS-02, LOG-05).</summary>
public sealed class IapMetrics : IDisposable
{
    public const string MeterName = "GameServer.Iap";

    private readonly Meter _meter = new(MeterName);
    private readonly Counter<long> _parkingFull;

    public IapMetrics()
    {
        _parkingFull = _meter.CreateCounter<long>(
            "iap_parking_full_total",
            description: "Paid purchases rejected because they did not fit and the parked list was full (QUANTITY_LIMIT_EXCEEDED)");
    }

    public void ParkingFull() => _parkingFull.Add(1);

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
}
