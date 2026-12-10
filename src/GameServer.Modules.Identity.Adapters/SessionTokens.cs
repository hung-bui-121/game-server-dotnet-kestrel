using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace GameServer.Modules.Identity;

/// <summary>
/// Player session token format (FR-040, research R4): <c>{playerId}.{secret}</c>, the secret being 32 bytes in unpadded base64url
/// (43 characters) — 72 characters in all. The player id part must be well formed (<see cref="PlayerIds.IsWellFormed"/>) and the
/// secret exactly 43 base64url characters; anything else, including every token issued before slice 019 (no <c>.</c>), is not a
/// session token.
/// <para>
/// The secret is self-authenticating (review r2 M1): 16 random bytes (the nonce) followed by the first 16 bytes of
/// HMAC-SHA256(key, <c>{playerId}.{base64url(nonce)}</c>). A token whose MAC verifies was issued by this deployment for that
/// player, so a token the player's session no longer holds can be told apart from a forged one without remembering old tokens.
/// </para>
/// </summary>
public static class SessionTokens
{
    public const int SecretBytes = NonceBytes + MacBytes;

    /// <summary>Random part of the secret: 128 bits, the token's unguessable part.</summary>
    public const int NonceBytes = 16;

    /// <summary>Truncated HMAC-SHA256 tag of the secret.</summary>
    public const int MacBytes = 16;

    /// <summary>Unpadded base64url length of <see cref="SecretBytes"/>.</summary>
    public const int SecretLength = 43;

    public const int Length = PlayerIds.Length + 1 + SecretLength;

    private const char Separator = '.';

    /// <summary>A new token of <paramref name="playerId"/> whose MAC is computed with <paramref name="key"/>.</summary>
    public static string New(string playerId, ReadOnlySpan<byte> key)
    {
        if (!PlayerIds.IsWellFormed(playerId))
        {
            throw new ArgumentException($"Player id '{playerId}' is not a well-formed player id; no session token can carry it.", nameof(playerId));
        }

        Span<byte> secret = stackalloc byte[SecretBytes];
        RandomNumberGenerator.Fill(secret[..NonceBytes]);
        ComputeMac(key, playerId, secret[..NonceBytes], secret[NonceBytes..]);
        return playerId + Separator + Base64Url.EncodeToString(secret);
    }

    /// <summary>The player id of a well-formed token; false for anything else.</summary>
    public static bool TryGetPlayerId(string token, out string playerId)
    {
        playerId = "";
        if (token.Length != Length || token[PlayerIds.Length] != Separator)
        {
            return false;
        }

        var span = token.AsSpan();
        if (!PlayerIds.IsWellFormed(span[..PlayerIds.Length]) || !IsBase64Url(span[(PlayerIds.Length + 1)..]))
        {
            return false;
        }

        playerId = token[..PlayerIds.Length];
        return true;
    }

    /// <summary>
    /// True when the MAC of the well-formed <paramref name="token"/> verifies with one of <paramref name="keys"/> (constant-time per
    /// key; every key is tried, so the time does not tell which one matched). False for a malformed token or no keys.
    /// </summary>
    public static bool IsIssuedWith(string token, IReadOnlyList<byte[]> keys)
    {
        if (!TryGetPlayerId(token, out var playerId))
        {
            return false;
        }

        Span<byte> secret = stackalloc byte[SecretBytes];

        // The status form: TryDecodeFromChars throws FormatException for characters of the alphabet that are not a valid encoding
        // (a last character with bits a 32-byte value cannot have), which a client can send.
        var status = Base64Url.DecodeFromChars(token.AsSpan(PlayerIds.Length + 1), secret, out _, out var written);
        if (status != OperationStatus.Done || written != SecretBytes)
        {
            return false;
        }

        Span<byte> expected = stackalloc byte[MacBytes];
        var issued = false;
        foreach (var key in keys)
        {
            ComputeMac(key, playerId, secret[..NonceBytes], expected);
            issued |= CryptographicOperations.FixedTimeEquals(expected, secret[NonceBytes..]);
        }

        return issued;
    }

    /// <summary>Hex SHA-256 of the whole token: the only form stored (<c>tokenHash</c>) or cached.</summary>
    public static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Constant-time comparison of two token hashes (FR-041).</summary>
    public static bool HashesEqual(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));

    /// <summary>First <see cref="MacBytes"/> bytes of HMAC-SHA256(key, <c>{playerId}.{base64url(nonce)}</c>).</summary>
    private static void ComputeMac(ReadOnlySpan<byte> key, string playerId, ReadOnlySpan<byte> nonce, Span<byte> mac)
    {
        var message = Encoding.UTF8.GetBytes(playerId + Separator + Base64Url.EncodeToString(nonce));
        Span<byte> full = stackalloc byte[HMACSHA256.HashSizeInBytes];
        HMACSHA256.HashData(key, message, full);
        full[..MacBytes].CopyTo(mac);
    }

    private static bool IsBase64Url(ReadOnlySpan<char> value)
    {
        foreach (var c in value)
        {
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
            {
                return false;
            }
        }

        return true;
    }
}
