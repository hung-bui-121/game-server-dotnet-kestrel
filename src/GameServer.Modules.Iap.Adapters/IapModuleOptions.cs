namespace GameServer.Modules.Iap;

/// <summary>
/// Host options of <see cref="IapModule"/> (<c>new IapModule(o =&gt; …)</c>, slice 023 FR-032). They are code, not configuration:
/// they say which configuration keys the deployment uses, so the startup lines name the keys it can actually set.
/// </summary>
public sealed class IapModuleOptions
{
    private static readonly string[] GoogleKeys =
    [
        GoogleServiceAccountSource.JsonKey,
        GoogleServiceAccountSource.JsonFileKey,
        GoogleServiceAccountSource.EmailKey,
        GoogleServiceAccountSource.PrivateKeyKey,
    ];

    private readonly List<string> _googleJsonKeys = [];

    /// <summary>The aliases of the service account JSON, in the order they are read.</summary>
    public IReadOnlyList<string> GoogleServiceAccountJsonKeyAliases => _googleJsonKeys;

    /// <summary>
    /// Extra configuration keys holding the Google service account key file (its JSON text or base64), read in order before
    /// <c>Iap:Google:ServiceAccountJson</c>. A root key such as <c>IAP_GOOGLE_SERVICEACCOUNTJSONBASE64</c> is its own environment
    /// variable. Setting any of them is "the JSON way"; setting two keys of any way fails the start (FR-031). Each alias also gets the
    /// OPS-08 file check outside Development/Test (FR-036).
    /// </summary>
    /// <exception cref="ArgumentException">A key is empty, repeated, or one of the module's own <c>Iap:Google</c> keys.</exception>
    public IapModuleOptions GoogleServiceAccountJsonKeys(params string[] configurationKeys)
    {
        ArgumentNullException.ThrowIfNull(configurationKeys);
        foreach (var key in configurationKeys)
        {
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new ArgumentException("A service account JSON key alias must not be empty.", nameof(configurationKeys));
            }

            if (GoogleKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"'{key}' is a key of the IAP module itself, not an alias.", nameof(configurationKeys));
            }

            // Configuration keys are case-insensitive: two spellings of one key would be one value counted twice.
            if (_googleJsonKeys.Contains(key, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"The service account JSON key alias '{key}' is declared twice.", nameof(configurationKeys));
            }

            _googleJsonKeys.Add(key);
        }

        return this;
    }
}
