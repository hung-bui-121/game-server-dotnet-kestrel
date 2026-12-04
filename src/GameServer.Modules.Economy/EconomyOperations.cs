using System.Security.Cryptography;
using System.Text;
using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Errors;

namespace GameServer.Modules.Economy;

/// <summary>
/// The only way to change resources (ECO-01): operations on the command's <see cref="ICommandContext"/>, so the change,
/// its <see cref="EconomyAnalytics.Ledger"/> analytics event (outbox) and the receipt commit in one transaction (ECO-04, ECO-06,
/// slice 019 FR-010). The calling command must
/// declare <c>wallet</c> and/or <c>inventory</c> in Touches. A non-null return is a business error: the handler should
/// reject the command, which rolls everything back.
/// </summary>
public static class EconomyOperations
{
    public const string ClaimCollection = "extref_claims";

    /// <summary>
    /// Longest claim key kept readable, in UTF-8 bytes: the Couchbase document key limit in a named collection (PCR economy,
    /// "Claim key"); the in-memory and file stores accept any length.
    /// </summary>
    public const int MaxClaimKeyBytes = 246;

    private const string RawClaimPrefix = "extref::";
    private const string HashedClaimPrefix = "extrefh::";

    public static ErrorCode? Grant(ICommandContext context, ResourceCatalog catalog, string resource, long quantity, LedgerSource source) =>
        quantity <= 0 ? EconomyErrors.InvalidQuantity : Apply(context, catalog, resource, quantity, source);

    public static ErrorCode? Debit(ICommandContext context, ResourceCatalog catalog, string resource, long quantity, LedgerSource source) =>
        quantity <= 0 ? EconomyErrors.InvalidQuantity : Apply(context, catalog, resource, -quantity, source);

    /// <summary>Current amount of a resource in the command's view.</summary>
    public static long Balance(ICommandContext context, ResourceCatalog catalog, string resource) =>
        EconomyAggregates.For(catalog, resource) switch
        {
            EconomyAggregates.Wallet => context.Get<WalletState>(EconomyAggregates.Wallet).Balances.GetValueOrDefault(resource),
            EconomyAggregates.Inventory => context.Get<InventoryState>(EconomyAggregates.Inventory).Items.GetValueOrDefault(resource),
            _ => 0,
        };

    /// <summary>
    /// Reserves the one-time claim of an external grant (ECO-08): <see cref="ExternalClaimKey"/> inserted in the same
    /// transaction. False means it was already granted.
    /// </summary>
    public static ValueTask<bool> TryClaimExternalAsync(ICommandContext context, string sourceType, string externalReference) =>
        context.TryClaimAsync(ClaimCollection, ExternalClaimKey(sourceType, externalReference));

    /// <summary>
    /// <see cref="TryClaimExternalAsync"/> that also says who holds an existing claim (slice 023 FR-050):
    /// <see cref="ClaimOwner.Claimed"/> when this command reserved it, otherwise the owner the marker records.
    /// </summary>
    public static ValueTask<ClaimOwner> ClaimExternalAsync(ICommandContext context, string sourceType, string externalReference)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.TryClaimWithOwnerAsync(ClaimCollection, ExternalClaimKey(sourceType, externalReference));
    }

    /// <summary>
    /// Claim key of an external reference: <c>extref::{sourceType}::{externalReference}</c> while it fits
    /// <see cref="MaxClaimKeyBytes"/> UTF-8 bytes (every key that worked before keeps its form), otherwise
    /// <c>extrefh::{sourceType}::{lowercase hex SHA-256 of the UTF-8 reference}</c>. One reference always maps to the same
    /// key, and the two prefixes never collide. <paramref name="sourceType"/> is a short code constant (e.g. <c>iap_google</c>).
    /// </summary>
    public static string ExternalClaimKey(string sourceType, string externalReference)
    {
        var raw = $"{RawClaimPrefix}{sourceType}::{externalReference}";
        if (Encoding.UTF8.GetByteCount(raw) <= MaxClaimKeyBytes)
        {
            return raw;
        }

        return $"{HashedClaimPrefix}{sourceType}::{Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(externalReference)))}";
    }

    /// <summary>
    /// True when every grant fits at once (slice 023 FR-001): per resource, the current balance plus the sum of its grants stays within
    /// <c>maxQuantity</c>, with the arithmetic of <see cref="Grant"/> (a <see cref="long"/> overflow does not fit). False as well for a
    /// resource missing from <paramref name="catalog"/> or a quantity of 0 or less (<see cref="Grant"/> would refuse them). Writes
    /// nothing: call it before the first <see cref="Grant"/> of an all-or-nothing set of grants.
    /// </summary>
    public static bool Fits(ICommandContext context, ResourceCatalog catalog, IEnumerable<(string Resource, long Quantity)> grants)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(grants);
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (resource, quantity) in grants)
        {
            if (quantity <= 0)
            {
                return false;
            }

            var sum = totals.GetValueOrDefault(resource);
            if (sum > long.MaxValue - quantity)
            {
                return false;
            }

            totals[resource] = sum + quantity;
        }

        foreach (var (resource, total) in totals)
        {
            if (catalog.Find(resource) is not { } definition || Next(Balance(context, catalog, resource), total, definition, out _) is not null)
            {
                return false;
            }
        }

        return true;
    }

    private static ErrorCode? Apply(ICommandContext context, ResourceCatalog catalog, string resource, long delta, LedgerSource source)
    {
        var definition = catalog.Find(resource);
        if (definition is null)
        {
            return EconomyErrors.UnknownItem;
        }

        if (Next(Balance(context, catalog, resource), delta, definition, out var next) is { } error)
        {
            return error;
        }

        if (EconomyAggregates.For(catalog, resource) == EconomyAggregates.Wallet)
        {
            var wallet = context.Get<WalletState>(EconomyAggregates.Wallet);
            context.Set(EconomyAggregates.Wallet, wallet with { Balances = With(wallet.Balances, resource, next) });
        }
        else
        {
            var inventory = context.Get<InventoryState>(EconomyAggregates.Inventory);
            context.Set(EconomyAggregates.Inventory, inventory with { Items = With(inventory.Items, resource, next) });
        }

        var actor = context.Actor;
        context.AddAnalyticsEvent(EconomyAnalytics.Ledger, EconomyAnalytics.Fields(actor.PlayerId, actor.ActorId, source, resource, delta, next));
        return null;
    }

    /// <summary>The one balance rule of <see cref="Apply"/> and <see cref="Fits"/>: overflow or above maxQuantity, below zero.</summary>
    private static ErrorCode? Next(long current, long delta, ResourceDefinition definition, out long next)
    {
        try
        {
            next = checked(current + delta);
        }
        catch (OverflowException)
        {
            next = current;
            return EconomyErrors.QuantityLimitExceeded;
        }

        if (next < 0)
        {
            return EconomyErrors.InsufficientFunds;
        }

        return next > definition.MaxQuantity ? EconomyErrors.QuantityLimitExceeded : null;
    }

    private static Dictionary<string, long> With(IReadOnlyDictionary<string, long> current, string key, long value)
    {
        var copy = new Dictionary<string, long>(current, StringComparer.Ordinal);
        if (value == 0)
        {
            copy.Remove(key);
        }
        else
        {
            copy[key] = value;
        }

        return copy;
    }
}
