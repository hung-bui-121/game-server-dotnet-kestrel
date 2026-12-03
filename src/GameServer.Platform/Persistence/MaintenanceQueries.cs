using System.Text.Json;
using GameServer.Aggregates;
using GameServer.Platform.Aggregates;

namespace GameServer.Platform.Persistence;

/// <summary>
/// How the time field of a <see cref="DueQuery"/> was written; the query value is written the same way so the field's order equals
/// time order. A <see cref="DateTimeOffset"/> member of aggregate state (<c>state.*</c> of a <c>pa_*</c> collection) takes the format
/// of its aggregate's <see cref="StateFormat"/> (<see cref="DueQuery.StateTimeFormat"/>); the store refuses any other (slice 019
/// review r1 M7). A state member of another type (a string the module formats itself) keeps any format (review r2 m1).
/// </summary>
public enum DueTimeFormat
{
    /// <summary><see cref="AggregateDocumentSerializer.FormatTime"/> (<c>yyyy-MM-ddTHH:mm:ss.fffZ</c>): platform documents.</summary>
    Platform,

    /// <summary>
    /// System.Text.Json <see cref="DateTimeOffset"/> at offset 0 (<c>2026-11-29T10:00:00+00:00</c>): state of a
    /// <see cref="StateFormat.Standard"/> aggregate written from <c>IClock.UtcNow</c>.
    /// </summary>
    Json,

    /// <summary>
    /// Unix milliseconds (a JSON number): state of a <see cref="StateFormat.Compact"/> aggregate (slice 019 FR-030). The query also
    /// matches the <see cref="Json"/> strings a document written before its aggregate switched to compact still holds (FR-031):
    /// numbers first, then those strings, each oldest first. The strings get <see cref="DueQuery.LegacyStringShare"/> of the limit
    /// before the numbers, so a backlog of due numbers cannot starve them (review r2 m4).
    /// </summary>
    UnixMilliseconds,
}

/// <summary>
/// Documents whose <paramref name="DueField"/> (a time in <paramref name="Format"/>) is &lt;= <paramref name="Now"/> and whose
/// <paramref name="UnsetField"/> (when given) is missing or null; oldest first, then by key; at most <paramref name="Limit"/>;
/// read at RequestPlus. Needs a partial index on <paramref name="DueField"/> with the same unset predicate (PERF-07). A field
/// holding another JSON type than the format writes never matches.
/// </summary>
public sealed record DueQuery(
    string Collection,
    string DueField,
    DateTimeOffset Now,
    int Limit,
    string? UnsetField = null,
    DueTimeFormat Format = DueTimeFormat.Platform)
{
    /// <summary>Aggregate documents keep the serialized state under this member; the envelope around it is platform format.</summary>
    private const string StateFieldPrefix = "state.";

    /// <summary><see cref="LegacyStringShare"/> = <see cref="Limit"/> / this, at least 1: a tenth of each batch.</summary>
    private const int LegacyStringShareDivisor = 10;

    /// <summary>
    /// Rows of a <see cref="DueTimeFormat.UnixMilliseconds"/> query reserved for the legacy ISO strings, read before the numbers:
    /// <c>max(1, Limit / 10)</c> (review r2 m4). The numbers take <see cref="Limit"/> minus the strings found; strings fill whatever
    /// the numbers leave. Legacy strings are a finite set (a compact aggregate writes only numbers), so each batch drains at least
    /// one of them, and the numbers get at least <c>Limit - max(1, Limit / 10)</c> rows of a full batch.
    /// </summary>
    public int LegacyStringShare => Math.Max(1, Limit / LegacyStringShareDivisor);

    /// <summary>
    /// Query value compared with a string field, in the field's own format; for <see cref="DueTimeFormat.UnixMilliseconds"/> the
    /// <see cref="DueTimeFormat.Json"/> string a document written before the switch to compact holds.
    /// </summary>
    public string NowValue => Format switch
    {
        DueTimeFormat.Platform => AggregateDocumentSerializer.FormatTime(Now),
        _ => JsonSerializer.Serialize(Now.ToOffset(TimeSpan.Zero), GameServerJson.Options).Trim('"'),
    };

    /// <summary>Query value compared with a number field (<see cref="DueTimeFormat.UnixMilliseconds"/>).</summary>
    public long NowMilliseconds => Now.ToUnixTimeMilliseconds();

    /// <summary>The format the state of an aggregate stored as <paramref name="format"/> writes its <see cref="DateTimeOffset"/> members in.</summary>
    public static DueTimeFormat StateTimeFormat(StateFormat format) =>
        format == StateFormat.Compact ? DueTimeFormat.UnixMilliseconds : DueTimeFormat.Json;

    /// <summary>
    /// Refuses a malformed query and, given the state type and format of each aggregate collection (<see cref="IStateFormatAwareStore"/>),
    /// a <see cref="DateTimeOffset"/> state member queried in another format than its aggregate writes: compared across JSON types
    /// the field never matches, so the job would silently never find a due document (review r1 M7). Only such a member: the serializer
    /// writes it, while a string member holds whatever format the module wrote into it (review r2 m1).
    /// </summary>
    public void Validate(IReadOnlyDictionary<string, AggregateStateStorage>? aggregateStates = null)
    {
        MaintenanceQueryRules.ValidateCollection(Collection);
        MaintenanceQueryRules.ValidateField(DueField);
        if (UnsetField is not null)
        {
            MaintenanceQueryRules.ValidateField(UnsetField);
        }

        MaintenanceQueryRules.ValidateLimit(Limit);
        if (aggregateStates is not null
            && aggregateStates.TryGetValue(Collection, out var storage)
            && DueField.StartsWith(StateFieldPrefix, StringComparison.Ordinal)
            && StateTimeFormat(storage.Format) is var expected
            && expected != Format
            && IsTimeMember(storage.StateType, DueField[StateFieldPrefix.Length..]))
        {
            throw new ArgumentException(
                $"Due query on '{Collection}'.{DueField} uses DueTimeFormat.{Format}, but the aggregate's state is stored {storage.Format} and " +
                $"writes its times as {expected}: the compare would never match. Fix: query it with DueTimeFormat.{expected} " +
                "(DueQuery.StateTimeFormat(descriptor.StateFormat)).");
        }
    }

    /// <summary>True when <paramref name="jsonPath"/> names a <see cref="DateTimeOffset"/> (or nullable) member of <paramref name="stateType"/>.</summary>
    private static bool IsTimeMember(Type stateType, string jsonPath) =>
        StateMembers.Of(stateType).ResolveJson(jsonPath, out var member)
        && (Nullable.GetUnderlyingType(member.Node.Type) ?? member.Node.Type) == typeof(DateTimeOffset);
}

