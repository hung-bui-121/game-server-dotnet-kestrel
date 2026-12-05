namespace GameServer.Modules.Iap;

/// <summary>
/// Log lines and counters of the IAP commands (slice 023 FR-005, FR-006, FR-009). The business project has no logger or meter
/// (ARC-01): the adapter module registers the implementation, and a handler built without one (a unit test) reports nothing. A
/// handler calls it in the attempt that ends with the reported outcome; values never include a purchase token (LOG-05).
/// <c>iap.deliver_parked</c> always commits, so its reports (<see cref="ParkedResourceUnknown"/>, <see cref="ParkedResourceRetired"/>,
/// <see cref="ParkedNeverFits"/>) come from every attempt: an attempt retried after a write conflict reports again (review r1 m6, kept:
/// the command context has no after-commit callback, and the route's after-execute hook sees only the wire result and also runs for
/// replays).
/// </summary>
public interface IIapReporter
{
    /// <summary>A verified purchase names a product missing from <c>iap.json</c> (answer <c>PRODUCT_NOT_CONFIGURED</c>).</summary>
    void ProductNotConfigured(string store, string productId);

    /// <summary>A purchase did not fit and the parked list is full (answer <c>QUANTITY_LIMIT_EXCEEDED</c>, nothing committed).</summary>
    void ParkingFull(string playerId, string store, string productId, string transactionId);

    /// <summary><c>iap.deliver_parked</c> kept an entry naming a resource missing from the resource catalog.</summary>
    void ParkedResourceUnknown(string playerId, string parkedId, string resource);

    /// <summary>
    /// A purchase whose grants of <paramref name="resource"/> add up to more than its maxQuantity: it could never be delivered, so it
    /// is not parked (answer <c>QUANTITY_LIMIT_EXCEEDED</c>, nothing committed; review r1 M1). Default: nothing (an implementation
    /// written before slice 023 review r1 still compiles).
    /// </summary>
    void PurchaseNeverFits(string playerId, string store, string productId, string transactionId, string resource, long total, long maxQuantity)
    {
    }

    /// <summary>
    /// <c>iap.deliver_parked</c> kept an entry whose grants of <paramref name="resource"/> add up to more than its maxQuantity now (the
    /// cap was lowered after the purchase was parked): no delivery can grant it until the config changes or support discards it.
    /// Called for every such entry in every delivery run (review r1 M1). Default: nothing.
    /// </summary>
    void ParkedNeverFits(string playerId, string parkedId, string resource, long total, long maxQuantity)
    {
    }

    /// <summary>
    /// <c>iap.deliver_parked</c> kept an entry granting <paramref name="resource"/>, which is retired in <c>resources.json</c> now (slice
    /// 027 FR-042): no delivery can grant it until support un-retires the resource or refunds and discards the entry. Called for every
    /// such entry in every delivery run. Default: nothing.
    /// </summary>
    void ParkedResourceRetired(string playerId, string parkedId, string resource)
    {
    }

    /// <summary>
    /// The self-granting resolver refused a purchase with <paramref name="code"/> (slice 024 FR-029): nothing committed, the claim is free,
    /// the client does not acknowledge. Reported in the attempt that ends with the rejection (an attempt retried after a write conflict
    /// reports again). Default: nothing.
    /// </summary>
    void SelfGrantRejected(string playerId, string store, string productId, string transactionId, string code)
    {
    }
}

/// <summary>The reporter of a handler built without one: reports nothing.</summary>
internal sealed class SilentIapReporter : IIapReporter
{
    public static SilentIapReporter Instance { get; } = new();

    public void ProductNotConfigured(string store, string productId)
    {
    }

    public void ParkingFull(string playerId, string store, string productId, string transactionId)
    {
    }

    public void ParkedResourceUnknown(string playerId, string parkedId, string resource)
    {
    }
}
