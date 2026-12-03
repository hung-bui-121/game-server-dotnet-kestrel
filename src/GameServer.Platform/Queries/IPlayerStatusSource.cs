using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Registry;
using GameServer.Queries;

namespace GameServer.Platform.Queries;

/// <summary>
/// Whether another player's data may be shown (slice 020, FR-023). The account module implements it (the Identity module answers
/// from its profile cache); the platform's default, used when no module replaces it, knows only whether the profile document
/// exists. Called with well-formed ids only (the query context answers <see cref="PlayerStatus.Unavailable"/> for the others
/// without asking). A profile that cannot be read is <see cref="PlayerStatus.Unavailable"/> (its read failure is reported once where it
/// happened): answering its typed code would tell the caller that the player exists (review r1 m3).
/// </summary>
public interface IPlayerStatusSource
{
    ValueTask<PlayerStatus> GetStatusAsync(string playerId, CancellationToken cancellationToken);
}

/// <summary>
/// The default <see cref="IPlayerStatusSource"/>: <see cref="PlayerStatus.Active"/> when the player's <c>profile</c> document exists,
/// else <see cref="PlayerStatus.Unavailable"/> (one uncached key-value read). It knows nothing about deletion: a host with an account
/// module registers that module's source.
/// </summary>
public sealed class ProfileDocumentStatusSource(PlayerSnapshotReader reader) : IPlayerStatusSource
{
    public async ValueTask<PlayerStatus> GetStatusAsync(string playerId, CancellationToken cancellationToken)
    {
        try
        {
            var profile = await reader.ReadOneAsync(playerId, ModuleRegistry.RequiredProfileAggregate, cancellationToken);
            return profile.Exists ? PlayerStatus.Active : PlayerStatus.Unavailable;
        }
        catch (GameServerException ex) when (AggregateReadFailure.TryGet(ex, out _))
        {
            return PlayerStatus.Unavailable;
        }
    }
}
