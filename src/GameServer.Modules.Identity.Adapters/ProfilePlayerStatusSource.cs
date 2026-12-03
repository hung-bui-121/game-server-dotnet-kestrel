using GameServer.Platform.Queries;
using GameServer.Queries;

namespace GameServer.Modules.Identity;

/// <summary>
/// The Identity module's <see cref="IPlayerStatusSource"/> (slice 020, FR-023): <see cref="PlayerStatus.Unavailable"/> for an id that
/// is not a player id of <see cref="PlayerIds"/>, a missing profile (never created, or purged) and a pending or running deletion;
/// otherwise <see cref="PlayerStatus.Active"/> (a ban does not hide a player). Read through <see cref="ProfileCache"/>, so a deletion
/// shows within <c>Identity:CacheSeconds</c>.
/// </summary>
public sealed class ProfilePlayerStatusSource(ProfileCache profiles) : IPlayerStatusSource
{
    public async ValueTask<PlayerStatus> GetStatusAsync(string playerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(playerId);
        if (!PlayerIds.IsWellFormed(playerId))
        {
            return PlayerStatus.Unavailable;
        }

        var profile = await profiles.GetAsync(playerId, cancellationToken);
        return profile is null || profile.Deleted is not null ? PlayerStatus.Unavailable : PlayerStatus.Active;
    }
}
