using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Aggregates;

/// <summary>A player aggregate after load and lazy upgrade.</summary>
public sealed class LoadedAggregate
{
    internal LoadedAggregate(
        PlayerAggregateDescriptor descriptor,
        string playerId,
        StoredDocument? document,
        long rev,
        int storedSchemaVersion,
        bool upgraded,
        object state,
        byte[] stateJson,
        bool fromSplit = false,
        IReadOnlyDictionary<string, CarriedSplit>? carriedSplits = null)
    {
        Descriptor = descriptor;
        PlayerId = playerId;
        Document = document;
        Rev = rev;
        StoredSchemaVersion = storedSchemaVersion;
        Upgraded = upgraded;
        State = state;
        StateJson = stateJson;
        FromSplit = fromSplit;
        CarriedSplits = carriedSplits ?? NoCarriedSplits;
    }

    /// <summary>The carried entries of a document without a <c>splits</c> field: one shared empty instance (026 review r1 m4).</summary>
    internal static readonly IReadOnlyDictionary<string, CarriedSplit> NoCarriedSplits = new Dictionary<string, CarriedSplit>(StringComparer.Ordinal);

    public PlayerAggregateDescriptor Descriptor { get; }

    public string PlayerId { get; }

    /// <summary>Stored document, or null when the aggregate does not exist yet (default state, rev 0).</summary>
    public StoredDocument? Document { get; }

    public bool Exists => Document is not null;

    public long Rev { get; }

    public int StoredSchemaVersion { get; }

    /// <summary>True when the stored document was older than the current schema (DAT-02).</summary>
    public bool Upgraded { get; }

    public object State { get; }

    /// <summary>Canonical JSON of <see cref="State"/> in the descriptor's <see cref="StateFormat"/>, used for change detection.</summary>
    public byte[] StateJson { get; }

    /// <summary>
    /// The aggregate has no document and its state was built from the aggregate it was split from, or from the entry carried in that
    /// aggregate's document (slice 026 FR-010, FR-011); false for a stored aggregate and for a default state.
    /// </summary>
    public bool FromSplit { get; }

    /// <summary>The split entries carried in this (source) document's <c>splits</c> field, by target id (FR-022); empty when none.</summary>
    internal IReadOnlyDictionary<string, CarriedSplit> CarriedSplits { get; }
}

/// <summary>One entry of a source document's <c>splits</c> field: a split target's state at <see cref="SchemaVersion"/> (slice 026 FR-022).</summary>
internal sealed record CarriedSplit(int SchemaVersion, JsonObject State);

/// <summary>
/// What a reader passes to load a split target (slice 026 FR-010): the descriptor of the aggregate it was split from and that aggregate's
/// stored document (null when the player has none). Readers get it from <c>AggregateReadSet</c>.
/// </summary>
public sealed record AggregateSplitInput(PlayerAggregateDescriptor Source, StoredDocument? SourceDocument);

/// <summary>
/// Maps player aggregate documents (data-model.md) to typed state: default when missing, lazy upgrade
/// chain on read, envelope fields on write (DAT-02, DAT-09, DAT-10; slice 019 FR-020: <c>schemaVersion</c>, <c>rev</c>,
/// <c>updatedAtUtc</c>, <c>state</c>), state in the descriptor's <see cref="StateFormat"/> (FR-030). A document that cannot be
/// read is a typed read failure (FG-029): <see cref="TryLoad"/> reports it once and returns it, <see cref="Load"/> throws it.
/// </summary>
public sealed partial class AggregateDocumentSerializer
{
    private readonly PlatformMetrics _metrics;
    private readonly AggregateReadFailures _failures;

    /// <summary>Counts read failures without logging them (direct constructions in tests); hosts use the two-argument form.</summary>
    public AggregateDocumentSerializer(PlatformMetrics metrics)
        : this(metrics, AggregateReadFailures.CountOnly(metrics))
    {
    }

    public AggregateDocumentSerializer(PlatformMetrics metrics, AggregateReadFailures failures)
    {
        ArgumentNullException.ThrowIfNull(metrics);
        ArgumentNullException.ThrowIfNull(failures);
        _metrics = metrics;
        _failures = failures;
    }

    public static DocumentKey KeyFor(PlayerAggregateDescriptor descriptor, string playerId) =>
        new(descriptor.Collection, playerId);

    /// <summary>
    /// The loaded aggregate (default state at rev 0 when <paramref name="document"/> is null). Throws the typed read failure
    /// (<c>AGGREGATE_VERSION_AHEAD</c> or <c>AGGREGATE_UNREADABLE</c>, <see cref="AggregateReadFailure.ToException"/>), reported once
    /// (BC-5: was INTERNAL or the raw exception).
    /// </summary>
    /// <remarks>
    /// Throws <see cref="InvalidOperationException"/> for a split target without a document (slice 026 FR-015, BC-3): its state comes from
    /// its source, so read it with the <see cref="AggregateSplitInput"/> overload (the host readers and the test kit do).
    /// </remarks>
    public LoadedAggregate Load(PlayerAggregateDescriptor descriptor, string playerId, StoredDocument? document) =>
        Load(descriptor, playerId, document, split: null);

