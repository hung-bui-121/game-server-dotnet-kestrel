using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>Slice 019 US4 (FG-050 a, b): the opt-in compact state format (FR-030, FR-031, FR-033).</summary>
public sealed class CompactStateTests : IDisposable
{
    private const string PlayerId = "p1";

    /// <summary>2026-01-02T03:04:05.006Z = 1767323045006 Unix ms.</summary>
    private static readonly DateTimeOffset Started = new(2026, 1, 2, 3, 4, 5, 6, TimeSpan.Zero);

    private readonly RunnerHarness _h = new(null, CompactAggregates.Module());

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task A_compact_write_leaves_out_defaults_and_stores_times_as_unix_milliseconds()
    {
        var state = new CompactState { Count = 2, StartedAtUtc = Started, Tags = ["a"] };

        (await Set(CompactAggregates.Compact, state)).Code.ShouldBe(CoreErrorCodes.Ok);

        Stored(CompactAggregates.Compact)["state"]!.ToJsonString().ShouldBe("""{"count":2,"startedAtUtc":1767323045006,"tags":["a"]}""");
        Read().ShouldBe(Standard(state));
    }

    [Fact]
    public async Task A_compact_nullable_time_is_milliseconds_when_set()
    {
        var seen = Started.AddMinutes(1);

        await Set(CompactAggregates.Compact, new CompactState { SeenAtUtc = seen, Note = "n" });

        Stored(CompactAggregates.Compact)["state"]!.ToJsonString().ShouldBe("""{"note":"n","seenAtUtc":1767323105006,"tags":[]}""");
    }

    /// <summary>FR-033: the standard format keeps the v0.7.0 bytes (nulls, defaults and ISO times written).</summary>
    [Fact]
    public async Task A_standard_write_keeps_the_v070_state_bytes()
    {
        const string Golden = """{"note":null,"count":0,"startedAtUtc":"2026-01-02T03:04:05.006+00:00","seenAtUtc":null,"tags":["a"]}""";
        var state = new CompactState { StartedAtUtc = Started, Tags = ["a"] };

        Encoding.UTF8.GetString(AggregateDocumentSerializer.SerializeState(state, CompactAggregates.StandardDescriptor)).ShouldBe(Golden);
        await Set(CompactAggregates.Standard, state);
        JsonNode.DeepEquals(Stored(CompactAggregates.Standard)["state"], JsonNode.Parse(Golden)).ShouldBeTrue();
    }

    /// <summary>FR-033 on a framework aggregate: the profile stays standard.</summary>
    [Fact]
    public void The_profile_keeps_the_v070_state_bytes()
    {
        var profile = new ProfileState
        {
            DisplayName = "Ann",
            SessionEpoch = 3,
            Ban = new BanInfo { Reason = "r", UntilUtc = Started, Actor = "gm" },
            Identities = ["guest:x"],
        };

        Encoding.UTF8.GetString(AggregateDocumentSerializer.SerializeState(profile, IdentityAggregates.ProfileDescriptor)).ShouldBe(
            """{"displayName":"Ann","sessionEpoch":3,"ban":{"reason":"r","untilUtc":"2026-01-02T03:04:05.006+00:00","scope":["login"],"actor":"gm"}""" +
            ""","deleted":null,"identities":["guest:x"]}""");
    }

    /// <summary>FR-031: switching to compact needs no upgrader; nothing is rewritten until the state changes.</summary>
    [Fact]
    public async Task A_compact_aggregate_reads_a_standard_document_and_rewrites_it_only_on_a_change()
    {
        var key = new DocumentKey(CompactAggregates.CompactDescriptor.Collection, PlayerId);
        var old = new JsonObject
        {
            ["gameId"] = "test",
            ["environmentId"] = "dev",
            ["playerId"] = PlayerId,
            ["aggregateId"] = CompactAggregates.Compact,
            ["schemaVersion"] = 1,
            ["rev"] = 3,
            ["createdAtUtc"] = "2026-01-01T00:00:00.000Z",
            ["updatedAtUtc"] = "2026-01-01T00:00:00.000Z",
            ["state"] = JsonNode.Parse("""{"note":null,"count":0,"startedAtUtc":"2026-01-02T03:04:05.006+00:00","seenAtUtc":null,"tags":["a"]}"""),
        };
        _h.Store.Seed(key, old);
        var expected = new CompactState { StartedAtUtc = Started, Tags = ["a"] };

        Read().ShouldBe(Standard(expected));

        await Set(CompactAggregates.Compact, expected);
        Stored(CompactAggregates.Compact).ToJsonString().ShouldBe(old.ToJsonString());

        await Set(CompactAggregates.Compact, expected with { Count = 1 });
        var stored = Stored(CompactAggregates.Compact);
        stored.Select(p => p.Key).ShouldBe(["schemaVersion", "rev", "updatedAtUtc", "state"]);
        stored["rev"]!.GetValue<long>().ShouldBe(4);
        stored["state"]!.ToJsonString().ShouldBe("""{"count":1,"startedAtUtc":1767323045006,"tags":["a"]}""");
    }

