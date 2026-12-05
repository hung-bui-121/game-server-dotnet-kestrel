using GameServer.Aggregates;
using GameServer.Errors;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Time;

namespace GameServer.Platform.Aggregates;

/// <summary>Readable aggregates (in read order) and the failures of one read, ordered by aggregate id (FG-029).</summary>
public sealed record PlayerSnapshot(IReadOnlyList<LoadedAggregate> Sections, IReadOnlyList<AggregateReadFailure> Unavailable);

/// <summary>
/// Reads client-visible aggregates outside a transaction, in parallel (PLY-02, DAT-11). Each aggregate is
/// consistent at its own <c>rev</c>; no cross-aggregate consistency is promised (API-10). A stored aggregate that cannot be read
/// throws its typed read failure from the <c>Read*</c> members and is listed by the <c>Read*AvailableAsync</c> members (FG-029). A split
/// target without a document reads its state from its source, loaded in the same store call (slice 026 FR-013, <see cref="AggregateReadSet"/>).
/// </summary>
public sealed class PlayerSnapshotReader(ModuleRegistry registry, ITransactionalDocumentStore store, AggregateDocumentSerializer serializer, IClock clock)
{
    /// <summary>Throws the typed read failure of the first broken aggregate (BC-5).</summary>
    public async Task<IReadOnlyList<LoadedAggregate>> ReadAsync(string playerId, IReadOnlyList<string>? aggregateIds, CancellationToken cancellationToken)
    {
        var set = ReadSet(Requested(aggregateIds), playerId);
        return set.Load(serializer, await set.ReadAsync(store, clock.UtcNow, cancellationToken));
    }

    /// <summary>Reads every registered aggregate of a player, hidden ones included (GM inspection, GM-02); throws like <see cref="ReadAsync"/>.</summary>
    public async Task<IReadOnlyList<LoadedAggregate>> ReadAllAsync(string playerId, CancellationToken cancellationToken)
    {
        var set = ReadSet(All(), playerId);
        return set.Load(serializer, await set.ReadAsync(store, clock.UtcNow, cancellationToken));
    }

    /// <summary>
    /// Reads one aggregate of a player (service use by other modules, ARC-04); throws the typed read failure. It ignores
    /// <see cref="PlayerAggregateDescriptor.ClientVisible"/>: a server-only aggregate is returned too, so never pass its state to
    /// another player's response; use <see cref="ReadClientVisibleAsync"/> for that (FG-014).
    /// </summary>
    public async Task<LoadedAggregate> ReadOneAsync(string playerId, string aggregateId, CancellationToken cancellationToken)
    {
        return await ReadSingleAsync(registry.GetAggregate(aggregateId), playerId, cancellationToken);
    }

    /// <summary>
    /// Reads the listed aggregates of a player in one bundle read, in the given order (duplicates once); like <see cref="ReadOneAsync"/>
    /// it ignores <see cref="PlayerAggregateDescriptor.ClientVisible"/>, so server use only (slice 028: the identity module hands a holder's
    /// states to the game's link conflict summary, which builds its own message). An unknown id throws before any read; a broken
    /// aggregate throws its typed read failure.
    /// </summary>
    public async Task<IReadOnlyList<LoadedAggregate>> ReadManyAsync(string playerId, IReadOnlyList<string> aggregateIds, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(aggregateIds);
        var set = ReadSet([.. aggregateIds.Distinct(StringComparer.Ordinal).Select(registry.GetAggregate)], playerId);
        return set.Load(serializer, await set.ReadAsync(store, clock.UtcNow, cancellationToken));
    }

    /// <summary>
    /// Like <see cref="ReadOneAsync"/> for a client-visible aggregate only (slice 020, FR-051): a server-only or unknown aggregate
    /// throws <see cref="InvalidOperationException"/> before any read (a caller bug, INTERNAL). The query context reads other players
    /// through it.
    /// </summary>
    public async Task<LoadedAggregate> ReadClientVisibleAsync(string playerId, string aggregateId, CancellationToken cancellationToken)
    {
        var descriptor = registry.GetAggregate(aggregateId);
        if (!descriptor.ClientVisible)
        {
            throw new InvalidOperationException(ServerOnlyMessage(aggregateId));
        }

        return await ReadSingleAsync(descriptor, playerId, cancellationToken);
    }