/// <summary>The state type and stored format of one aggregate collection, as the maintenance store is told them at startup.</summary>
public sealed record AggregateStateStorage(Type StateType, StateFormat Format);

/// <summary>
/// Keys of documents whose <paramref name="Field"/> equals <paramref name="Value"/> (a string); ordered by key; keys greater
/// than <paramref name="AfterKey"/> when given (paging over documents a job does not change); at most <paramref name="Limit"/>;
/// RequestPlus.
/// </summary>
public sealed record ReferenceQuery(string Collection, string Field, string Value, int Limit, string? AfterKey = null)
{
    public void Validate()
    {
        MaintenanceQueryRules.ValidateCollection(Collection);
        MaintenanceQueryRules.ValidateField(Field);
        MaintenanceQueryRules.ValidateLimit(Limit);
    }
}

/// <summary>Bounded maintenance queries for jobs (PERF-07: N1QL only outside the hot path). Couchbase and in-memory.</summary>
public interface IMaintenanceQueryStore
{
    /// <summary>
    /// Documents of <see cref="DueQuery"/> with their committed content (no write handle). Throws <see cref="ArgumentException"/>
    /// for a query <see cref="DueQuery.Validate"/> refuses.
    /// </summary>
    Task<IReadOnlyList<StoredDocument>> QueryDueAsync(DueQuery query, CancellationToken cancellationToken);

    Task<IReadOnlyList<DocumentKey>> QueryReferencesAsync(ReferenceQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// Maintenance store told at startup the state type and format of every aggregate collection (<c>pa_*</c>), so a due query on a
/// time member of the state in the wrong <see cref="DueTimeFormat"/> fails on its first run instead of never finding a document
/// (review r1 M7, r2 m1).
/// </summary>
public interface IStateFormatAwareStore
{
    void UseAggregateStates(IReadOnlyDictionary<string, AggregateStateStorage> states);
}

internal static class MaintenanceQueryRules
{
    /// <summary>Upper bound of one maintenance query (a job pages by re-querying after it processed a batch).</summary>
    public const int MaxLimit = 1000;

    public static void ValidateCollection(string collection)
    {
        if (!PagedQuery.IsValidCollection(collection))
        {
            throw new ArgumentException($"Invalid collection name '{collection}'.", nameof(collection));
        }
    }

    public static void ValidateField(string field)
    {
        // Field paths are spliced into N1QL: dotted identifiers only (no query injection).
        if (!PagedQuery.IsValidField(field))
        {
            throw new ArgumentException($"Invalid field path '{field}'.", nameof(field));
        }
    }

    public static void ValidateLimit(int limit)
    {
        if (limit is < 1 or > MaxLimit)
        {
            throw new ArgumentOutOfRangeException(nameof(limit), limit, $"Limit must be 1..{MaxLimit}.");
        }
    }
}