    /// <summary>
    /// <see cref="Load(PlayerAggregateDescriptor, string, StoredDocument?)"/> for a split target (slice 026 FR-010): without a document its
    /// state is built from <paramref name="split"/> (FR-011); with one, <paramref name="split"/> is ignored (FR-012). Null for an aggregate
    /// without <see cref="PlayerAggregateDescriptor.SplitFrom"/>.
    /// </summary>
    public LoadedAggregate Load(PlayerAggregateDescriptor descriptor, string playerId, StoredDocument? document, AggregateSplitInput? split) =>
        TryLoad(descriptor, playerId, document, split, out var loaded, out var failure) ? loaded : throw failure.ToException();

    /// <summary>
    /// Loads the aggregate, or classifies why it cannot be read (data-model §2.1, in the loader's order) and reports the failure
    /// once. Never throws for a read failure; cancellation and out-of-memory are never caught.
    /// </summary>
    public bool TryLoad(
        PlayerAggregateDescriptor descriptor,
        string playerId,
        StoredDocument? document,
        [NotNullWhen(true)] out LoadedAggregate? loaded,
        [NotNullWhen(false)] out AggregateReadFailure? failure) =>
        TryLoad(descriptor, playerId, document, split: null, out loaded, out failure);

    /// <summary>
    /// <see cref="TryLoad(PlayerAggregateDescriptor, string, StoredDocument?, out LoadedAggregate?, out AggregateReadFailure?)"/> for a split
    /// target (FR-010); a split state that cannot be built is <see cref="AggregateReadFailureReason.SplitFailed"/> (or
    /// <see cref="AggregateReadFailureReason.VersionAhead"/> when the source is ahead), reported once as the target's failure (FR-014).
    /// </summary>
    public bool TryLoad(
        PlayerAggregateDescriptor descriptor,
        string playerId,
        StoredDocument? document,
        AggregateSplitInput? split,
        [NotNullWhen(true)] out LoadedAggregate? loaded,
        [NotNullWhen(false)] out AggregateReadFailure? failure)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        var found = document is null && descriptor.SplitFrom is not null
            ? ReadSplit(descriptor, playerId, split ?? throw MissingSource(descriptor), out var read)
            : Read(descriptor, playerId, document, out read);
        if (read is not null)
        {
            loaded = read;
            failure = null;
            return true;
        }

