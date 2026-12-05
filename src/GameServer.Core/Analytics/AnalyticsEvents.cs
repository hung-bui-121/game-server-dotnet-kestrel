using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GameServer.Commands;

namespace GameServer.Analytics;

/// <summary>Which type fields an analytics event leaves out of its payload and its line (slice 025, FG-064 b).</summary>
public enum AnalyticsFieldOmission
{
    /// <summary>Top-level members whose value is null (the rule before slice 025, and the default).</summary>
    Null = 0,

    /// <summary>
    /// Recursively: object members whose value is null, <c>""</c>, <c>false</c>, an array with no item, or an object that is empty
    /// once pruned. Numbers are kept (0 included). Array items keep their positions: an object item is pruned and may become
    /// <c>{}</c>; null, <c>""</c> and <c>false</c> items stay.
    /// </summary>
    Empty = 1,
}

/// <summary>
/// Analytics event type (ANA-01): stream and file name, schema version of its fields, and the owner-chosen name of the
/// time field (<c>chargeTime</c>, <c>activeTime</c>; the record also carries <c>{TimeField}Utc</c>).
/// </summary>
public sealed record AnalyticsEventType(string Name, int SchemaVersion, string TimeField)
{
    private const int MaxNameLength = 32;

    /// <summary>
    /// Fields left out of the stored payload and of the line (slice 025, FG-064 b): <see cref="AnalyticsFieldOmission.Null"/>
    /// (default) drops top-level nulls; <see cref="AnalyticsFieldOmission.Empty"/> also drops empty strings, <c>false</c>, empty
    /// arrays and objects, recursively (see <see cref="AnalyticsFields.Omit"/>). Applied once, when the event is added; it is not
    /// stored in the outbox payload.
    /// </summary>
    public AnalyticsFieldOmission Omit { get; init; }

    /// <summary><c>^[a-z][a-z0-9_]{0,31}$</c> (the name is part of file names, so it never contains <c>-</c>).</summary>
    public static bool IsValidName(string? name)
    {
        if (name is not { Length: > 0 and <= MaxNameLength } || !char.IsAsciiLetterLower(name[0]))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '_')
            {
                return false;
            }
        }

        return true;
    }

    /// <summary><c>^[a-z][A-Za-z0-9]{0,31}$</c> (camelCase JSON name).</summary>
    public static bool IsValidTimeField(string? name)
    {
        if (name is not { Length: > 0 and <= MaxNameLength } || !char.IsAsciiLetterLower(name[0]))
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!char.IsAsciiLetterOrDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Throws <see cref="ArgumentException"/> naming the invalid part (a module bug, never a player input).</summary>
    public static void ThrowIfInvalid(AnalyticsEventType? type)
    {
        ArgumentNullException.ThrowIfNull(type);
        if (!IsValidName(type.Name))
        {
            throw new ArgumentException($"Analytics event name '{type.Name}' must match ^[a-z][a-z0-9_]{{0,31}}$.", nameof(type));
        }

        if (type.SchemaVersion < 1)
        {
            throw new ArgumentException($"Analytics event '{type.Name}' has schema version {type.SchemaVersion}; it must be >= 1.", nameof(type));
        }

        if (!IsValidTimeField(type.TimeField))
        {
            throw new ArgumentException($"Analytics event '{type.Name}' time field '{type.TimeField}' must match ^[a-z][A-Za-z0-9]{{0,31}}$.", nameof(type));
        }
    }
}

