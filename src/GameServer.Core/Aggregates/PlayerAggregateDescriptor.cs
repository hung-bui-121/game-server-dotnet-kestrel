using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace GameServer.Aggregates;

/// <summary>Upgrades the JSON state of an aggregate from <see cref="FromVersion"/> to FromVersion + 1 (DAT-02).</summary>
public interface IAggregateUpgrader
{
    int FromVersion { get; }

    JsonObject Upgrade(JsonObject state);
}

/// <summary>Upgrader built from a delegate.</summary>
public sealed class DelegateAggregateUpgrader(int fromVersion, Func<JsonObject, JsonObject> upgrade) : IAggregateUpgrader
{
    public int FromVersion { get; } = fromVersion;

    public JsonObject Upgrade(JsonObject state) => upgrade(state);
}

/// <summary>How the state of an aggregate is written to its document (slice 019 FR-030).</summary>
public enum StateFormat
{
    /// <summary>Every member is written, nulls and defaults included; timestamps are ISO strings.</summary>
    Standard,

    /// <summary>
    /// Members equal to their type's default (null, 0, false, the zero time) are left out and <see cref="DateTimeOffset"/> members
    /// are written as Unix milliseconds (UTC; reads accept ISO strings too, so switching needs no upgrader). Only for a state type
    /// where an absent member reads back as its type's default: no member initializer or constructor default other than the type's
    /// default (the test kit's <c>StorageConformance.Check</c> finds them) and no <c>required</c> member (refused at startup).
    /// </summary>
    Compact,
}

/// <summary>Registration of one player aggregate stored in collection <c>pa_&lt;id&gt;</c> (DAT-09).</summary>
public abstract partial class PlayerAggregateDescriptor
{
    public const int DefaultWarnBytes = 32 * 1024;
    public const int DefaultHardBytes = 64 * 1024;

    protected PlayerAggregateDescriptor(
        string aggregateId,
        Type stateType,
        int schemaVersion,
        bool clientVisible,
        IReadOnlyList<IAggregateUpgrader>? upgraders,
        int warnBytes,
        int hardBytes)
    {
        AggregateId = aggregateId;
        StateType = stateType;
        SchemaVersion = schemaVersion;
        ClientVisible = clientVisible;
        Upgraders = upgraders ?? [];
        WarnBytes = warnBytes;
        HardBytes = hardBytes;
    }

    public string AggregateId { get; }

    public Type StateType { get; }

    public int SchemaVersion { get; }

    public bool ClientVisible { get; }

    public IReadOnlyList<IAggregateUpgrader> Upgraders { get; }

    public int WarnBytes { get; }

    public int HardBytes { get; }

    /// <summary>Stored state format; <see cref="StateFormat.Standard"/> unless the registration opts in to compact (FR-030).</summary>
    public StateFormat StateFormat { get; init; }

    /// <summary>
    /// A state of <see cref="StateType"/> with every member set, for the startup round trip of a <see cref="StateFormat.Compact"/>
    /// aggregate (slice 019 FR-032, review r2 m2). Null: the check builds one from the member types; set it when a member type has no
    /// built-in sample value (startup names the type). Called once per host start; ignored for a standard aggregate.
    /// </summary>
    public Func<object>? CompactSample { get; init; }

    /// <summary>
    /// The aggregate this one was split from (slice 026, FG-062); null for an aggregate that was never split out of another. See
    /// <see cref="AggregateSplit"/> for the read and write rules and when the declaration may be removed.
    /// </summary>
    public AggregateSplit? SplitFrom { get; init; }

    /// <summary>Collection holding this aggregate: <c>pa_&lt;aggregateId&gt;</c>.</summary>
    public string Collection => CollectionFor(AggregateId);

    public static string CollectionFor(string aggregateId) => "pa_" + aggregateId;

    public abstract object CreateDefault();

    public static bool IsValidId(string id) => IdPattern().IsMatch(id);

    [GeneratedRegex("^[a-z][a-z0-9_]{1,31}$")]
    private static partial Regex IdPattern();
}

/// <summary>Typed aggregate registration. <typeparamref name="TState"/> must round-trip through System.Text.Json.</summary>
public sealed class PlayerAggregateDescriptor<TState> : PlayerAggregateDescriptor
    where TState : class
{
    private readonly Func<TState> _createDefault;

    public PlayerAggregateDescriptor(
        string aggregateId,
        int schemaVersion,
        bool clientVisible,
        Func<TState> createDefault,
        IReadOnlyList<IAggregateUpgrader>? upgraders = null,
        int warnBytes = DefaultWarnBytes,
        int hardBytes = DefaultHardBytes)
        : base(aggregateId, typeof(TState), schemaVersion, clientVisible, upgraders, warnBytes, hardBytes)
    {
        _createDefault = createDefault;
    }

    public override object CreateDefault() => _createDefault();
}
