using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using GameServer.Modules.Identity;

namespace SampleGame;

/// <summary>
/// The sample's starting name (slice 028 FR-070, FR-090): <c>HERO_</c> + 6 digits derived from SHA-256 of the player id, so the same
/// account always gets the same name and players rarely share one. Pure: it runs inside the login's profile write.
/// </summary>
public sealed class SampleDefaultDisplayName : IDefaultDisplayName
{
    public const string Prefix = "HERO_";

    private const uint DigitSpace = 1_000_000;

    public string For(string playerId)
    {
        ArgumentException.ThrowIfNullOrEmpty(playerId);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(playerId));
        var number = BitConverter.ToUInt32(hash, 0) % DigitSpace;
        return Prefix + number.ToString("D6", CultureInfo.InvariantCulture);
    }
}
