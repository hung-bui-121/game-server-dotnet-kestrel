using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

/// <summary>
/// What the client may see of IAP grants (027 review r1 M2): never a resource the catalog marks <c>"clientVisible": false</c>. Used for the
/// results of <c>iap.purchase</c> and <c>iap.deliver_parked</c> and, as the client state filter of section <c>iap</c>, for the grants of
/// the parked entries. The stored entries keep every grant: delivery grants what was paid for.
/// </summary>
public static class IapClientViews
{
    /// <summary><paramref name="grants"/> without the hidden resources; the same list when it names none.</summary>
    public static IReadOnlyList<IapGrant> Grants(IReadOnlyList<IapGrant> grants, ResourceCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(grants);
        ArgumentNullException.ThrowIfNull(catalog);
        foreach (var grant in grants)
        {
            if (EconomyClientViews.IsHidden(catalog, grant.Resource))
            {
                return [.. grants.Where(g => !EconomyClientViews.IsHidden(catalog, g.Resource))];
            }
        }

        return grants;
    }

    /// <summary><paramref name="state"/> with the hidden grants left out of every parked entry; the same instance when none names one.</summary>
    public static IapState State(IapState state, ResourceCatalog catalog)
    {
        ArgumentNullException.ThrowIfNull(state);
        List<ParkedPurchase>? parked = null;
        for (var i = 0; i < state.Parked.Count; i++)
        {
            var entry = state.Parked[i];
            var visible = Grants(entry.Grants, catalog);
            if (!ReferenceEquals(visible, entry.Grants))
            {
                parked ??= [.. state.Parked];
                parked[i] = entry with { Grants = visible };
            }
        }

        return parked is null ? state : state with { Parked = parked };
    }
}
