namespace GameServer.Commands;

/// <summary>
/// Whether an aggregate of the command is stored (slice 026, <see cref="ICommandContext.Presence"/>), as read at the start of the attempt.
/// </summary>
/// <param name="Exists">A document of the aggregate is stored for the player.</param>
/// <param name="Rev">The stored revision; 0 when <paramref name="Exists"/> is false.</param>
/// <param name="FromSplit">
/// The aggregate is not stored and its state was built from the aggregate it was split from (<c>SplitFrom</c>), or from the entry carried in
/// that aggregate's document; false for a stored aggregate and for a default state.
/// </param>
public readonly record struct AggregatePresence(bool Exists, long Rev, bool FromSplit);
