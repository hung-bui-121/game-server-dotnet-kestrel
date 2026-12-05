namespace GameServer.Modules.Economy;

/// <summary>
/// What the client may see of the economy aggregates (027 review r1 M2): only the resources the catalog does not mark
/// <c>"clientVisible": false</c>, wherever they are stored. A key sits in the visible member of a hidden resource after a
/// <c>clientVisible</c> flip until the next economy write of that player (normalization, FR-013); the view drops it meanwhile, so the flip
/// takes effect on the wire at once. A key missing from the catalog stays visible (it is never moved either). The economy module registers
/// these views as client state filters: every section payload and every other-player query read goes through them.
/// </summary>
public static class EconomyClientViews
{
    /// <summary>True when the catalog marks <paramref name="resource"/> hidden; false for a visible resource or one missing from the catalog.</summary>
    public static bool IsHidden(ResourceCatalog catalog, string resource)
    {
        ArgumentNullException.ThrowIfNull(catalog);
        return catalog.Find(resource) is { ClientVisible: false };
    }

    /// <summary>
    /// <paramref name="wallet"/> without <see cref="WalletState.HiddenBalances"/> and without the hidden resources still in
    /// <see cref="WalletState.Balances"/>; the same instance when there is nothing to drop (the payload of a wallet without hidden resources
    /// is unchanged).
    /// </summary>
    public static WalletState Wallet(WalletState wallet, ResourceCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(wallet);
        var visible = Visible(wallet.Balances, catalog);
        return visible is null && wallet.HiddenBalances is null ? wallet : wallet with { Balances = visible ?? wallet.Balances, HiddenBalances = null };
    }

    /// <summary>
    /// <paramref name="inventory"/> without <see cref="InventoryState.HiddenItems"/> and without the hidden resources still in
    /// <see cref="InventoryState.Items"/>; the same instance when there is nothing to drop.
    /// </summary>
    public static InventoryState Inventory(InventoryState inventory, ResourceCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(inventory);
        var visible = Visible(inventory.Items, catalog);
        return visible is null && inventory.HiddenItems is null ? inventory : inventory with { Items = visible ?? inventory.Items, HiddenItems = null };
    }

    /// <summary>A copy of <paramref name="values"/> without the hidden resources; null when it holds none (nothing to copy).</summary>
    private static Dictionary<string, long>? Visible(IReadOnlyDictionary<string, long> values, ResourceCatalog catalog)
    {
        Dictionary<string, long>? copy = null;
        foreach (var key in values.Keys)
        {
            if (IsHidden(catalog, key))
            {
                copy ??= new Dictionary<string, long>(values, StringComparer.Ordinal);
                copy.Remove(key);
            }
        }

        return copy;
    }
}
