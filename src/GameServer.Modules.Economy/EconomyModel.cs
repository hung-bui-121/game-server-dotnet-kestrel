using GameServer.Aggregates;
using GameServer.Config;
using GameServer.Errors;

namespace GameServer.Modules.Economy;

/// <summary>Aggregate <c>wallet</c>: currency balances (resource id → amount).</summary>
public sealed record WalletState
{
    /// <summary>Balances of the client-visible currencies (and of ids missing from the catalog); sent in the <c>wallet</c> section.</summary>
    public IReadOnlyDictionary<string, long> Balances { get; init; } = new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary>
    /// Balances of the resources whose definition has <c>ClientVisible = false</c> (slice 027); never sent to the client; null when
    /// there are none.
    /// </summary>
    public IReadOnlyDictionary<string, long>? HiddenBalances { get; init; }

    /// <summary>
    /// The balance of <paramref name="resource"/> wherever it is held: <see cref="Balances"/> plus <see cref="HiddenBalances"/>, 0 when
    /// absent (slice 027 FR-012). Read this, not <see cref="Balances"/>, for a resource that may be hidden.
    /// </summary>
    /// <exception cref="OverflowException">The two values add up past <see cref="long.MaxValue"/> (only after a hand edit).</exception>
    public long BalanceOf(string resource) =>
        checked(Balances.GetValueOrDefault(resource) + (HiddenBalances?.GetValueOrDefault(resource) ?? 0));
}

/// <summary>Aggregate <c>inventory</c>: stackable items (item id → quantity). Instanced items are P1 (ECO-07).</summary>
public sealed record InventoryState
{
    /// <summary>Quantities of the client-visible items (and of ids missing from the catalog); sent in the <c>inventory</c> section.</summary>
    public IReadOnlyDictionary<string, long> Items { get; init; } = new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary>
    /// Quantities of the resources whose definition has <c>ClientVisible = false</c> (slice 027); never sent to the client; null when
    /// there are none.
    /// </summary>
    public IReadOnlyDictionary<string, long>? HiddenItems { get; init; }

    /// <summary>
    /// The quantity of <paramref name="resource"/> wherever it is held: <see cref="Items"/> plus <see cref="HiddenItems"/>, 0 when absent
    /// (slice 027 FR-012). Read this, not <see cref="Items"/>, for a resource that may be hidden.
    /// </summary>
    /// <exception cref="OverflowException">The two values add up past <see cref="long.MaxValue"/> (only after a hand edit).</exception>
    public long QuantityOf(string resource) =>
        checked(Items.GetValueOrDefault(resource) + (HiddenItems?.GetValueOrDefault(resource) ?? 0));
}

public enum ResourceKind
{
    Currency,
    Item,
}

/// <summary>Resource Catalog entry (ECO-07). Data is owned by the game (config file), schema by the framework.</summary>
public sealed record ResourceDefinition(string Id, ResourceKind Kind, long MaxQuantity, string DisplayName)
{
    /// <summary>
    /// <c>clientVisible</c> (slice 027, FG-017): false keeps the resource off the client — it is held in
    /// <see cref="WalletState.HiddenBalances"/> / <see cref="InventoryState.HiddenItems"/>, which no section carries and other players'
    /// queries never see. Default true.
    /// </summary>
    public bool ClientVisible { get; init; } = true;

    /// <summary>
    /// <c>ledger</c> (slice 027, FG-049): false writes no <c>ledger</c> analytics event for any change of this resource (a statistic such
    /// as a lifetime counter, never money). Default true.
    /// </summary>
    public bool Ledger { get; init; } = true;

    /// <summary>
    /// <c>retired</c> (slice 027, FG-056): true refuses every grant with <c>RESOURCE_RETIRED</c> while debits and balance reads still work,
    /// so balances can be converted or removed before the row is deleted. Default false.
    /// </summary>
    public bool Retired { get; init; }
}

/// <summary>Resource Catalog loaded from <c>resources.json</c> (CFG-01).</summary>
public sealed class ResourceCatalog
{
    public const string ConfigFile = "resources.json";

    private readonly Dictionary<string, ResourceDefinition> _resources;

    public ResourceCatalog(IEnumerable<ResourceDefinition> resources)
    {
        _resources = resources.ToDictionary(r => r.Id, StringComparer.Ordinal);
    }

    public IReadOnlyCollection<ResourceDefinition> All => _resources.Values;

    public ResourceDefinition? Find(string id) => _resources.GetValueOrDefault(id);

    public static ResourceCatalog Load(IGameConfig config) =>
        new(config.GetFile<ResourcesFile>(ConfigFile).Resources);

    private sealed record ResourcesFile(IReadOnlyList<ResourceDefinition> Resources);
}

/// <summary>Economy error codes, range 11000–11099 (API-11).</summary>
public static class EconomyErrors
{
    public static readonly ErrorCode InsufficientFunds = new(11001, "INSUFFICIENT_FUNDS", 200, false, "Not enough resources.");
    public static readonly ErrorCode UnknownItem = new(11002, "UNKNOWN_ITEM", 200, false, "The item is not in the resource catalog.");
    public static readonly ErrorCode QuantityLimitExceeded = new(11003, "QUANTITY_LIMIT_EXCEEDED", 200, false, "The quantity limit would be exceeded.");
    public static readonly ErrorCode InvalidQuantity = new(11004, "INVALID_QUANTITY", 200, false, "The quantity must be positive.");
    public static readonly ErrorCode AlreadyGranted = new(11005, "ALREADY_GRANTED", 200, false, "This purchase or grant was already applied.");
    public static readonly ErrorCode ResourceRetired = new(11006, "RESOURCE_RETIRED", 200, false, "The resource is retired and can no longer be granted.");

