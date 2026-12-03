using System.Security.Cryptography;
using System.Text;

namespace GameServer.Modules.Iap;

/// <summary>
/// Whether <c>iap.purchase</c> checks the store account token of a purchase (slice 023 FR-053, setting <c>Iap:AccountBinding</c>).
/// </summary>
public enum IapAccountBinding
{
    /// <summary>No check (default): any player may claim a verified purchase once.</summary>
    Off,

    /// <summary>
    /// A purchase whose store account token (<see cref="VerifiedPurchase.AccountToken"/>) differs from
    /// <see cref="IapAccountToken.For"/> of the requesting player is refused with <c>PURCHASE_ACCOUNT_MISMATCH</c> before the claim; a
    /// purchase without a token is checked as with <see cref="Off"/>.
    /// </summary>
    IfPresent,
}

/// <summary>Settings of <c>iap.purchase</c> the module reads from configuration (registered by <c>IapModule</c>).</summary>
public sealed record IapPurchaseSettings(IapAccountBinding AccountBinding = IapAccountBinding.Off);

/// <summary>
/// The store account token of a player (slice 023 FR-055): the value the game passes to the store when it starts a purchase (Google
/// Play Billing <c>setObfuscatedAccountId</c>, Apple <c>appAccountToken</c>), so the server can tell whose purchase it is. Derived
/// only from the player id, so the client and the server compute it alone. The SDK has the same function
/// (<c>IapPurchases.AccountToken</c>); both are pinned by one shared test vector.
/// </summary>
/// <remarks>
/// Algorithm: the first 16 bytes of SHA-256 over the UTF-8 bytes of <c>"gameserver.iap.account:" + playerId</c>, with the version
/// nibble set to 8 (byte 6 = <c>0x80 | (b &amp; 0x0F)</c>, RFC 9562 custom UUID) and the RFC 4122 variant (byte 8 =
/// <c>0x80 | (b &amp; 0x3F)</c>), written in byte order as a lowercase UUID string <c>xxxxxxxx-xxxx-8xxx-yxxx-xxxxxxxxxxxx</c>
/// (36 characters; Google allows 64).
/// </remarks>
public static class IapAccountToken
{
    /// <summary>Prefix hashed with the player id (a namespace of its own).</summary>
    public const string HashPrefix = "gameserver.iap.account:";

    private const int UuidBytes = 16;
    private const int VersionByte = 6;
    private const int VariantByte = 8;

    /// <summary>The account token of <paramref name="playerId"/>.</summary>
    /// <exception cref="ArgumentException"><paramref name="playerId"/> is null, empty or white space.</exception>
    public static string For(string playerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerId);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(HashPrefix + playerId)).AsSpan(0, UuidBytes).ToArray();
        bytes[VersionByte] = (byte)(0x80 | (bytes[VersionByte] & 0x0F));
        bytes[VariantByte] = (byte)(0x80 | (bytes[VariantByte] & 0x3F));
        var hex = Convert.ToHexStringLower(bytes);
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..]}";
    }

    /// <summary>True when <paramref name="accountToken"/> is the token of <paramref name="playerId"/> (case ignored: a UUID).</summary>
    public static bool Matches(string accountToken, string playerId) =>
        string.Equals(accountToken, For(playerId), StringComparison.OrdinalIgnoreCase);
}
