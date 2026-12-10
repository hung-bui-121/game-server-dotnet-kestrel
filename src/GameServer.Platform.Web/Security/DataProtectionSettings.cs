using System.Security.Cryptography;
using System.Text;

namespace GameServer.Platform.Web.Security;

/// <summary>Section <c>DataProtection</c>: shared key ring of the deployment (OPS-04, research R6/R7).</summary>
public sealed class DataProtectionSettings
{
    public const string SectionName = "DataProtection";

    /// <summary>Length of every key <see cref="DerivePurposeKeys"/> returns (HMAC-SHA256 key size).</summary>
    public const int PurposeKeyBytes = 32;

    /// <summary>
    /// Development/Test-only key material of <see cref="DerivePurposeKeys"/> when no master key is configured (startup refuses a
    /// missing master key everywhere else), so local flavors and test hosts need no secret.
    /// </summary>
    private const string DevelopmentMasterKeyMaterial = "development-only-master-key-do-not-use-in-production";

    /// <summary>Base64 of 32 random bytes; encrypts every key at rest (AES-256-GCM). Secret provider only (OPS-08).</summary>
    public string? MasterKey { get; set; }

    /// <summary>Written next to each encrypted key so a later master-key rotation can keep reading old keys.</summary>
    public string MasterKeyId { get; set; } = "k1";

    /// <summary>
    /// Retired master keys still able to decrypt: id → base64 key. Ids are matched ignoring case (the configuration binder fills this
    /// instance): an environment variable can only spell an id in upper case (<c>DATAPROTECTION_PREVIOUSMASTERKEYS_K1</c> serves the
    /// keys written under <c>k1</c>).
    /// </summary>
    public Dictionary<string, string> PreviousMasterKeys { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public int KeyLifetimeDays { get; set; } = 90;

    /// <summary>The next key is created this long before it activates, so every instance has loaded it first.</summary>
    public int ActivationLeadHours { get; set; } = 48;

    /// <summary>How often each instance reloads the shared key ring.</summary>
    public int RefreshMinutes { get; set; } = 5;

    /// <summary>
    /// Delay before a key created by an on-demand rotation activates; at least two refreshes outside Development/Test
    /// so every instance knows the key before it protects anything with it.
    /// </summary>
    public int RotationDelaySeconds { get; set; } = 900;

    internal byte[]? MasterKeyBytes() => Decode(MasterKey);

    /// <summary>
    /// Keys for <paramref name="purpose"/> derived (HKDF-SHA256, the purpose as info) from the master keys: the signing key from the
    /// current master key, the verification keys from it and from every previous master key in id order, so a master-key rotation
    /// keeps what the retired key signed verifiable while it stays in <see cref="PreviousMasterKeys"/>. Without a master key the
    /// current one is development-only material in Development/Test and missing elsewhere (no signing key: startup reports the
    /// missing master key). Entries that are not 32 bytes are skipped (startup reports them too). Keys are never logged.
    /// </summary>
    public PurposeKeys DerivePurposeKeys(string purpose, GameServerOptions gameServer)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        ArgumentNullException.ThrowIfNull(gameServer);
        var info = Encoding.UTF8.GetBytes(purpose);
        var master = MasterKeyBytes();
        var signing = master switch
        {
            { Length: 32 } => Derive(master, info),
            null when gameServer.AllowsDevelopmentTools => Derive(Encoding.UTF8.GetBytes(DevelopmentMasterKeyMaterial), info),
            _ => null,
        };
        var verification = new List<byte[]>();
        if (signing is not null)
        {
            verification.Add(signing);
        }

        foreach (var (_, previous) in PreviousMasterKeys.OrderBy(p => p.Key, StringComparer.Ordinal))
        {
            if (Decode(previous) is { Length: 32 } previousKey)
            {
                verification.Add(Derive(previousKey, info));
            }
        }

        return new PurposeKeys(signing, verification);
    }

    private static byte[] Derive(byte[] keyMaterial, byte[] info) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, keyMaterial, PurposeKeyBytes, salt: [], info: info);

    internal static byte[]? Decode(string? base64)
    {
        if (string.IsNullOrWhiteSpace(base64))
        {
            return null;
        }

        try
        {
            return Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            return [];
        }
    }

    /// <summary>Startup violations; secrets are never echoed.</summary>
    public IEnumerable<string> Validate(GameServerOptions gameServer)
    {
        var master = MasterKeyBytes();
        if (master is null)
        {
            if (!gameServer.AllowsDevelopmentTools)
            {
                yield return $"[dataprotection] DataProtection:MasterKey is not set in '{gameServer.DeploymentEnvironment}'. " +
                    "Fix: provide 32 random bytes (base64) through the secret provider (DATAPROTECTION_MASTERKEY); keys must be encrypted at rest (OPS-04).";
            }
        }
        else if (master.Length != 32)
        {
            yield return "[dataprotection] DataProtection:MasterKey must be base64 of exactly 32 bytes (AES-256).";
        }

        if (PreviousMasterKeys.Any(p => Decode(p.Value) is not { Length: 32 }))
        {
            yield return "[dataprotection] every DataProtection:PreviousMasterKeys entry must be base64 of exactly 32 bytes.";
        }

        // Ignoring case whatever comparer the dictionary has: a previous id that only differs by case would be shadowed by the current key.
        if (string.IsNullOrWhiteSpace(MasterKeyId) || PreviousMasterKeys.Keys.Any(id => string.Equals(id, MasterKeyId, StringComparison.OrdinalIgnoreCase)))
        {
            yield return "[dataprotection] DataProtection:MasterKeyId must be set and differ from every previous master key id (ids are compared ignoring case).";
        }

        if (RefreshMinutes is < 1 or > 60)
        {
            yield return "[dataprotection] DataProtection:RefreshMinutes must be 1..60.";
        }

        if (KeyLifetimeDays is < 7 or > 365)
        {
            yield return "[dataprotection] DataProtection:KeyLifetimeDays must be 7..365.";
        }

        if (ActivationLeadHours * 60 < 2 * RefreshMinutes || ActivationLeadHours >= KeyLifetimeDays * 24)
        {
            yield return "[dataprotection] DataProtection:ActivationLeadHours must cover at least two refreshes and be shorter than the key lifetime.";
        }

        // Data Protection may pick a key up to 5 minutes before it activates: two refreshes plus that skew.
        if (RotationDelaySeconds < 0 || (!gameServer.AllowsDevelopmentTools && RotationDelaySeconds < (2 * RefreshMinutes * 60) + 300))
        {
            yield return "[dataprotection] DataProtection:RotationDelaySeconds must be at least two refreshes plus 5 minutes (2 × RefreshMinutes × 60 + 300) outside Development/Test.";
        }
    }
}

/// <summary>
/// Keys of one purpose (<see cref="DataProtectionSettings.DerivePurposeKeys"/>): <paramref name="SigningKey"/> from the current master
/// key (null when none is configured outside Development/Test), <paramref name="VerificationKeys"/> current first, then previous.
/// </summary>
public sealed record PurposeKeys(byte[]? SigningKey, IReadOnlyList<byte[]> VerificationKeys);
