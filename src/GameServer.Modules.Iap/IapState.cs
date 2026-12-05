using GameServer.Aggregates;

namespace GameServer.Modules.Iap;

/// <summary>
/// Aggregate <c>iap</c> (slice 023 FR-002, FR-045; collection <c>pa_iap</c>, client-visible): paid purchases whose goods did not fit
/// (parked, delivered by <c>iap.deliver_parked</c> or removed by <c>iap.discard_parked</c>) and the number of committed purchases per
/// product. Never holds a purchase token: a parked entry names its payment by the <c>payment</c> record's transaction id.
/// </summary>
public sealed record IapState
{
    /// <summary>
    /// Most parked entries per player (FR-005, [DEFAULT] 20): a purchase that would park one more is rejected with
    /// <c>QUANTITY_LIMIT_EXCEEDED</c> and nothing commits.
    /// </summary>
    public const int MaxParked = 20;

    /// <summary>Parked purchases in parked order (oldest first).</summary>
    public IReadOnlyList<ParkedPurchase> Parked { get; init; } = [];

    /// <summary>
    /// Committed <c>iap.purchase</c> runs per product, granted or parked, keyed <see cref="CountKey"/>. Purchases committed before
    /// slice 023 are not counted.
    /// </summary>
    public IReadOnlyDictionary<string, long> PurchaseCounts { get; init; } = new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary>Key of <see cref="PurchaseCounts"/>: <c>{store}:{productId}</c>, the key form of <c>iap.json</c>.</summary>
    public static string CountKey(string store, string productId) => store + ":" + productId;
}

/// <summary>
/// A paid purchase kept until its grants fit (FR-002). <paramref name="Grants"/> are the grants of the purchase moment (the price paid);
/// <paramref name="TransactionId"/> equals the <c>transactionID</c> of the purchase's <c>payment</c> record and becomes the ledger
/// <c>externalReference</c> at delivery.
/// </summary>
/// <param name="Id">Deterministic id of the purchase command (<c>NewId("iap.parked")</c>).</param>
/// <param name="Store">"google" or "apple".</param>
/// <param name="ProductId">Store product id.</param>
/// <param name="TransactionId"><c>IapAnalytics.TransactionId</c> of the purchase.</param>
/// <param name="OrderId">Store order id when known.</param>
/// <param name="Grants">What the purchase grants.</param>
/// <param name="ParkedAtUtc">Server time of the purchase command.</param>
/// <param name="Reason">Why it is parked: <see cref="QuantityLimitReason"/> or <see cref="RetiredResourceReason"/>.</param>
public sealed record ParkedPurchase(
    string Id,
    string Store,
    string ProductId,
    string TransactionId,
    string? OrderId,
    IReadOnlyList<IapGrant> Grants,
    DateTimeOffset ParkedAtUtc,
    string Reason)
{
    /// <summary>The grants would exceed a resource's <c>maxQuantity</c>.</summary>
    public const string QuantityLimitReason = "quantity_limit";

    /// <summary>
    /// A grant names a retired resource (027 review r1 n2; only with a catalog the <c>iap.products</c> rule did not check, FR-043): delivery
    /// keeps the entry until support un-retires the resource or refunds and discards it.
    /// </summary>
    public const string RetiredResourceReason = "resource_retired";
}

public static class IapAggregates
{
    public const string Iap = "iap";

    /// <summary>Compact (slice 019 FR-030): absent members read back as their defaults (empty lists, null order id).</summary>
    public static PlayerAggregateDescriptor<IapState> IapDescriptor { get; } =
        new(Iap, schemaVersion: 1, clientVisible: true, createDefault: () => new IapState()) { StateFormat = StateFormat.Compact };
}
