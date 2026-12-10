using GameServer.Platform;

namespace GameServer.Modules.Iap;

/// <summary>IAP settings (section <c>Iap</c>). Secrets (Google service account key) come from the secret provider (OPS-08).</summary>
public sealed class IapOptions
{
    public const string SectionName = "Iap";

    /// <summary>
    /// Use <see cref="FakeStoreReceiptVerifier"/> for both stores (Development/CI). Allowed only in Development/Test.
    /// Defaults to true there and false elsewhere.
    /// </summary>
    public bool? UseFakeVerifier { get; set; }

    /// <summary>
    /// Where the fake verifiers may serve: <see cref="GameServerOptions.AllowsDevelopmentTools"/> (Development/Test). Never widened by
    /// <c>GameServer:Staging:AllowCheatModule</c> (slice 021): Staging always verifies with the stores.
    /// </summary>
    public static bool AllowsFakeVerifier(GameServerOptions gameServer)
    {
        ArgumentNullException.ThrowIfNull(gameServer);
        return gameServer.AllowsDevelopmentTools;
    }

    /// <summary>
    /// The one fake/real rule of the module (slice 023 FR-037): <see cref="UseFakeVerifier"/> when set, else
    /// <see cref="AllowsFakeVerifier"/>. The startup validator and <see cref="IStoreReceiptVerifiers"/> both call it; a fake answer
    /// outside <see cref="AllowsFakeVerifier"/> fails the start.
    /// </summary>
    public bool UsesFakeVerifier(GameServerOptions gameServer) => UsesFakeVerifier(UseFakeVerifier, gameServer);

    /// <summary>
    /// The same rule for host code that runs before options are bound (slice 024, FG-045 rest): <paramref name="useFakeVerifier"/> (the
    /// raw <c>Iap:UseFakeVerifier</c> value) when set, else <see cref="AllowsFakeVerifier"/>.
    /// </summary>
    public static bool UsesFakeVerifier(bool? useFakeVerifier, GameServerOptions gameServer) => useFakeVerifier ?? AllowsFakeVerifier(gameServer);

    public AppleOptions Apple { get; set; } = new();

    public GoogleOptions Google { get; set; } = new();

    /// <summary>Timeout of one store call (outbound HTTP, PERF-03).</summary>
    public int StoreTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// Receipt verifications one player may start per minute through <see cref="IapVerification"/>: <c>POST /api/v1/iap/purchase</c> and
    /// every game route that verifies with it, on one budget (<see cref="MinVerifyPerPlayerPerMinute"/> to
    /// <see cref="MaxVerifyPerPlayerPerMinute"/>): above it the route answers <c>RATE_LIMITED</c> (429, <c>retry_after_ms</c>) before
    /// the store is called and before any transaction, so one player cannot spend the deployment's store API quota. Enforced in
    /// 30-second windows of half the limit (rounded up, at least 1), so <c>retry_after_ms</c> never exceeds 30 000. Counted per instance
    /// (budget = limit × instances) and only for a store whose verification calls out (Google; not Apple's local check, not the fake
    /// verifiers); a request id whose purchase already committed is not counted.
    /// </summary>
    public int VerifyPerPlayerPerMinute { get; set; } = 30;

    /// <summary>Lowest <see cref="VerifyPerPlayerPerMinute"/>.</summary>
    internal const int MinVerifyPerPlayerPerMinute = 1;

    /// <summary>Highest <see cref="VerifyPerPlayerPerMinute"/>.</summary>
    internal const int MaxVerifyPerPlayerPerMinute = 1000;

    /// <summary>
    /// <c>Off</c> (default) or <c>IfPresent</c> (slice 023 FR-053, <see cref="IapAccountBinding"/>; case ignored): refuse a purchase whose
    /// store account token belongs to another player (<see cref="IapAccountToken"/>). The game must set the token when it starts the
    /// purchase for the check to apply. Text, not the enum, so any other value is one startup line instead of a binder exception.
    /// </summary>
    public string AccountBinding { get; set; } = nameof(IapAccountBinding.Off);

    /// <summary>The mode <see cref="AccountBinding"/> names, or null for a value that names none (numbers included).</summary>
    internal static IapAccountBinding? ParseAccountBinding(string? value) =>
        Enum.GetNames<IapAccountBinding>().FirstOrDefault(name => string.Equals(name, value?.Trim(), StringComparison.OrdinalIgnoreCase)) is { } match
            ? Enum.Parse<IapAccountBinding>(match)
            : null;
}

public sealed class AppleOptions
{
    public string BundleId { get; set; } = string.Empty;

    /// <summary>Apple Root CA G3 (DER, base64). Pinned in config; never downloaded at runtime.</summary>
    public string RootCertificateBase64 { get; set; } = string.Empty;

    /// <summary>Apple OIDs on the leaf/intermediate certificates (disable only in tests with self-signed chains).</summary>
    public bool RequireAppleCertificateOids { get; set; } = true;
}

/// <summary>
/// Google Play settings. The service account is set exactly one way (slice 023 FR-031): <see cref="ServiceAccountJson"/> (or a host
/// alias, <see cref="IapModuleOptions.GoogleServiceAccountJsonKeys"/>), <see cref="ServiceAccountJsonFile"/>, or the pair
/// <see cref="ServiceAccountEmail"/> + <see cref="ServiceAccountPrivateKeyPem"/>.
/// </summary>
public sealed class GoogleOptions
{
    public string PackageName { get; set; } = string.Empty;

    /// <summary>
    /// The JSON key file Google Cloud issued for the service account: its text, or its base64 / base64url (whitespace ignored, UTF-8
    /// BOM accepted). A secret (OPS-08). Only <c>client_email</c> and <c>private_key</c> are used; <c>token_uri</c> is ignored
    /// (<see cref="TokenUri"/> is the only source).
    /// </summary>
    public string ServiceAccountJson { get; set; } = string.Empty;

    /// <summary>Path of that key file (a mounted secret), read once at startup.</summary>
    public string ServiceAccountJsonFile { get; set; } = string.Empty;

    public string ServiceAccountEmail { get; set; } = string.Empty;

    /// <summary>PKCS#8 PEM private key of the service account.</summary>
    public string ServiceAccountPrivateKeyPem { get; set; } = string.Empty;

    public string TokenUri { get; set; } = "https://oauth2.googleapis.com/token";

    public string ApiBaseUri { get; set; } = "https://androidpublisher.googleapis.com";
}
