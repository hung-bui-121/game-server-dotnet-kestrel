using GameServer.Modules.Identity;
using GameServer.Queries;

namespace SampleGame;

public sealed record PlayerCardQuery(string PlayerId);

public sealed record PlayerCardResult(string PlayerId, string DisplayName, int Level, int Stage);

/// <summary>
/// <c>sample.player_card</c> (slice 020, FG-048): another player's display name and progression, read by key without a transaction or
/// a receipt. Deleted, purged, unknown and malformed ids all answer <c>PLAYER_UNAVAILABLE</c> (never an account code, FR-024). A broken
/// aggregate of the target is not caught: the client gets <c>AGGREGATE_UNREADABLE</c> (FR-025).
/// </summary>
public sealed class PlayerCardHandler : IQueryHandler<PlayerCardQuery, PlayerCardResult>
{
    public const string Operation = "sample.player_card";

    public static QueryDescriptor Descriptor { get; } =
        new(Operation, reads: [IdentityAggregates.Profile, SampleGameAggregates.Progression], target: QueryTarget.AnyPlayer);

    public async ValueTask<QueryOutcome<PlayerCardResult>> HandleAsync(IQueryContext context, PlayerCardQuery request, CancellationToken cancellationToken)
    {
        var profile = await context.ReadAsync<ProfileState>(request.PlayerId, IdentityAggregates.Profile, cancellationToken);
        var progression = await context.ReadAsync<ProgressionState>(request.PlayerId, SampleGameAggregates.Progression, cancellationToken);
        if (!profile.IsAvailable || !progression.IsAvailable)
        {
            return QueryOutcome<PlayerCardResult>.Reject(SampleGameErrors.PlayerUnavailable);
        }

        // Only the display name leaves the profile: its ban, deletion and identity members stay on the server (FG-027).
        return QueryOutcome<PlayerCardResult>.Ok(
            new PlayerCardResult(request.PlayerId, profile.State.DisplayName, progression.State.Level, progression.State.Stage));
    }
}