    [Fact]
    public void A_compact_time_reads_milliseconds_iso_strings_and_dictionary_keys()
    {
        var options = GameServerJson.CompactStorage;

        JsonSerializer.Deserialize<DateTimeOffset>("1767323045006", options).ShouldBe(Started);
        JsonSerializer.Deserialize<DateTimeOffset>("\"2026-01-02T03:04:05.006+00:00\"", options).ShouldBe(Started);
        JsonSerializer.Deserialize<DateTimeOffset>("\"2026-01-02T10:04:05.006+07:00\"", options).ShouldBe(Started);
        JsonSerializer.Deserialize<DateTimeOffset?>("null", options).ShouldBeNull();
        JsonSerializer.Deserialize<DateTimeOffset?>("1767323045006", options).ShouldBe(Started);

        var keyed = new Dictionary<DateTimeOffset, int> { [Started] = 1 };
        JsonSerializer.Serialize(keyed, options).ShouldBe("""{"1767323045006":1}""");
        JsonSerializer.Deserialize<Dictionary<DateTimeOffset, int>>("""{"2026-01-02T03:04:05.006+00:00":1}""", options)!.ShouldContainKey(Started);
        JsonSerializer.Deserialize<Dictionary<DateTimeOffset, int>>("""{"1767323045006":1}""", options)!.ShouldContainKey(Started);
    }

    /// <summary>A stored time out of range or of the wrong kind is a damaged document (AGGREGATE_UNREADABLE), not a crash.</summary>
    [Theory]
    [InlineData("9223372036854775807")]
    [InlineData("true")]
    public void A_damaged_compact_time_is_an_unreadable_aggregate(string startedAtUtc)
    {
        var document = new StoredDocument(
            new DocumentKey(CompactAggregates.CompactDescriptor.Collection, PlayerId),
            new JsonObject { ["schemaVersion"] = 1, ["rev"] = 1, ["state"] = JsonNode.Parse($$"""{"startedAtUtc":{{startedAtUtc}}}""") },
            handle: null);

        _h.Serializer.TryLoad(CompactAggregates.CompactDescriptor, PlayerId, document, out _, out var failure).ShouldBeFalse();

        failure!.Reason.ShouldBe(AggregateReadFailureReason.Unreadable);
        failure.ExceptionType.ShouldBe(typeof(JsonException).FullName);
    }

    /// <summary>
    /// Review r1 M7: a due query on a compact aggregate's time finds the Unix milliseconds it writes and the ISO string a document
    /// written before the switch still holds; told the registry's state formats, the store refuses the ISO format there. Review r2
    /// m1: a string member (a time a module formats itself) is queried in the format it holds.
    /// </summary>
    [Fact]
    public async Task A_due_query_on_a_compact_time_finds_milliseconds_and_iso_strings_left_by_the_standard_format()
    {
        var collection = CompactAggregates.CompactDescriptor.Collection;
        await _h.RunAsync(SetCompactHandler.Descriptor.Operation, new SetCompact(CompactAggregates.Compact, new CompactState { StartedAtUtc = Started }), "p-due");
        await _h.RunAsync(
            SetCompactHandler.Descriptor.Operation, new SetCompact(CompactAggregates.Compact, new CompactState { StartedAtUtc = Started.AddHours(1) }), "p-later");
        _h.Store.Seed(
            new DocumentKey(collection, "p-old"),
            new JsonObject
            {
                ["schemaVersion"] = 1,
                ["rev"] = 1,
                ["state"] = JsonNode.Parse("""{"note":null,"count":0,"startedAtUtc":"2026-01-01T00:00:00+00:00","seenAtUtc":null,"tags":[]}"""),
            });
        _h.Store.UseAggregateStates(_h.Registry.AggregateStates());
        var now = Started.AddMinutes(1);
        var format = DueQuery.StateTimeFormat(CompactAggregates.CompactDescriptor.StateFormat);

        var due = await _h.Store.QueryDueAsync(new DueQuery(collection, "state.startedAtUtc", now, 10, Format: format), CancellationToken.None);

        due.Select(d => d.Key.Key).ShouldBe(["p-due", "p-old"]);
        await Should.ThrowAsync<ArgumentException>(
            () => _h.Store.QueryDueAsync(new DueQuery(collection, "state.startedAtUtc", now, 10, Format: DueTimeFormat.Json), CancellationToken.None));

        await Set(CompactAggregates.Compact, new CompactState { Note = AggregateDocumentSerializer.FormatTime(Started) });
        var notes = await _h.Store.QueryDueAsync(new DueQuery(collection, "state.note", now, 10, Format: DueTimeFormat.Platform), CancellationToken.None);
        notes.Select(d => d.Key.Key).ShouldBe([PlayerId]);
    }

    private Task<CommandExecution> Set(string aggregateId, CompactState state) =>
        _h.RunAsync(SetCompactHandler.Descriptor.Operation, new SetCompact(aggregateId, state), PlayerId);

    /// <summary>The compact aggregate as the runner loads it (hidden, so not in a snapshot), in the standard JSON (records compare lists by reference).</summary>
    private string Read()
    {
        var key = new DocumentKey(CompactAggregates.CompactDescriptor.Collection, PlayerId);
        return Standard((CompactState)_h.Serializer.Load(CompactAggregates.CompactDescriptor, PlayerId, new StoredDocument(key, _h.Store.Peek(key)!, handle: null)).State);
    }

    private static string Standard(CompactState state) => JsonSerializer.Serialize(state, GameServerJson.Options);

    private JsonObject Stored(string aggregateId) =>
        _h.Store.Peek(new DocumentKey(GameServer.Aggregates.PlayerAggregateDescriptor.CollectionFor(aggregateId), PlayerId))!;
}
