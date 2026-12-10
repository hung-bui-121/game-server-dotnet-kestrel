using GameServer.Commands;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

/// <summary>Outcome of a store verification (IAP-01), produced before the transaction.</summary>
/// <param name="Valid">The store confirms an unrevoked purchase of <paramref name="ProductId"/> in the expected environment.</param>
/// <param name="Store">"google" or "apple".</param>
/// <param name="ProductId">Store product id.</param>
/// <param name="ExternalReference">Google purchaseToken / Apple transactionId (IAP-02).</param>
/// <param name="OrderId">Store order id, kept in the ledger and payment records (may be empty for test purchases).</param>
/// <param name="Reason">Why the purchase is invalid (logs only).</param>
public sealed record VerifiedPurchase(bool Valid, string Store, string ProductId, string ExternalReference, string? OrderId, string? Reason)
{
    /// <summary>
    /// Store test or sandbox purchase (Google <c>purchaseType</c> 0; Apple Sandbox/Xcode/LocalTesting; every fake
    /// verification). A custom verifier that does not set it reports real purchases.
    /// </summary>
    public bool IsTest { get; init; }

    /// <summary>Purchase time reported by the store (Google <c>purchaseTimeMillis</c>, Apple <c>purchaseDate</c>), when known.</summary>
    public DateTimeOffset? PurchasedAt { get; init; }

    /// <summary>Store purchase category when reported: <c>test</c>, <c>promo</c>, <c>rewarded</c> (Google <c>purchaseType</c> 0/1/2).</summary>
    public string? PurchaseCategory { get; init; }

    /// <summary>
    /// The account token the game set when it started the purchase (Google <c>obfuscatedExternalAccountId</c>, Apple
    /// <c>appAccountToken</c>; slice 023 FR-054), when the store reports one. Checked against <see cref="IapAccountToken.For"/> with
    /// <c>Iap:AccountBinding=IfPresent</c>. Never written to analytics.
    /// </summary>
    public string? AccountToken { get; init; }

    public static VerifiedPurchase Invalid(string store, string productId, string reason) => new(false, store, productId, string.Empty, null, reason);
}

/// <summary>Store adapter (IAP-01). Must be idempotent: the adapter may be called again on every client retry.</summary>
public interface IStoreReceiptVerifier
{
    string Store { get; }

    /// <summary>
    /// True when a verification calls the store's API (an outbound request on the deployment's quota), false when it is a local check.
    /// <see cref="IapVerification"/> counts only a verifier that calls out against <c>Iap:VerifyPerPlayerPerMinute</c>. Default true: a
    /// verifier that does not say is counted (a test fake overrides it to false).
    /// </summary>
    bool CallsStore => true;

    /// <summary>Verifies <paramref name="receiptPayload"/>; throws <see cref="StoreUnavailableException"/> on transient failures.</summary>
    Task<VerifiedPurchase> VerifyAsync(string productId, string receiptPayload, CancellationToken cancellationToken);
}

/// <summary>The store could not be reached or answered with a transient error: the client retries later (503).</summary>
public sealed class StoreUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed record IapGrant(string Resource, long Quantity);

/// <summary>IAP catalog from <c>iap.json</c>: <c>"{store}:{productId}"</c> → grants (CFG-01, IAP-01).</summary>
public sealed class IapCatalog
{
    public const string ConfigFile = "iap.json";

    public required IReadOnlyDictionary<string, IReadOnlyList<IapGrant>> Products { get; init; }

    public IReadOnlyList<IapGrant>? Find(string store, string productId) => Products.GetValueOrDefault($"{store}:{productId}");

    public static IapCatalog Load(IGameConfig config) =>
        new() { Products = config.GetFile<IapFile>(ConfigFile).Products.ToDictionary(p => p.Key, p => (IReadOnlyList<IapGrant>)p.Value.Grants, StringComparer.Ordinal) };

    private sealed record IapFile(Dictionary<string, IapProduct> Products);

    private sealed record IapProduct(IReadOnlyList<IapGrant> Grants);
}

/// <summary>IAP error codes, range 12000–12099. Every code is a business code (HTTP 200) except <c>STORE_UNAVAILABLE</c>.</summary>
public static class IapErrors
{
    /// <summary>The store refused the purchase (forged, revoked, wrong product or environment). Nothing committed.</summary>
    public static readonly ErrorCode InvalidReceipt = new(12001, "INVALID_RECEIPT", 200, false, "The purchase could not be verified.");

    /// <summary>Thrown before the runner only (slice 022: nothing committed); the client resends the same request id later.</summary>
    public static readonly ErrorCode StoreUnavailable = new(12002, "STORE_UNAVAILABLE", 503, true, "The store is temporarily unavailable. Retry later.");

