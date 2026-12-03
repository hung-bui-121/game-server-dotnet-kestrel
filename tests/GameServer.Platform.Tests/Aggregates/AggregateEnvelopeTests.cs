using System.Text;
using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>Slice 019 US3 (FG-050): the aggregate envelope is <c>{schemaVersion, rev, updatedAtUtc, state}</c> (FR-020..FR-022).</summary>
public sealed class AggregateEnvelopeTests : IDisposable
{
    private const string PlayerId = "p_1tzepx0m0n9zayjy487psr79a0";

    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, 6, TimeSpan.Zero);

    private readonly RunnerHarness _h = new();

    public void Dispose() => _h.Dispose();

    [Fact]
    public void The_envelope_has_schema_version_rev_update_time_and_state_only()
    {
        var before = _h.Serializer.Load(IdentityAggregates.ProfileDescriptor, PlayerId, document: null);
        var json = AggregateDocumentSerializer.SerializeState(new ProfileState { DisplayName = "Ann" }, IdentityAggregates.ProfileDescriptor);

        var (document, size) = AggregateDocumentSerializer.BuildDocument(before, json, 1, Now);

        document.ToJsonString().ShouldBe(
            """{"schemaVersion":1,"rev":1,"updatedAtUtc":"2026-01-02T03:04:05.006Z","state":""" + Encoding.UTF8.GetString(json) + "}");
        size.ShouldBe(Encoding.UTF8.GetByteCount(document.ToJsonString()));
    }

    /// <summary>
    /// The measured saving per document (SC-003: at least 90 B): the v0.7.0 envelope of the same state with game "test",
    /// environment "dev" and a real player id is 146 bytes longer; longer game or environment ids save more.
    /// </summary>
    [Fact]
    public void The_envelope_is_146_bytes_smaller_than_the_v070_envelope()
    {
        var before = _h.Serializer.Load(IdentityAggregates.ProfileDescriptor, PlayerId, document: null);
        var json = AggregateDocumentSerializer.SerializeState(new ProfileState { DisplayName = "Ann", SessionEpoch = 4 }, IdentityAggregates.ProfileDescriptor);
        var (_, size) = AggregateDocumentSerializer.BuildDocument(before, json, 5, Now);

        var v070 = V070Document(IdentityAggregates.Profile, 1, 5, JsonNode.Parse(json)!);
        var v070Size = Encoding.UTF8.GetByteCount(v070.ToJsonString());

        (size - json.Length).ShouldBe(78);
        (v070Size - size).ShouldBe(146);
    }

    [Fact]
    public async Task A_v070_document_loads_and_its_next_write_drops_the_old_fields()
    {
        var key = new DocumentKey("pa_counter", PlayerId);
        _h.Store.Seed(key, V070Document(CounterAggregates.Counter, 2, 3, new JsonObject { ["value"] = 7, ["increments"] = 2 }));

        var counter = (await _h.Snapshots.ReadAsync(PlayerId, ["counter"], CancellationToken.None)).ShouldHaveSingleItem();
        counter.Rev.ShouldBe(3);
        counter.Upgraded.ShouldBeFalse();
        ((CounterState)counter.State).ShouldBe(new CounterState { Value = 7, Increments = 2 });

        (await _h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null), PlayerId)).Code.ShouldBe(CoreErrorCodes.Ok);

        var stored = _h.Store.Peek(key)!;
        stored.Select(p => p.Key).ShouldBe(["schemaVersion", "rev", "updatedAtUtc", "state"]);
        stored["rev"]!.GetValue<long>().ShouldBe(4);
        stored["state"]!.ToJsonString().ShouldBe("""{"value":8,"increments":3}""");
    }

    /// <summary>The v0.7.0 envelope (<c>BuildDocument</c> before slice 019) of game "test", environment "dev".</summary>
    private static JsonObject V070Document(string aggregateId, int schemaVersion, long rev, JsonNode state) => new()
    {
        ["gameId"] = "test",
        ["environmentId"] = "dev",
        ["playerId"] = PlayerId,
        ["aggregateId"] = aggregateId,
        ["schemaVersion"] = schemaVersion,
        ["rev"] = rev,
        ["createdAtUtc"] = "2025-12-30T00:00:00.000Z",
        ["updatedAtUtc"] = "2026-01-02T03:04:05.006Z",
        ["state"] = state,
    };
}