/// <summary>The omission rules of <see cref="AnalyticsFieldOmission"/> (slice 025, FG-064 b).</summary>
public static class AnalyticsFields
{
    /// <summary>Removes, in place, the members <paramref name="omission"/> leaves out of <paramref name="fields"/>.</summary>
    public static void Omit(JsonObject fields, AnalyticsFieldOmission omission)
    {
        ArgumentNullException.ThrowIfNull(fields);
        switch (omission)
        {
            case AnalyticsFieldOmission.Null:
                RemoveWhere(fields, value => value is null);
                break;
            case AnalyticsFieldOmission.Empty:
                PruneEmpty(fields);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(omission), omission, "Unknown analytics field omission.");
        }
    }

    private static void PruneEmpty(JsonObject node)
    {
        foreach (var (_, value) in node)
        {
            PruneChildren(value);
        }

        RemoveWhere(node, IsEmpty);
    }

    /// <summary>Prunes the objects inside a value; array items themselves are never removed (positions matter).</summary>
    private static void PruneChildren(JsonNode? value)
    {
        switch (value)
        {
            case JsonObject child:
                PruneEmpty(child);
                break;
            case JsonArray array:
                foreach (var item in array)
                {
                    PruneChildren(item);
                }

                break;
        }
    }

    /// <remarks>
    /// A hand-built <see cref="JsonValue"/> may hold a CLR value that serializes as a string without being one
    /// (<see cref="DateTimeOffset"/>, <see cref="Guid"/>, <see cref="char"/>): only a value readable as a <see cref="string"/> can be
    /// <c>""</c>, so <c>TryGetValue</c> is used (025 review r1 m2; <c>GetValue&lt;string&gt;</c> throws for those).
    /// </remarks>
    private static bool IsEmpty(JsonNode? value) => value switch
    {
        null => true,
        JsonObject child => child.Count == 0,
        JsonArray array => array.Count == 0,
        JsonValue scalar => scalar.GetValueKind() switch
        {
            JsonValueKind.String => scalar.TryGetValue<string>(out var text) && text.Length == 0,
            JsonValueKind.False => true,
            JsonValueKind.Null => true,
            _ => false,
        },
        _ => false,
    };

    private static void RemoveWhere(JsonObject node, Func<JsonNode?, bool> predicate)
    {
        foreach (var name in node.Where(p => predicate(p.Value)).Select(p => p.Key).ToArray())
        {
            node.Remove(name);
        }
    }
}

/// <summary>
/// Payload of an outbox entry of kind <see cref="AnalyticsOutbox.Kind"/>: self-describing, so one platform consumer serves
/// every event type. It holds no player id; the envelope (player, time, ids) is derived from the receipt at delivery.
/// </summary>
public sealed record AnalyticsOutboxEvent(string Event, int SchemaVersion, string TimeField, object Fields);

/// <summary>At-least-once analytics events committed with a command (ANA-01, JOB-02).</summary>
public static class AnalyticsOutbox
{
    /// <summary>Outbox kind consumed by the platform analytics consumer; reserved (a second consumer fails startup).</summary>
    public const string Kind = "analytics";

    /// <summary>Type-specific fields: camelCase unless named explicitly, null values left out (receipt size, FR-012).</summary>
    private static readonly JsonSerializerOptions FieldOptions = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Records an analytics event inside the current command (at-least-once, committed with it). At delivery the platform
    /// adds the envelope: userID = the receipt's player, time = the receipt commit time, event id, game, environment, zone, the
    /// command's <c>operation</c> and — when another actor than the player ran it — <c>actorId</c> (slice 025; never on a record of the
    /// command's counterparty, slice 028; a field with either
    /// name is then ignored). <paramref name="fields"/> must serialize to a JSON object; the members
    /// <see cref="AnalyticsEventType.Omit"/> names are not stored (null ones by default). Throws
    /// <see cref="ArgumentException"/> for an invalid type or fields (a module bug: the command fails INTERNAL, nothing commits).
    /// </summary>
    public static void AddAnalyticsEvent(this ICommandContext context, AnalyticsEventType type, object fields)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.AddOutbox(Kind, Build(type, fields));
    }

    /// <summary>
    /// <see cref="AddAnalyticsEvent(ICommandContext, AnalyticsEventType, object)"/> about <paramref name="forPlayerId"/> (slice 028,
    /// FG-047 d): the actor's player (same record as the overload without it) or the command's counterparty, whose record then has
    /// <c>userID</c> = <paramref name="forPlayerId"/> and <b>no</b> <c>actorId</c> (the actor's id never lands in another player's record).
    /// Any other id throws <see cref="InvalidOperationException"/> (a module bug: <c>INTERNAL</c>, nothing commits).
    /// </summary>
    public static void AddAnalyticsEvent(this ICommandContext context, AnalyticsEventType type, object fields, string forPlayerId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(forPlayerId);
        context.AddOutbox(Kind, Build(type, fields), forPlayerId);
    }

    /// <summary>The entry payload of an analytics event, shared with the adapter outbox of transaction adapters (slice 028 FR-060).</summary>
    internal static AnalyticsOutboxEvent Build(AnalyticsEventType type, object fields)
    {
        ArgumentNullException.ThrowIfNull(fields);
        AnalyticsEventType.ThrowIfInvalid(type);
        if (JsonSerializer.SerializeToNode(fields, fields.GetType(), FieldOptions) is not JsonObject node)
        {
            throw new ArgumentException($"Fields of analytics event '{type.Name}' must serialize to a JSON object.", nameof(fields));
        }

        // A JsonObject passed as is keeps its null values through serialization: the omission drops them here.
        AnalyticsFields.Omit(node, type.Omit);
        return new AnalyticsOutboxEvent(type.Name, type.SchemaVersion, type.TimeField, node);
    }
}
