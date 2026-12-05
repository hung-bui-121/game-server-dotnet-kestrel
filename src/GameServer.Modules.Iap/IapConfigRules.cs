using System.Globalization;
using System.Text.Json;
using GameServer.Config;
using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

/// <summary>Content rule of <c>iap.json</c> (FR-016, data-model §2.2): checked at every start, before traffic (FG-018).</summary>
public static class IapConfigRules
{
    /// <summary>Longest store product id accepted in a key (Google Play and App Store ids are shorter).</summary>
    public const int MaxProductIdLength = 128;

    private const string GrantFix = "correct the grant (IAP-01)";
    private const string RetiredFix = "grant a resource that is not retired, or set \"retired\": false (ECO-07, IAP-01, FG-056)";
    private const string UnledgeredFix = "grant a resource that keeps its ledger, or remove \"ledger\": false (ECO-06, IAP-01, FG-049)";

    private static readonly string[] Stores = ["google", "apple"];

    /// <summary>
    /// Rule <c>iap.products</c>: <c>"{store}:{productId}"</c> keys, non-empty grants, each naming a resource of
    /// <c>resources.json</c> (well-formed rows only; not retired, slice 027 FR-040; not <c>"ledger": false</c>, 027 review r1 m2: what a
    /// player paid for keeps its ledger record) with a quantity from 1 to that resource's
    /// maxQuantity, and the quantities of one resource in a product adding up to at most its maxQuantity (review r1 M1: more could
    /// never be delivered, not even parked).
    /// </summary>
    public static ConfigRule Products { get; } = new("iap.products", CheckProducts);

    private static void CheckProducts(ConfigContext context)
    {
        var problems = context.Problems;
        if (!ConfigJson.TryGetObject(context.Json(IapCatalog.ConfigFile), "products", ConfigLocation.WholeFile, problems, out var products, "map \"{store}:{productId}\" keys to products (IAP-01)"))
        {
            return;
        }

        var resources = ResourceReferences.Read(context);
        foreach (var product in products.EnumerateObject())
        {
            var at = ConfigLocation.Key(product.Name);
            if (!IsValidKey(product.Name))
            {
                problems.Error(
                    at,
                    "the key must be \"google:{productId}\" or \"apple:{productId}\" with a product id of 1 to 128 characters",
                    "correct the key (IAP-01)");
            }

            CheckGrants(product, at, problems, resources);
        }
    }

    private static void CheckGrants(JsonProperty product, ConfigLocation at, ConfigProblems problems, ResourceReferences resources)
    {
        if (product.Value.ValueKind != JsonValueKind.Object)
        {
            problems.Error(at, $"the product must be an object, found {Kind(product.Value)}", "write each product as an object with \"grants\" (IAP-01)");
            return;
        }

        if (!product.Value.TryGetProperty("grants", out var grants) || grants.ValueKind != JsonValueKind.Array || grants.GetArrayLength() == 0)
        {
            problems.Error(at, "'grants' must be a non-empty array", "list what the product grants (IAP-01)");
            return;
        }

        var index = 0;
        var totals = new Dictionary<string, Int128>(StringComparer.Ordinal);
        foreach (var grant in grants.EnumerateArray())
        {
            var grantAt = ConfigLocation.Path(ConfigJson.PathOf("products", product.Name, "grants", index++));
            if (grant.ValueKind != JsonValueKind.Object)
            {
                problems.Error(grantAt, $"the grant must be an object, found {Kind(grant)}", GrantFix);
                continue;
            }

            resources.CheckLine(
                grant, "quantity", grantAt, problems, capAtMaxQuantity: true, GrantFix, "add it to resources.json or correct the grant (ECO-07, IAP-01)",
                RetiredFix);
            if (grant.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.String && resources.IsUnledgered(resource.GetString()!))
            {
                problems.Error(grantAt, $"resource '{resource.GetString()}' has \"ledger\": false in resources.json, and a paid grant keeps its ledger record", UnledgeredFix);
            }

            AddToTotal(grant, resources, totals);
        }

        foreach (var (resource, total) in totals)
        {
            if (resources.TryGetMaxQuantity(resource, out var max) && total > max)
            {
                problems.Error(
                    at,
                    $"the grants of '{resource}' add up to {total.ToString(CultureInfo.InvariantCulture)}, more than its maxQuantity " +
                    $"{max.ToString(CultureInfo.InvariantCulture)}: the purchase could never be delivered",
                    "merge or lower the grants of that resource, or raise its maxQuantity (IAP-01)");
            }
        }
    }

    /// <summary>Adds a line whose own quantity is valid (1..maxQuantity) to its resource's total; a faulty line is reported by CheckLine.</summary>
    private static void AddToTotal(JsonElement grant, ResourceReferences resources, Dictionary<string, Int128> totals)
    {
        if (grant.TryGetProperty("resource", out var resource) && resource.ValueKind == JsonValueKind.String
            && resource.GetString() is { } name && resources.TryGetMaxQuantity(name, out var max)
            && grant.TryGetProperty("quantity", out var quantity) && quantity.ValueKind == JsonValueKind.Number
            && quantity.TryGetInt64(out var value) && value >= 1 && value <= max)
        {
            // Int128: a total past long.MaxValue stays exact and is over any maxQuantity, long.MaxValue included (review r2 n1).
            totals[name] = totals.GetValueOrDefault(name) + value;
        }
    }

    /// <summary>
    /// A product key of <c>iap.json</c>: <c>google</c> or <c>apple</c>, a colon, a product id of 1..<see cref="MaxProductIdLength"/> characters. Also the
    /// rule of the self-granting resolver's products (slice 024 FR-050).
    /// </summary>
    public static bool IsValidKey(string key)
    {
        ArgumentNullException.ThrowIfNull(key);
        var colon = key.IndexOf(':', StringComparison.Ordinal);
        if (colon < 0)
        {
            return false;
        }

        var productId = key.Length - colon - 1;
        return Stores.Contains(key[..colon], StringComparer.Ordinal) && productId is >= 1 and <= MaxProductIdLength;
    }

    private static string Kind(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.True or JsonValueKind.False => "boolean",
        _ => value.ValueKind.ToString().ToLowerInvariant(),
    };
}