    /// <summary>The refusal of <see cref="ReadClientVisibleAsync"/> for a server-only aggregate (shared with the test kit's query double).</summary>
    internal static string ServerOnlyMessage(string aggregateId) =>
        $"Aggregate '{aggregateId}' is server-only: it is never read for another player's response (FG-014). " +
        "Fix: read it with ReadOneAsync for server use only, or make it client-visible.";

    /// <summary>
    /// Like <see cref="ReadAsync"/>, but a broken aggregate is listed (reported once) instead of failing the read. Unknown or
    /// hidden ids are still <c>BAD_REQUEST</c>.
    /// </summary>
    public async Task<PlayerSnapshot> ReadAvailableAsync(string playerId, IReadOnlyList<string>? aggregateIds, CancellationToken cancellationToken)
    {
        var set = ReadSet(Requested(aggregateIds), playerId);
        return Load(set, await set.ReadAsync(store, clock.UtcNow, cancellationToken));
    }

    /// <summary>Like <see cref="ReadAllAsync"/> (GM), with broken aggregates listed.</summary>
    public async Task<PlayerSnapshot> ReadAllAvailableAsync(string playerId, CancellationToken cancellationToken)
    {
        var set = ReadSet(All(), playerId);
        return Load(set, await set.ReadAsync(store, clock.UtcNow, cancellationToken));
    }

    private PlayerSnapshot Load(AggregateReadSet set, IReadOnlyList<StoredDocument?> documents)
    {
        var sections = new List<LoadedAggregate>(set.Requested.Count);
        var unavailable = new List<AggregateReadFailure>();
        for (var i = 0; i < set.Requested.Count; i++)
        {
            if (set.TryLoad(serializer, documents, i, out var loaded, out var failure))
            {
                sections.Add(loaded);
            }
            else
            {
                unavailable.Add(failure);
            }
        }

        // Sections keep the read order (an explicit list keeps the caller's order, as ReadAsync); failures are ordered by id (wire-changes §2).
        return new PlayerSnapshot(sections, unavailable.OrderBy(f => f.AggregateId, StringComparer.Ordinal).ToArray());
    }

    /// <summary>Every client-visible aggregate, or the requested ones, ordered by id (one parallel KV read, PLY-02).</summary>
    private PlayerAggregateDescriptor[] Requested(IReadOnlyList<string>? aggregateIds) =>
        aggregateIds is null || aggregateIds.Count == 0
            ? registry.Aggregates.Values.Where(a => a.ClientVisible).OrderBy(a => a.AggregateId, StringComparer.Ordinal).ToArray()
            : aggregateIds.Distinct(StringComparer.Ordinal).Select(id =>
                registry.Aggregates.TryGetValue(id, out var d) && d.ClientVisible
                    ? d
                    : throw new GameServerException(CoreErrorCodes.BadRequest, $"Unknown or hidden section '{id}'.")).ToArray();

    private PlayerAggregateDescriptor[] All() => registry.Aggregates.Values.OrderBy(a => a.AggregateId, StringComparer.Ordinal).ToArray();

    private AggregateReadSet ReadSet(PlayerAggregateDescriptor[] descriptors, string playerId) =>
        AggregateReadSet.Create(registry.Splits, descriptors, playerId);

    /// <summary>One aggregate: a single <c>GetAsync</c>, or one <c>GetManyAsync</c> with its source for a split target.</summary>
    private async Task<LoadedAggregate> ReadSingleAsync(PlayerAggregateDescriptor descriptor, string playerId, CancellationToken cancellationToken)
    {
        var set = ReadSet([descriptor], playerId);
        return set.Load(serializer, await set.ReadAsync(store, clock.UtcNow, cancellationToken, singleRead: true))[0];
    }
}