    /// <summary>
    /// Committed (slice 023 FR-004): the purchase is paid and kept in the <c>iap</c> section because its goods do not fit; the client
    /// acknowledges it and calls <c>iap.deliver_parked</c> once there is room.
    /// </summary>
    public static readonly ErrorCode PurchaseParked = new(12003, "PURCHASE_PARKED", 200, false, "The purchase is kept and is delivered when its goods fit.");

    /// <summary>The verified product is missing from <c>iap.json</c> (FR-009). Nothing committed; the client does not acknowledge.</summary>
    public static readonly ErrorCode ProductNotConfigured = new(12004, "PRODUCT_NOT_CONFIGURED", 200, false, "This product is not available on the server.");

    /// <summary>GM <c>iap.discard_parked</c>: the player has no parked purchase with this id (FR-008). Nothing written.</summary>
    public static readonly ErrorCode ParkedPurchaseNotFound = new(12005, "PARKED_PURCHASE_NOT_FOUND", 200, false, "No parked purchase has this id.");

    /// <summary>
    /// <c>Iap:AccountBinding=IfPresent</c>: the purchase carries the store account token of another player (slice 023 FR-053). Refused
    /// before the claim, nothing committed: the purchase stays claimable by its own player. Do not acknowledge.
    /// </summary>
    public static readonly ErrorCode PurchaseAccountMismatch = new(
        12006, "PURCHASE_ACCOUNT_MISMATCH", 200, false, "The purchase was made for another player's account.");

    public static ErrorCodeSet All { get; } = new(
        12000, 12099, InvalidReceipt, StoreUnavailable, PurchaseParked, ProductNotConfigured, ParkedPurchaseNotFound, PurchaseAccountMismatch);
}

/// <summary>
/// The <c>details</c> of <c>ALREADY_GRANTED</c> from <c>iap.purchase</c> (slice 023 FR-051): who holds the claim of the purchase.
/// Absent when the owner is not known.
/// </summary>
public static class IapGrantedTo
{
    public const string Detail = "granted_to";

    /// <summary>An earlier purchase of this player holds the claim: acknowledge (a restore or a store re-delivery).</summary>
    public const string ThisPlayer = "this_player";

    /// <summary>Another account holds the claim (a deleted account's included): acknowledge and show the support path.</summary>
    public const string OtherPlayer = "other_player";
}

public static class IapModuleDefinition
{
    public const string ModuleName = "iap";

    /// <summary>
    /// The module descriptor; <paramref name="purchaseReads"/> are the aggregates the host's grant resolver reads (FR-041), added to
    /// the Reads of <c>iap.purchase</c> (startup refuses an unknown one).
    /// </summary>
    public static GameServer.Modules.ModuleDescriptor Describe(IReadOnlyList<string>? purchaseReads = null) =>
        Describe(Command.Define<IapPurchaseCommand, IapPurchaseResult>(
                purchaseReads is { Count: > 0 } ? IapPurchaseHandler.Reading(purchaseReads) : IapPurchaseHandler.Descriptor)
            .HandledBy<IapPurchaseHandler>());

    /// <summary>
    /// The module descriptor of a host with a self-granting resolver (slice 024 FR-022): <c>iap.purchase</c> on the bound
    /// <see cref="IapPurchaseHandler.Bound"/>, scoped per request by <see cref="IapPurchaseScope"/>.
    /// </summary>
    public static GameServer.Modules.ModuleDescriptor Describe(
        IReadOnlyList<string> purchaseReads,
        IReadOnlyList<string> selfGrantingMayTouch,
        IReadOnlyList<string> selfGrantingMayRead) =>
        Describe(Command.Define<IapPurchaseCommand, IapPurchaseResult>(IapPurchaseHandler.Bound(purchaseReads, selfGrantingMayTouch, selfGrantingMayRead))
            .HandledBy<IapPurchaseHandler>()
            .ScopedBy<IapPurchaseScope>());

    private static GameServer.Modules.ModuleDescriptor Describe(CommandRegistration purchase) => new()
    {
        Name = ModuleName,
        Version = "0.3.0",
        DependsOn = [EconomyModuleDefinition.ModuleName],
        ConfigFiles = [ConfigFileDeclaration.Required(IapCatalog.ConfigFile, IapConfigRules.Products)],
        ConfigCatalogs = [ConfigCatalogDeclaration.Of(c => IapCatalog.Load(c.Config), IapCatalog.ConfigFile)],
        Permissions = [IapPermissions.PurchaseDiscard],
        Aggregates = [IapAggregates.IapDescriptor],
        Commands =
        [
            purchase,
            Command.Define<IapDeliverParkedCommand, IapDeliverParkedResult>(IapDeliverParkedHandler.Descriptor).HandledBy<IapDeliverParkedHandler>(),
            Command.Define<IapDiscardParkedCommand, IapDiscardParkedResult>(IapDiscardParkedHandler.Descriptor).HandledBy<IapDiscardParkedHandler>(),
        ],
        ErrorCodes = IapErrors.All,
        Routes = IapRoutes.All,
    };
}
