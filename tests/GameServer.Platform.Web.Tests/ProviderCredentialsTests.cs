using GameServer.Errors;
using GameServer.Modules.Identity;
using GameServer.Platform;
using Google.Protobuf;
using Shouldly;
using Wire = GameServer.Modules.Identity.Protocol.V1;

namespace GameServer.Platform.Web.Tests;

/// <summary>Slice 028 T031 (FR-083): <see cref="ProviderCredentials.FromWire"/> maps every oneof case and refuses the rest with 400.</summary>
public sealed class ProviderCredentialsTests
{
    [Fact]
    public void Every_credential_case_maps_to_its_domain_credential()
    {
        ProviderCredentials.FromWire(new Wire.ProviderCredential { PlayGames = new Wire.PlayGamesCredential { ServerAuthCode = "code" } })
            .ShouldBe(new PlayGamesCredential("code"));
        var center = ProviderCredentials.FromWire(new Wire.ProviderCredential
        {
            GameCenter = new Wire.GameCenterCredential
            {
                PublicKeyUrl = "https://static.gc.apple.com/key.cer",
                Signature = ByteString.CopyFrom(1, 2),
                Salt = ByteString.CopyFrom(3),
                Timestamp = 42,
                TeamPlayerId = "T:1",
                GamePlayerId = "G:1",
                BundleId = "com.example",
            },
        }).ShouldBeOfType<GameCenterCredential>();
        center.Signature.ShouldBe(new byte[] { 1, 2 });
        center.Salt.ShouldBe(new byte[] { 3 });
        center.Timestamp.ShouldBe(42UL);
        center.GamePlayerId.ShouldBe("G:1");
        var custom = ProviderCredentials.FromWire(new Wire.ProviderCredential { Custom = new Wire.CustomCredential { Provider = "steam", Data = ByteString.CopyFrom(9) } })
            .ShouldBeOfType<CustomCredential>();
        custom.ProviderId.ShouldBe("steam");
        custom.Data.ShouldBe(new byte[] { 9 });
    }

    [Fact]
    public void No_credential_no_case_and_an_invalid_custom_provider_are_400()
    {
        Wire.ProviderCredential?[] refused =
        [
            null,
            new Wire.ProviderCredential(),
            new Wire.ProviderCredential { Custom = new Wire.CustomCredential { Provider = "Not Valid!" } },
        ];

        foreach (var credential in refused)
        {
            Should.Throw<GameServerException>(() => ProviderCredentials.FromWire(credential)).Code.ShouldBe(CoreErrorCodes.BadRequest);
        }
    }
}
