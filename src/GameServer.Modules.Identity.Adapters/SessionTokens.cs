using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace GameServer.Modules.Identity;

/// <summary>
/// Player session token format (FR-040, research R4): <c>{playerId}.{secret}</c>, the secret being 256 random bits in unpadded
/// base64url (43 characters) — 72 characters in all. The player id part must be well formed (<see cref="PlayerIds.IsWellFormed"/>)
/// and the secret exactly 43 base64url characters; anything else, including every token issued before slice 019 (no <c>.</c>),
/// is not a session token.
/// </summary>
public static class SessionTokens
{
    public const int SecretBytes = 32;

    /// <summary>Unpadded base64url length of <see cref="SecretBytes"/>.</summary>
    public const int SecretLength = 43;

    public const int Length = PlayerIds.Length + 1 + SecretLength;

    private const char Separator = '.';

    public static string New(string playerId)
    {
        if (!PlayerIds.IsWellFormed(playerId))
        {
            throw new ArgumentException($"Player id '{playerId}' is not a well-formed player id; no session token can carry it.", nameof(playerId));
        }

        return playerId + Separator + Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SecretBytes));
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

    /// <summary>Hex SHA-256 of the whole token: the only form stored (<c>tokenHash</c>) or cached.</summary>
    public static string HashOf(string token) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    /// <summary>Constant-time comparison of two token hashes (FR-041).</summary>
    public static bool HashesEqual(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(left), Encoding.ASCII.GetBytes(right));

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
