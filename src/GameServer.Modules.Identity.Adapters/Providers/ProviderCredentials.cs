using GameServer.Errors;
using GameServer.Platform;
using Wire = GameServer.Modules.Identity.Protocol.V1;

namespace GameServer.Modules.Identity;

/// <summary>
/// The framework wire credential as the identity domain credential (slice 028 FR-083), for a game's own request mapper (a game route
/// that carries a <c>ProviderCredential</c>): the rules of <c>identity.link</c> and the provider login.
/// </summary>
public static class ProviderCredentials
{
    /// <summary>
    /// <c>play_games</c>, <c>game_center</c> or <c>custom</c> with a valid provider name; anything else (null, no case, an invalid custom
    /// provider) throws <see cref="GameServerException"/> <c>BAD_REQUEST</c> (400).
    /// </summary>
    public static IdentityCredential FromWire(Wire.ProviderCredential? credential) => credential?.CredentialCase switch
    {
        Wire.ProviderCredential.CredentialOneofCase.PlayGames => new PlayGamesCredential(credential.PlayGames.ServerAuthCode),
        Wire.ProviderCredential.CredentialOneofCase.GameCenter => new GameCenterCredential(
            credential.GameCenter.PublicKeyUrl,
            credential.GameCenter.Signature.ToByteArray(),
            credential.GameCenter.Salt.ToByteArray(),
            credential.GameCenter.Timestamp,
            credential.GameCenter.TeamPlayerId,
            credential.GameCenter.GamePlayerId,
            credential.GameCenter.BundleId),
        Wire.ProviderCredential.CredentialOneofCase.Custom when ProviderIdentities.IsValidProvider(credential.Custom.Provider) =>
            new CustomCredential(credential.Custom.Provider, credential.Custom.Data.ToByteArray()),
        _ => throw new GameServerException(CoreErrorCodes.BadRequest, "credential must be play_games, game_center or custom with a valid provider."),
    };
}
