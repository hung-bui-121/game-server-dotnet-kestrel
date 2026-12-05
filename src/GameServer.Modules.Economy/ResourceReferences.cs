using System.Globalization;
using System.Text.Json;
using GameServer.Config;

namespace GameServer.Modules.Economy;

/// <summary>
/// The resources of <c>resources.json</c> as a cross-file rule sees them (IAP grants, game rewards and prices): read leniently,
/// so a reference is checked only against well-formed rows and a fault of <c>resources.json</c> itself is reported once, by the
/// economy rule (spec edge case "a rule reads another module's file"). Nothing is checked when the file is absent.
/// </summary>
public sealed class ResourceReferences
{
    private readonly HashSet<string> _named;
    private readonly Dictionary<string, long> _maxQuantity;
    private readonly HashSet<string> _retired;
    private readonly HashSet<string> _unledgered;

    private ResourceReferences(bool isChecked, HashSet<string> named, Dictionary<string, long> maxQuantity, HashSet<string> retired, HashSet<string> unledgered)
    {
        IsChecked = isChecked;
        _named = named;
        _maxQuantity = maxQuantity;
        _retired = retired;
        _unledgered = unledgered;
    }

    /// <summary>False when <c>resources.json</c> is not in the config: no reference is checked.</summary>
    public bool IsChecked { get; }

    public static ResourceReferences Read(ConfigContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var named = new HashSet<string>(StringComparer.Ordinal);
        var maxQuantity = new Dictionary<string, long>(StringComparer.Ordinal);
        var retired = new HashSet<string>(StringComparer.Ordinal);
        var unledgered = new HashSet<string>(StringComparer.Ordinal);
        if (!context.Config.HasFile(ResourceCatalog.ConfigFile))
        {
            return new ResourceReferences(false, named, maxQuantity, retired, unledgered);
        }

        var root = context.Json(ResourceCatalog.ConfigFile);
        if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty("resources", out var rows) && rows.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String)
                {
                    continue;
                }

                var name = id.GetString()!;

                // Exact flag names: a flag in another case or a non-boolean one is reported by the economy rule (027 review r1 M1) and
                // counts as absent here.
                if (named.Add(name))
                {
                    if (row.TryGetProperty("retired", out var flag) && flag.ValueKind == JsonValueKind.True)
                    {
                        retired.Add(name);
                    }

                    if (row.TryGetProperty("ledger", out var ledger) && ledger.ValueKind == JsonValueKind.False)
                    {
                        unledgered.Add(name);
                    }
                }

                if (row.TryGetProperty("maxQuantity", out var max) && max.ValueKind == JsonValueKind.Number && max.TryGetInt64(out var value) && value >= 1)
                {
                    // A repeated id is reported by the economy rule; the first row counts here.
                    maxQuantity.TryAdd(name, value);
                }
            }
        }

        return new ResourceReferences(true, named, maxQuantity, retired, unledgered);
    }

    /// <summary>
    /// True when the first well-formed row of <paramref name="resource"/> says <c>"retired": true</c> (slice 027 FR-004): a grant of it is
    /// refused at runtime (<c>RESOURCE_RETIRED</c>), so a rule refuses the grant tables naming it.
    /// </summary>
    public bool IsRetired(string resource) => _retired.Contains(resource);

    /// <summary>
    /// True when the first well-formed row of <paramref name="resource"/> says <c>"ledger": false</c> (027 review r1 m2): its changes write
    /// no <c>ledger</c> record, so a rule refuses it where a player pays for it (<c>iap.json</c> grants).
    /// </summary>
    public bool IsUnledgered(string resource) => _unledgered.Contains(resource);

    /// <summary>
    /// The maxQuantity of <paramref name="resource"/> from a well-formed row; false when the resource is not defined, its row has no
    /// usable maxQuantity, or <c>resources.json</c> is absent. Lets a rule check the total of several lines of one resource.
    /// </summary>
    public bool TryGetMaxQuantity(string resource, out long maxQuantity) => _maxQuantity.TryGetValue(resource, out maxQuantity);

    /// <summary>
    /// Checks <c>resource</c> and <paramref name="quantityProperty"/> of one line (a grant, reward or price): the resource must be
    /// defined; the quantity is an integer of at least 1, and at most the resource's maxQuantity when <paramref name="capAtMaxQuantity"/>.
    /// With <paramref name="retiredFix"/> (a grant line, slice 027 FR-004) a retired resource is an error with that fix; a price or debit
    /// line passes nothing (a retired resource can still be spent).
    /// </summary>
    public void CheckLine(
        JsonElement line,
        string quantityProperty,
        ConfigLocation at,
        ConfigProblems problems,
        bool capAtMaxQuantity,
        string fix,
        string unknownFix,
        string? retiredFix = null)
    {
        ArgumentNullException.ThrowIfNull(problems);
        var resource = ConfigJson.RequiredString(line, "resource", at, problems, fix: fix);
        if (resource is not null && IsChecked && !_named.Contains(resource))
        {
            problems.Error(at, $"resource '{resource}' is not defined in resources.json", unknownFix);
        }
        else if (resource is not null && retiredFix is not null && _retired.Contains(resource))
        {
            problems.Error(at, $"resource '{resource}' is retired in resources.json", retiredFix);
        }

        if (!capAtMaxQuantity || resource is null || !_maxQuantity.TryGetValue(resource, out var max))
        {
            ConfigJson.RequiredInteger(line, quantityProperty, at, problems, min: 1, fix: fix);
            return;
        }

        if (!line.TryGetProperty(quantityProperty, out var quantity) || quantity.ValueKind == JsonValueKind.Null)
        {
            // Missing or null: the shared wording.
            ConfigJson.RequiredInteger(line, quantityProperty, at, problems, min: 1, max: max, fix: fix);
        }
        else if (!(quantity.ValueKind == JsonValueKind.Number && quantity.TryGetInt64(out var value) && value >= 1 && value <= max))
        {
            problems.Error(
                at,
                $"'{quantityProperty}' must be an integer from 1 to {max.ToString(CultureInfo.InvariantCulture)} (maxQuantity of '{resource}'), found {Quote(quantity)}",
                fix);
        }
    }

    private static string Quote(JsonElement value) =>
        value.ValueKind is JsonValueKind.Object or JsonValueKind.Array ? value.ValueKind.ToString().ToLowerInvariant() : value.GetRawText();
}
