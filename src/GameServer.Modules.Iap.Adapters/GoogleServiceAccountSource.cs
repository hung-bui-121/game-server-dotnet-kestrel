using Microsoft.Extensions.Configuration;

namespace GameServer.Modules.Iap;

/// <summary>The service account, or the one startup line (without the <c>[module iap]</c> prefix) saying why there is none.</summary>
internal sealed record GoogleServiceAccountResolution(GoogleServiceAccount? Account, string? Problem);

/// <summary>
/// Where the Google verifier's service account comes from (slice 023 FR-030..FR-033). Exactly one way may be set: the key file JSON
/// (a host alias of <see cref="IapModuleOptions.GoogleServiceAccountJsonKeys"/>, then <c>Iap:Google:ServiceAccountJson</c>), the
/// key file path (<c>Iap:Google:ServiceAccountJsonFile</c>), or the pair <c>Iap:Google:ServiceAccountEmail</c> +
/// <c>Iap:Google:ServiceAccountPrivateKeyPem</c>. Two keys of the JSON way set together count as two ways. The result is kept for the
/// options instance it was made from, so the startup validator and the verifier share one read of the key file.
/// </summary>
internal sealed class GoogleServiceAccountSource
{
    public const string JsonKey = "Iap:Google:ServiceAccountJson";
    public const string JsonFileKey = "Iap:Google:ServiceAccountJsonFile";
    public const string EmailKey = "Iap:Google:ServiceAccountEmail";
    public const string PrivateKeyKey = "Iap:Google:ServiceAccountPrivateKeyPem";

    private readonly IConfiguration? _configuration;
    private readonly IReadOnlyList<string> _aliases;
    private readonly Lock _gate = new();
    private (GoogleOptions Options, GoogleServiceAccountResolution Resolution)? _last;

    /// <param name="configuration">Read for the aliases only; null when there are none.</param>
    /// <param name="aliases">Host keys of the JSON way, read in order before <see cref="JsonKey"/>.</param>
    public GoogleServiceAccountSource(IConfiguration? configuration, IReadOnlyList<string> aliases)
    {
        ArgumentNullException.ThrowIfNull(aliases);
        if (aliases.Count > 0 && configuration is null)
        {
            throw new ArgumentException("The aliases of the service account JSON are read from the configuration.", nameof(configuration));
        }

        _configuration = configuration;
        _aliases = aliases;
    }

    /// <summary>Every key of the JSON way, aliases first.</summary>
    public IReadOnlyList<string> JsonKeys => [.. _aliases, JsonKey];

    /// <summary>The configuration key as an environment variable: <c>:</c> → <c>__</c> (a root key is its own spelling).</summary>
    public static string EnvironmentVariable(string key) => key.Replace(":", "__", StringComparison.Ordinal);

    /// <summary>Resolves the service account of <paramref name="google"/>; the same options instance gets the same answer.</summary>
    public GoogleServiceAccountResolution Resolve(GoogleOptions google)
    {
        ArgumentNullException.ThrowIfNull(google);
        lock (_gate)
        {
            if (_last is { } last && ReferenceEquals(last.Options, google))
            {
                return last.Resolution;
            }

            var resolution = Compute(google);
            _last = (google, resolution);
            return resolution;
        }
    }

    private GoogleServiceAccountResolution Compute(GoogleOptions google)
    {
        var json = new List<(string Key, string Value)>();
        foreach (var alias in _aliases)
        {
            if (_configuration![alias] is { } value && !string.IsNullOrWhiteSpace(value))
            {
                json.Add((alias, value));
            }
        }

        if (!string.IsNullOrWhiteSpace(google.ServiceAccountJson))
        {
            json.Add((JsonKey, google.ServiceAccountJson));
        }

        var file = !string.IsNullOrWhiteSpace(google.ServiceAccountJsonFile);
        var email = !string.IsNullOrWhiteSpace(google.ServiceAccountEmail);
        var privateKey = !string.IsNullOrWhiteSpace(google.ServiceAccountPrivateKeyPem);
        var ways = json.Count + (file ? 1 : 0) + (email || privateKey ? 1 : 0);
        if (ways == 0)
        {
            return Fail(NotSet());
        }

        if (ways > 1)
        {
            var set = json.Select(j => j.Key).ToList();
            AddIf(set, file, JsonFileKey);
            AddIf(set, email, EmailKey);
            AddIf(set, privateKey, PrivateKeyKey);
            return Fail(
                $"the Google service account is set more than one way: {string.Join(", ", set.Select(EnvironmentVariable))}. Fix: keep exactly " +
                "one of them (IAP-01).");
        }

        if (json.Count == 1)
        {
            var (key, value) = json[0];
            var problem = GoogleServiceAccountKeyFile.TryRead(value, out var account);
            return problem == GoogleKeyFileProblem.None
                ? new GoogleServiceAccountResolution(account, null)
                : Fail(
                    $"{key} is not a usable service account key file: {GoogleServiceAccountKeyFile.Describe(problem)}. Fix: set " +
                    $"{EnvironmentVariable(key)} to the JSON key file Google Cloud issued for the service account (the text or its base64) " +
                    "through the secret provider (OPS-08).");
        }

        if (file)
        {
            var path = google.ServiceAccountJsonFile;
            var problem = GoogleServiceAccountKeyFile.TryReadFile(path, out var account);
            return problem == GoogleKeyFileProblem.None
                ? new GoogleServiceAccountResolution(account, null)
                : Fail(
                    $"{JsonFileKey} ('{path}') is not a usable service account key file: {GoogleServiceAccountKeyFile.Describe(problem)}. " +
                    "Fix: mount the JSON key file Google Cloud issued for the service account at that path (OPS-08).");
        }

        if (!email || !privateKey)
        {
            var missing = email ? PrivateKeyKey : EmailKey;
            return Fail($"{missing} is not set. Fix: set the environment variable {EnvironmentVariable(missing)} (IAP-01).");
        }

        return GoogleServiceAccountKeyFile.IsRsaPrivateKey(google.ServiceAccountPrivateKeyPem)
            ? new GoogleServiceAccountResolution(new GoogleServiceAccount(google.ServiceAccountEmail, google.ServiceAccountPrivateKeyPem), null)
            : Fail(
                $"{PrivateKeyKey} is not a PEM RSA private key. Fix: set the private key of the service account (PKCS#8 PEM, " +
                "-----BEGIN PRIVATE KEY-----) through the secret provider (OPS-08).");
    }

    /// <summary>FR-033: one line naming every way the deployment can use, the JSON keys first (aliases before the default key).</summary>
    private string NotSet() =>
        "the Google service account is not set. Fix: set exactly one of these environment variables: " +
        $"{string.Join(" or ", JsonKeys.Select(EnvironmentVariable))} (the JSON key file of the service account, or its base64), " +
        $"{EnvironmentVariable(JsonFileKey)} (the path of that file), or the pair {EnvironmentVariable(EmailKey)} and " +
        $"{EnvironmentVariable(PrivateKeyKey)} (IAP-01).";

    private static GoogleServiceAccountResolution Fail(string problem) => new(null, problem);

    private static void AddIf(List<string> keys, bool set, string key)
    {
        if (set)
        {
            keys.Add(key);
        }
    }
}
