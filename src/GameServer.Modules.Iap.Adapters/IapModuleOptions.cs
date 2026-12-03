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

    private static readonly string[] PurchaseTouches = [.. IapPurchaseHandler.Descriptor.Touches];

    private readonly List<string> _googleJsonKeys = [];

    /// <summary>The aliases of the service account JSON, in the order they are read.</summary>
    public IReadOnlyList<string> GoogleServiceAccountJsonKeyAliases => _googleJsonKeys;

    /// <summary>The game's grant resolver of <c>iap.purchase</c>; null keeps the catalog grants.</summary>
    public Type? GrantResolverType { get; private set; }

    /// <summary>The aggregates the grant resolver reads (the Reads of <c>iap.purchase</c>).</summary>
    public IReadOnlyList<string> GrantResolverReads { get; private set; } = [];

    /// <summary>
    /// The game's rule for what a purchase grants (slice 023 FR-041): <typeparamref name="TResolver"/> is created from DI for every
    /// <c>iap.purchase</c> attempt (registered transient by the module) and may read <paramref name="reads"/> besides <c>wallet</c>,
    /// <c>inventory</c> and <c>iap</c>; an unknown aggregate fails the start like any command's Reads. One resolver per deployment.
    /// </summary>
    /// <exception cref="ArgumentException">A resolver is already set, or a read is empty, repeated or already touched by the command.</exception>
    public IapModuleOptions UseGrantResolver<TResolver>(IEnumerable<string>? reads = null)
        where TResolver : class, IIapGrantResolver
    {
        if (GrantResolverType is not null)
        {
            throw new ArgumentException(
                $"The IAP grant resolver is already {GrantResolverType.FullName}; a deployment has one (UseGrantResolver called twice).",
                nameof(TResolver));
        }

        List<string> declared = [];
        foreach (var read in reads ?? [])
        {
            if (string.IsNullOrWhiteSpace(read))
            {
                throw new ArgumentException("An aggregate id read by the grant resolver must not be empty.", nameof(reads));
            }

            if (PurchaseTouches.Contains(read, StringComparer.Ordinal))
            {
                throw new ArgumentException($"'{read}' is touched by iap.purchase and readable already; do not declare it as a read.", nameof(reads));
            }

            if (declared.Contains(read, StringComparer.Ordinal))
            {
                throw new ArgumentException($"The aggregate '{read}' is declared twice.", nameof(reads));
            }

            declared.Add(read);
        }

        GrantResolverType = typeof(TResolver);
        GrantResolverReads = declared;
        return this;
    }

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
