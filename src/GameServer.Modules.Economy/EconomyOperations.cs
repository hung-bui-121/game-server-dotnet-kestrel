using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Errors;

namespace GameServer.Modules.Economy;

/// <summary>
/// The only way to change resources (ECO-01): operations on the command's <see cref="ICommandContext"/>, so the change,
/// its <see cref="EconomyAnalytics.Ledger"/> analytics event (outbox; none for a resource with <c>"ledger": false</c>, slice 027) and
/// the receipt commit in one transaction (ECO-04, ECO-06, slice 019 FR-010). The calling command must
/// declare <c>wallet</c> and/or <c>inventory</c> in Touches. A non-null return is a business error: the handler should
/// reject the command, which rolls everything back. A resource with <c>"clientVisible": false</c> is held in the aggregate's hidden
/// member; a retired one can no longer be granted (<c>RESOURCE_RETIRED</c>) but can still be debited (slice 027).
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

    /// <summary>
    /// Adds <paramref name="quantity"/>: <c>INVALID_QUANTITY</c> (≤ 0), <c>UNKNOWN_ITEM</c>, <c>RESOURCE_RETIRED</c>,
    /// <c>QUANTITY_LIMIT_EXCEEDED</c> (past maxQuantity) write nothing.
    /// </summary>
    public static ErrorCode? Grant(ICommandContext context, ResourceCatalog catalog, string resource, long quantity, LedgerSource source) =>
        quantity <= 0 ? EconomyErrors.InvalidQuantity : Apply(context, catalog, resource, quantity, source);

    /// <summary>
    /// Takes <paramref name="quantity"/>, all or nothing (a price): <c>INVALID_QUANTITY</c> (≤ 0), <c>UNKNOWN_ITEM</c>,
    /// <c>INSUFFICIENT_FUNDS</c> (below 0) write nothing. Never refused for maxQuantity: a balance above a lowered cap can be spent (slice
    /// 027 FR-024). Works on a retired resource.
    /// </summary>
    public static ErrorCode? Debit(ICommandContext context, ResourceCatalog catalog, string resource, long quantity, LedgerSource source) =>
        quantity <= 0 ? EconomyErrors.InvalidQuantity : Apply(context, catalog, resource, -quantity, source);

    /// <summary>
    /// Grants <c>min(quantity, maxQuantity - balance)</c> (slice 027 FR-021): a counter that stops at its cap instead of failing the
    /// command. 0 applied (already at or above the cap) writes nothing and no ledger record. Errors, with nothing written: quantity ≤ 0 →
    /// <c>INVALID_QUANTITY</c>; unknown resource → <c>UNKNOWN_ITEM</c>; retired → <c>RESOURCE_RETIRED</c>. A non-zero amount is written
    /// exactly like <see cref="Grant"/> of that amount.
    /// </summary>
    /// <exception cref="InvalidOperationException">The stored balance is negative (only after a hand edit; 027 review r1 m3).</exception>
    public static EconomyChange GrantUpTo(ICommandContext context, ResourceCatalog catalog, string resource, long quantity, LedgerSource source)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (quantity <= 0)
        {
            return EconomyChange.Refused(EconomyErrors.InvalidQuantity, Balance(context, catalog, resource));
        }

        if (catalog.Find(resource) is not { } definition)
        {
            return EconomyChange.Refused(EconomyErrors.UnknownItem, 0);
        }

        var balance = ClampBase(context, catalog, resource);
        if (definition.Retired)
        {
            return EconomyChange.Refused(EconomyErrors.ResourceRetired, balance);
        }

        // 0 ≤ balance, so balance + applied ≤ maxQuantity; checked all the same.
        var applied = balance >= definition.MaxQuantity ? 0 : Math.Min(quantity, checked(definition.MaxQuantity - balance));
        return Change(context, catalog, definition, applied, checked(balance + applied), source);
    }

    /// <summary>
    /// Debits <c>min(quantity, balance)</c> (slice 027 FR-021): a penalty that takes what is there; a price uses <see cref="Debit"/>. 0
    /// applied (nothing held) writes nothing and no ledger record. Errors, with nothing written: quantity ≤ 0 → <c>INVALID_QUANTITY</c>;
    /// unknown resource → <c>UNKNOWN_ITEM</c>. Works on a retired resource. A non-zero amount is written exactly like <see cref="Debit"/>
    /// of that amount.
    /// </summary>
    /// <exception cref="InvalidOperationException">The stored balance is negative (only after a hand edit; 027 review r1 m3).</exception>
    public static EconomyChange DebitUpTo(ICommandContext context, ResourceCatalog catalog, string resource, long quantity, LedgerSource source)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        if (quantity <= 0)
        {
            return EconomyChange.Refused(EconomyErrors.InvalidQuantity, Balance(context, catalog, resource));
        }

        if (catalog.Find(resource) is not { } definition)
        {
            return EconomyChange.Refused(EconomyErrors.UnknownItem, 0);
        }

        var balance = ClampBase(context, catalog, resource);
        var applied = Math.Min(quantity, balance);
        return Change(context, catalog, definition, -applied, balance - applied, source);
    }

    /// <summary>
    /// The balance a clamped operation starts from (027 review r1 m3). Every operation keeps balances at 0 or more, so a negative one was
    /// written by hand; the clamp would turn it into the opposite change (a debit that credits), so the command fails with nothing written.
    /// </summary>
    /// <exception cref="InvalidOperationException">The stored balance is negative (named in the message; the runner answers INTERNAL).</exception>
    private static long ClampBase(ICommandContext context, ResourceCatalog catalog, string resource)
    {
        var balance = Balance(context, catalog, resource);
        return balance >= 0
            ? balance
            : throw new InvalidOperationException(
                $"negative stored balance of '{resource}' ({balance.ToString(CultureInfo.InvariantCulture)}); nothing is written. Fix: correct the stored balance by hand (slice 027).");
    }

    /// <summary>
    /// Current amount of a resource in the command's view, hidden or not (<see cref="WalletState.BalanceOf"/>,
    /// <see cref="InventoryState.QuantityOf"/>); 0 for a resource missing from the catalog.
    /// </summary>
    public static long Balance(ICommandContext context, ResourceCatalog catalog, string resource) =>
        EconomyAggregates.For(catalog, resource) switch
        {
            EconomyAggregates.Wallet => context.Get<WalletState>(EconomyAggregates.Wallet).BalanceOf(resource),
            EconomyAggregates.Inventory => context.Get<InventoryState>(EconomyAggregates.Inventory).QuantityOf(resource),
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
    /// resource missing from <paramref name="catalog"/>, a retired resource (slice 027) or a quantity of 0 or less (<see cref="Grant"/>
    /// would refuse them). Writes nothing: call it before the first <see cref="Grant"/> of an all-or-nothing set of grants.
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
            if (catalog.Find(resource) is not { Retired: false } definition
                || Next(Balance(context, catalog, resource), total, definition, out _) is not null)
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

        if (delta > 0 && definition.Retired)
        {
            return EconomyErrors.ResourceRetired;
        }

        if (Next(Balance(context, catalog, resource), delta, definition, out var next) is { } error)
        {
            return error;
        }

        Write(context, catalog, definition, delta, next, source);
        return null;
    }

    /// <summary>The write of a clamped operation: nothing for 0 applied, else exactly what <see cref="Apply"/> writes.</summary>
    private static EconomyChange Change(
        ICommandContext context, ResourceCatalog catalog, ResourceDefinition definition, long delta, long balanceAfter, LedgerSource source)
    {
        if (delta != 0)
        {
            Write(context, catalog, definition, delta, balanceAfter, source);
        }

        return new EconomyChange(null, Math.Abs(delta), balanceAfter);
    }

    /// <summary>
    /// Writes the new balance, placed by the resource's ClientVisible flag with the aggregate normalized (slice 027 FR-013), and its
    /// ledger record unless the resource says <c>"ledger": false</c> (FR-020).
    /// </summary>
    private static void Write(ICommandContext context, ResourceCatalog catalog, ResourceDefinition definition, long delta, long next, LedgerSource source)
    {
        var resource = definition.Id;
        if (definition.Kind == ResourceKind.Currency)
        {
            context.Set(EconomyAggregates.Wallet, EconomyStates.With(context.Get<WalletState>(EconomyAggregates.Wallet), catalog, definition, next));
        }
        else
        {
            context.Set(EconomyAggregates.Inventory, EconomyStates.With(context.Get<InventoryState>(EconomyAggregates.Inventory), catalog, definition, next));
        }

        if (definition.Ledger)
        {
            context.AddAnalyticsEvent(EconomyAnalytics.Ledger, EconomyAnalytics.Fields(source, resource, delta, next));
        }
    }

    /// <summary>
    /// The one balance rule of <see cref="Apply"/> and <see cref="Fits"/>: overflow, below zero, or — for a positive delta only — above
    /// maxQuantity (slice 027 FR-024: a debit is never refused for the cap).
    /// </summary>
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

        return delta > 0 && next > definition.MaxQuantity ? EconomyErrors.QuantityLimitExceeded : null;
    }
}
