using GameServer.Actors;

namespace GameServer.Queries;

/// <summary>Whose aggregates a query may read (FR-001, FR-022).</summary>
public enum QueryTarget
{
    /// <summary>Only the caller's own aggregates; reading another player is a module bug (INTERNAL).</summary>
    Self,

    /// <summary>The caller's and any other player's aggregates; every aggregate in <see cref="QueryDescriptor.Reads"/> must be client-visible (FR-021).</summary>
    AnyPlayer,
}

/// <summary>
/// Static description of a read-only query (slice 020, FG-048): it reads the aggregates in <see cref="Reads"/> by key, writes
/// nothing, opens no transaction and stores no receipt. Constructing never validates; the host reports invalid descriptors at
/// startup (operation name, unique across commands and queries, 1..<see cref="MaxReads"/> known aggregates, client-visible reads and
/// 1..<see cref="MaxOtherPlayersLimit"/> other players for <see cref="QueryTarget.AnyPlayer"/>, profile Player).
/// </summary>
public sealed class QueryDescriptor
{
    /// <summary>Most aggregates one query may declare.</summary>
    public const int MaxReads = 8;

    /// <summary><see cref="MaxOtherPlayers"/> of a query that does not set it.</summary>
    public const int DefaultMaxOtherPlayers = 20;

    /// <summary>Highest <see cref="MaxOtherPlayers"/> a query may declare.</summary>
    public const int MaxOtherPlayersLimit = 100;

    public QueryDescriptor(
        string operation,
        IReadOnlyList<string> reads,
        QueryTarget target = QueryTarget.Self,
        SecurityProfile profile = SecurityProfile.Player,
        int maxOtherPlayers = DefaultMaxOtherPlayers)
    {
        ArgumentNullException.ThrowIfNull(operation);
        ArgumentNullException.ThrowIfNull(reads);
        Operation = operation;
        Reads = reads.ToArray();
        Target = target;
        Profile = profile;
        MaxOtherPlayers = maxOtherPlayers;
    }

    /// <summary>Unique operation name, <c>&lt;module&gt;.&lt;query&gt;</c>; shares the namespace of command operations.</summary>
    public string Operation { get; }

    /// <summary>Aggregates the handler may read (1..<see cref="MaxReads"/>), of the caller or, with <see cref="QueryTarget.AnyPlayer"/>, of any player.</summary>
    public IReadOnlyList<string> Reads { get; }

    public QueryTarget Target { get; }

    /// <summary>Only <see cref="SecurityProfile.Player"/> in this version (no GM or Dev query).</summary>
    public SecurityProfile Profile { get; }

    /// <summary>
    /// Most distinct other players one request of a <see cref="QueryTarget.AnyPlayer"/> query may read or ask the status of
    /// (1..<see cref="MaxOtherPlayersLimit"/>, default <see cref="DefaultMaxOtherPlayers"/>); the request that asks for one more is
    /// answered <c>BAD_REQUEST</c> before that player is looked up. The caller and malformed ids are not counted. Not used by a
    /// <see cref="QueryTarget.Self"/> query.
    /// </summary>
    public int MaxOtherPlayers { get; }
}
