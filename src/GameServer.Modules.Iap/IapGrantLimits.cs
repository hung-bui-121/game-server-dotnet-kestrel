using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

/// <summary>A resource whose grants add up to more than its maxQuantity: the grants cannot fit even from a zero balance.</summary>
internal sealed record IapGrantOverCap(string Resource, long Total, long MaxQuantity);

/// <summary>
/// Whether a grant list could ever be applied (review r1 M1): <see cref="EconomyOperations.Fits"/> adds the quantities of one
/// resource before it compares them with the balance, so grants of one resource adding up to more than its maxQuantity never fit,
/// whatever the player holds. Such a purchase must not be parked (it could never be delivered).
/// </summary>
internal static class IapGrantLimits
{
    /// <summary>
    /// The first resource, in grant order, whose quantities add up to more than its maxQuantity (a total past <c>long.MaxValue</c>
    /// included); null when every total fits from zero. Grants naming a resource missing from <paramref name="resources"/> are skipped
    /// (reported by the caller).
    /// </summary>
    public static IapGrantOverCap? OverCap(IReadOnlyList<IapGrant> grants, ResourceCatalog resources)
    {
        var totals = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var grant in grants)
        {
            if (resources.Find(grant.Resource) is not { } definition)
            {
                continue;
            }

            var sum = totals.GetValueOrDefault(grant.Resource);

            // A total past long.MaxValue is over the cap even when the cap is long.MaxValue (EconomyOperations.Fits says the same);
            // Total then reports long.MaxValue, the largest value it can hold (review r2 n1).
            if (grant.Quantity > long.MaxValue - sum)
            {
                return new IapGrantOverCap(grant.Resource, long.MaxValue, definition.MaxQuantity);
            }

            sum += grant.Quantity;
            totals[grant.Resource] = sum;
            if (sum > definition.MaxQuantity)
            {
                return new IapGrantOverCap(grant.Resource, sum, definition.MaxQuantity);
            }
        }

        return null;
    }
}