        loaded = null;
        failure = found ?? throw new InvalidOperationException($"Reading '{descriptor.AggregateId}' of {playerId} gave neither a state nor a failure.");
        _failures.Report(failure);
        return false;
    }

    private AggregateReadFailure? Read(PlayerAggregateDescriptor descriptor, string playerId, StoredDocument? document, out LoadedAggregate? loaded)
    {
        loaded = null;
        if (document is null)
        {
            var initial = descriptor.CreateDefault();
            loaded = new LoadedAggregate(descriptor, playerId, null, 0, descriptor.SchemaVersion, false, initial, SerializeState(initial, descriptor));
            return null;
        }

        var content = document.Content;
        int version;
        long rev;
        try
        {
            // Only these envelope fields are read; the ones a v0.7.0 document still has (gameId, environmentId, playerId,
            // aggregateId, createdAtUtc) are ignored and dropped by the next write (FR-021).
            version = JsonNumbers.ToInt32(content["schemaVersion"]) ?? 1;
            rev = JsonNumbers.ToInt64(content["rev"]) ?? 0;
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            return Failure(descriptor, playerId, AggregateReadFailureReason.Unreadable, ex.GetType(), storedSchemaVersion: 0);
        }

        if (version > descriptor.SchemaVersion)
        {
            return new AggregateReadFailure(descriptor.AggregateId, playerId, AggregateReadFailureReason.VersionAhead, string.Empty, version, descriptor.SchemaVersion);
        }

        // A present document whose state is missing, null or not an object is damage, never the default state (T004 finding):
        // reading it as the default would let the next write overwrite what is left.
        if (content["state"] is not JsonObject storedState)
        {
            return Failure(descriptor, playerId, AggregateReadFailureReason.Unreadable, typeof(JsonException), version);
        }

        var stateNode = (JsonObject)storedState.DeepClone();
        var upgraded = false;
        try
        {
            for (var v = version; v < descriptor.SchemaVersion; v++)
            {
                var step = v;
                var upgrader = descriptor.Upgraders.FirstOrDefault(u => u.FromVersion == step)
                    ?? throw new InvalidOperationException($"No upgrader from schemaVersion {step} of '{descriptor.AggregateId}'.");
                stateNode = upgrader.Upgrade(stateNode)
                    ?? throw new InvalidOperationException($"The upgrader from schemaVersion {step} of '{descriptor.AggregateId}' returned null.");
                upgraded = true;
            }
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or OutOfMemoryException))
        {
            // An upgrader may throw anything (research R5, VERIFY V6): only its type is kept.
            return Failure(descriptor, playerId, AggregateReadFailureReason.UpgradeFailed, ex.GetType(), version);
        }

        if (upgraded)
        {
            _metrics.AggregateUpgradeRead(descriptor.AggregateId);
        }

        object state;
        byte[] canonical;
        try
        {
            var stateJson = JsonSerializer.SerializeToUtf8Bytes(stateNode, GameServerJson.Options);
            state = DeserializeState(stateJson, descriptor);

            // Re-serialize through the state type so change detection compares canonical forms (in the descriptor's format: a
            // compact aggregate loaded from a standard document is rewritten only when its state changes, FR-031).
            canonical = SerializeState(state, descriptor);
        }
        catch (Exception ex) when (IsDamage(ex))
        {
            return Failure(descriptor, playerId, AggregateReadFailureReason.Unreadable, ex.GetType(), version);
        }

        // A source document of a split carries its targets' entries until they are stored (FR-022); a damaged field is damage of the
        // document (reading it as "no entry" would let the next write drop the moved data).
        if (!TryReadCarried(content["splits"], out var carried))
        {
            return Failure(descriptor, playerId, AggregateReadFailureReason.Unreadable, typeof(JsonException), version);
        }

        loaded = new LoadedAggregate(descriptor, playerId, document, rev, version, upgraded, state, canonical, carriedSplits: carried);
        return null;
    }

    /// <summary>What reading a damaged envelope or state throws (VERIFY V6, the explicit list); anything else is a bug and propagates.</summary>
    private static bool IsDamage(Exception exception) =>
        exception is JsonException or NotSupportedException or InvalidOperationException or FormatException or OverflowException;

    private static AggregateReadFailure Failure(
        PlayerAggregateDescriptor descriptor,
        string playerId,
        AggregateReadFailureReason reason,
        Type exceptionType,
        int storedSchemaVersion) =>
        new(descriptor.AggregateId, playerId, reason, exceptionType.FullName ?? exceptionType.Name, storedSchemaVersion, descriptor.SchemaVersion);

    /// <summary>
    /// Builds the stored envelope for a new revision and returns it with its serialized size (the size the runner, CommitRules and
    /// the test kit measure, FR-022): <c>schemaVersion</c>, <c>rev</c>, <c>updatedAtUtc</c>, <c>state</c> and nothing else (FR-020).
    /// Game, environment, player and aggregate are given by the bucket, scope, collection and key.
    /// </summary>
    public static (JsonObject Document, int SizeBytes) BuildDocument(LoadedAggregate before, byte[] newStateJson, long newRev, DateTimeOffset now) =>
        BuildDocument(before, newStateJson, newRev, now, splits: null);

    /// <summary>
    /// <see cref="BuildDocument(LoadedAggregate, byte[], long, DateTimeOffset)"/> with the split entries a source carries (slice 026 FR-022):
    /// a fifth field <c>splits</c> after <c>state</c>, targets in ordinal order, only when <paramref name="splits"/> is not empty. The size
    /// includes it (checked against <see cref="PlayerAggregateDescriptor.HardBytes"/> like any document).
    /// </summary>
    internal static (JsonObject Document, int SizeBytes) BuildDocument(
        LoadedAggregate before,
        byte[] newStateJson,
        long newRev,
        DateTimeOffset now,
        IReadOnlyDictionary<string, CarriedSplit>? splits)
    {
        ArgumentNullException.ThrowIfNull(before);
        var document = new JsonObject
        {
            ["schemaVersion"] = before.Descriptor.SchemaVersion,
            ["rev"] = newRev,
            ["updatedAtUtc"] = FormatTime(now),
            ["state"] = JsonNode.Parse(newStateJson),
        };
        if (splits is { Count: > 0 })
        {
            document["splits"] = CarriedNode(splits);
        }

        var size = Encoding.UTF8.GetByteCount(document.ToJsonString(GameServerJson.Options));
        return (document, size);
    }

    /// <summary>The options of <paramref name="descriptor"/>'s <see cref="StateFormat"/>.</summary>
    private static JsonSerializerOptions StateOptions(PlayerAggregateDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return descriptor.StateFormat == StateFormat.Compact ? GameServerJson.CompactStorage : GameServerJson.Options;
    }

    /// <summary>The canonical state JSON of <paramref name="descriptor"/> (stored form and change-detection form).</summary>
    public static byte[] SerializeState(object state, PlayerAggregateDescriptor descriptor) =>
        JsonSerializer.SerializeToUtf8Bytes(state, descriptor.StateType, StateOptions(descriptor));

    public static object DeserializeState(ReadOnlySpan<byte> json, PlayerAggregateDescriptor descriptor) =>
        JsonSerializer.Deserialize(json, descriptor.StateType, StateOptions(descriptor))
        ?? throw new InvalidOperationException($"State of type {descriptor.StateType} deserialized to null.");

    public static string FormatTime(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);

    public static DateTimeOffset ParseTime(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
