using System.Text.Json.Nodes;

namespace GameServer.Aggregates;

/// <summary>
/// Declares that an aggregate was split from another one (slice 026, FG-062), set on the <b>target</b> with
/// <see cref="PlayerAggregateDescriptor.SplitFrom"/>. While the target has no document of its own, every reader builds its state from the
/// source: from the source's pre-split document (<see cref="InitialState"/>), or from the entry the framework carried in the source document
/// when it rewrote the source before the target was stored. Once the target has a document, the source is never consulted again.
/// </summary>
/// <remarks>
/// The source must bump its <c>schemaVersion</c> past <see cref="SourceSchemaVersion"/> with an upgrader that drops the moved part. No
/// chains (a split target is never a split source and the reverse), and never on <c>profile</c>. Remove the declaration only after the
/// census shows no source document at a version up to <see cref="SourceSchemaVersion"/> and no carried entry for the target
/// (<c>--aggregate-census</c>, <c>--upgrade-aggregates &lt;source&gt;</c>; PCR platform §6).
/// </remarks>
public sealed record AggregateSplit
{
    /// <param name="sourceAggregateId">The aggregate the moved part comes from.</param>
    /// <param name="sourceSchemaVersion">
    /// The last source version that still holds the moved part (the source's upgrader from this version drops it); at least 1 and below the
    /// source's code version.
    /// </param>
    /// <param name="initialState">
    /// Builds the target's state at <paramref name="initialSchemaVersion"/> from a deep copy of the source state <b>at</b>
    /// <paramref name="sourceSchemaVersion"/> (the source's upgraders run up to it first); null = the target's default. It must be pure: no
    /// clock, config, randomness or I/O (every reader computes it again until the target is stored).
    /// </param>
    /// <param name="initialSchemaVersion">The target version <paramref name="initialState"/> returns; the target's own upgraders run from it.</param>
    public AggregateSplit(string sourceAggregateId, int sourceSchemaVersion, Func<JsonObject, JsonObject?> initialState, int initialSchemaVersion = 1)
    {
        SourceAggregateId = sourceAggregateId;
        SourceSchemaVersion = sourceSchemaVersion;
        InitialState = initialState;
        InitialSchemaVersion = initialSchemaVersion;
    }

    public string SourceAggregateId { get; }

    public int SourceSchemaVersion { get; }

    public Func<JsonObject, JsonObject?> InitialState { get; }

    public int InitialSchemaVersion { get; }
}
