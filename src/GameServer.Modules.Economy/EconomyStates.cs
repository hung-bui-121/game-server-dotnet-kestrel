namespace GameServer.Modules.Economy;

/// <summary>
/// The one writer of <see cref="WalletState"/> / <see cref="InventoryState"/> values (slice 027 FR-011, FR-013): sets the new balance of
/// the changed resource in the member its <see cref="ResourceDefinition.ClientVisible"/> flag names (0 removes the key from both members)
/// and normalizes the aggregate — every catalog key found in the wrong member is moved, merged, to the member its flag names. A key
/// missing from the catalog is never moved. Normalization changes no balance and writes no ledger record. An aggregate that needs no
/// move is written exactly as before slice 027: one copy of the member that holds the resource, the other member kept as it is.
/// </summary>
internal static class EconomyStates
{
    private static readonly IReadOnlyDictionary<string, long> Empty = new Dictionary<string, long>(StringComparer.Ordinal);

    /// <summary><paramref name="wallet"/> with <paramref name="value"/> for <paramref name="definition"/> (a currency of <paramref name="catalog"/>).</summary>
    public static WalletState With(WalletState wallet, ResourceCatalog catalog, ResourceDefinition definition, long value)
    {
        var (visible, hidden) = Place(wallet.Balances, wallet.HiddenBalances, catalog, definition, value);
        return wallet with { Balances = visible, HiddenBalances = hidden };
    }

    /// <summary><paramref name="inventory"/> with <paramref name="value"/> for <paramref name="definition"/> (an item of <paramref name="catalog"/>).</summary>
    public static InventoryState With(InventoryState inventory, ResourceCatalog catalog, ResourceDefinition definition, long value)
    {
        var (visible, hidden) = Place(inventory.Items, inventory.HiddenItems, catalog, definition, value);
        return inventory with { Items = visible, HiddenItems = hidden };
    }

    private static (IReadOnlyDictionary<string, long> Visible, IReadOnlyDictionary<string, long>? Hidden) Place(
        IReadOnlyDictionary<string, long> visible,
        IReadOnlyDictionary<string, long>? hidden,
        ResourceCatalog catalog,
        ResourceDefinition definition,
        long value)
    {
        var resource = definition.Id;
        var resourceIsHidden = !definition.ClientVisible;
        if (!NeedsMove(visible, hidden, catalog))
        {
            // The pre-027 write: copy the member that holds the resource, keep the other one.
            return resourceIsHidden
                ? (visible, NullWhenEmpty(Set(hidden ?? Empty, resource, value)))
                : (Set(visible, resource, value), hidden);
        }

        var newVisible = new Dictionary<string, long>(visible, StringComparer.Ordinal);
        var newHidden = new Dictionary<string, long>(hidden ?? Empty, StringComparer.Ordinal);
        MoveMisplaced(newVisible, newHidden, catalog, hide: true);
        MoveMisplaced(newHidden, newVisible, catalog, hide: false);
        newVisible.Remove(resource);
        newHidden.Remove(resource);
        if (value != 0)
        {
            (resourceIsHidden ? newHidden : newVisible)[resource] = value;
        }

        return (newVisible, NullWhenEmpty(newHidden));
    }

    /// <summary>True when a catalog key sits in the member its flag does not name (a flag flip, a hand edit, a key in both members).</summary>
    private static bool NeedsMove(IReadOnlyDictionary<string, long> visible, IReadOnlyDictionary<string, long>? hidden, ResourceCatalog catalog)
    {
        foreach (var key in visible.Keys)
        {
            if (catalog.Find(key) is { ClientVisible: false })
            {
                return true;
            }
        }

        if (hidden is null)
        {
            return false;
        }

        foreach (var key in hidden.Keys)
        {
            if (catalog.Find(key) is { ClientVisible: true })
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Moves every catalog key of <paramref name="from"/> whose flag names the other member into <paramref name="to"/>: hidden resources
    /// when <paramref name="hide"/>, visible ones otherwise. A key in both members is merged.
    /// </summary>
    /// <exception cref="InvalidOperationException">A merge adds up past <see cref="long.MaxValue"/> (named in the message).</exception>
    private static void MoveMisplaced(Dictionary<string, long> from, Dictionary<string, long> to, ResourceCatalog catalog, bool hide)
    {
        List<string>? misplaced = null;
        foreach (var key in from.Keys)
        {
            // hide: a visible member holding a hidden resource; otherwise a hidden member holding a visible one.
            if (catalog.Find(key) is { } definition && definition.ClientVisible != hide)
            {
                (misplaced ??= []).Add(key);
            }
        }

        foreach (var key in misplaced ?? [])
        {
            var moved = from[key];
            from.Remove(key);
            try
            {
                to[key] = checked(to.GetValueOrDefault(key) + moved);
            }
            catch (OverflowException ex)
            {
                throw new InvalidOperationException(
                    $"Resource '{key}' is held in both the visible and the hidden member and the two balances add up past {long.MaxValue}; " +
                    "nothing is written. Fix: correct the stored balance by hand (slice 027).",
                    ex);
            }
        }
    }

    private static Dictionary<string, long> Set(IReadOnlyDictionary<string, long> current, string key, long value)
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

    private static Dictionary<string, long>? NullWhenEmpty(Dictionary<string, long> values) => values.Count == 0 ? null : values;
}