    public static ErrorCodeSet All { get; } =
        new(11000, 11099, InsufficientFunds, UnknownItem, QuantityLimitExceeded, InvalidQuantity, AlreadyGranted, ResourceRetired);
}

public static class EconomyAggregates
{
    public const string Wallet = "wallet";
    public const string Inventory = "inventory";

    /// <summary>
    /// The schemaVersion of <see cref="Wallet"/> and <see cref="Inventory"/>. 2 since slice 027 (r3 close review M2): version 2 may hold
    /// <see cref="WalletState.HiddenBalances"/> / <see cref="InventoryState.HiddenItems"/>, which a <c>v0.8.0</c> server would drop
    /// silently on its next write; at version 2 it refuses the document with <c>AGGREGATE_VERSION_AHEAD</c> instead.
    /// </summary>
    public const int SchemaVersion = 2;

    /// <summary>1 → 2 changes no member: a version 1 state is a version 2 state without hidden resources.</summary>
    private static readonly IAggregateUpgrader[] Upgraders = [new DelegateAggregateUpgrader(1, state => state)];

    /// <summary>Compact (slice 019 FR-030): the test kit's StorageConformance check passes for <see cref="WalletState"/>.</summary>
    public static PlayerAggregateDescriptor<WalletState> WalletDescriptor { get; } =
        new(Wallet, SchemaVersion, clientVisible: true, createDefault: () => new WalletState(), upgraders: Upgraders) { StateFormat = StateFormat.Compact };

    /// <summary>Compact (slice 019 FR-030): the test kit's StorageConformance check passes for <see cref="InventoryState"/>.</summary>
    public static PlayerAggregateDescriptor<InventoryState> InventoryDescriptor { get; } =
        new(Inventory, SchemaVersion, clientVisible: true, createDefault: () => new InventoryState(), upgraders: Upgraders)
        {
            StateFormat = StateFormat.Compact,
        };

    /// <summary>
    /// The aggregate that holds <paramref name="resource"/> (slice 024, FG-057 Q7): <see cref="Wallet"/> for a currency,
    /// <see cref="Inventory"/> for an item, null for a resource missing from the catalog. The rule <see cref="EconomyOperations"/> grants,
    /// debits and reads balances with.
    /// </summary>
    public static string? For(ResourceCatalog catalog, string resource)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(resource);
        return catalog.Find(resource)?.Kind switch
        {
            ResourceKind.Currency => Wallet,
            ResourceKind.Item => Inventory,
            _ => null,
        };
    }

    /// <summary>
    /// The distinct aggregates that hold <paramref name="resources"/>, in the order <see cref="Wallet"/>, <see cref="Inventory"/> (slice
    /// 024): the Touches a command needs to grant or debit them, e.g. the plan of an IAP product sold by a self-granting resolver. Empty for
    /// no resource.
    /// </summary>
    /// <exception cref="ArgumentException">A resource is missing from the catalog (named in the message).</exception>
    public static IReadOnlyList<string> TouchesFor(ResourceCatalog catalog, IEnumerable<string> resources)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(resources);
        var wallet = false;
        var inventory = false;
        foreach (var resource in resources)
        {
            switch (resource is null ? null : For(catalog, resource))
            {
                case Wallet:
                    wallet = true;
                    break;
                case Inventory:
                    inventory = true;
                    break;
                default:
                    throw new ArgumentException(
                        $"Resource '{resource}' is not in {ResourceCatalog.ConfigFile}. Fix: add it to {ResourceCatalog.ConfigFile} or name a known resource.",
                        nameof(resources));
            }
        }

        List<string> touches = [];
        if (wallet)
        {
            touches.Add(Wallet);
        }

        if (inventory)
        {
            touches.Add(Inventory);
        }

        return touches;
    }
}

/// <summary>
/// Result of <see cref="EconomyOperations.GrantUpTo"/> / <see cref="EconomyOperations.DebitUpTo"/> (slice 027 FR-021): the business error
/// (nothing written) or null, the amount actually applied (≥ 0) and the balance after the call (the balance before when nothing was
/// applied; 0 for a resource missing from the catalog).
/// </summary>
public readonly record struct EconomyChange(ErrorCode? Error, long Applied, long BalanceAfter)
{
    public bool IsOk => Error is null;

    internal static EconomyChange Refused(ErrorCode error, long balance) => new(error, 0, balance);
}

/// <summary>Why a resource changed (ECO-02): source type and optional external references.</summary>
public sealed record LedgerSource(string SourceType, string? ExternalReference = null, string? OrderId = null);

/// <summary>
/// Outbox payload of kind <c>ledger</c> written up to <c>v0.7.0</c> (ECO-06). Only read now: a receipt still pending across the
/// upgrade is relayed as the <see cref="EconomyAnalytics.Ledger"/> event (slice 019 FR-011).
/// </summary>
public sealed record LedgerEntry(
    string PlayerId,
    string ActorId,
    string SourceType,
    string Resource,
    long Delta,
    long BalanceAfter,
    string? ExternalReference,
    string? OrderId);
