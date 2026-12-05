using System.Text.Json.Nodes;
using GameServer.Analytics;
using GameServer.Platform.Analytics;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Testing;
using GameServer.Platform.Tests.Analytics;
using GameServer.Platform.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace GameServer.Platform.Tests.Outbox;

/// <summary>
/// Slice 028 T012 (FR-013, FR-015): an outbox entry may name its own player (the counterparty of a command). The receipt stores
/// <c>playerId</c> on that entry only, the delivery is for that player, its analytics record has that <c>userID</c> and no
/// <c>actorId</c>, and the GM audit projection stores that player (so its purge anonymizes the row) and keeps the actor.
/// </summary>
public sealed class OutboxEntryPlayerTests
{
    private const string ReceiptId = "q8Zr0bKk3Gm1v7yQx2TfLw5sNc9HdA4e";
    private const string CommittedAt = "2026-10-30T14:05:09.123Z";

    [Fact]
    public void An_entry_without_a_player_serializes_as_before_and_one_with_a_player_adds_it_alone()
    {
        var plain = new OutboxEntry(ReceiptId + ":0", "analytics", new JsonObject { ["a"] = 1 });
        var named = plain with { EntryId = ReceiptId + ":1", PlayerId = "p_other" };

        var json = System.Text.Json.JsonSerializer.SerializeToNode(new[] { plain, named }, GameServerJson.Options)!.AsArray();

        json[0]!.ToJsonString().ShouldBe($"{{\"entryId\":\"{ReceiptId}:0\",\"kind\":\"analytics\",\"payload\":{{\"a\":1}}}}");
        json[1]!.ToJsonString().ShouldBe($"{{\"entryId\":\"{ReceiptId}:1\",\"kind\":\"analytics\",\"payload\":{{\"a\":1}},\"playerId\":\"p_other\"}}");
        var back = System.Text.Json.JsonSerializer.Deserialize<OutboxEntry[]>(json.ToJsonString(), GameServerJson.Options)!;
        back[0].PlayerId.ShouldBeNull();
        back[1].PlayerId.ShouldBe("p_other");
    }

    [Fact]
    public async Task The_relay_delivers_each_entry_for_its_player()
    {
        using var h = new RunnerHarness(null, CounterpartyModule.Create());
        var capture = new CapturingConsumer();
        var relay = new OutboxRelay([capture], h.Registry, h.Store, h.Clock, h.Options, h.Metrics, NullLogger<OutboxRelay>.Instance);
        var receipt = Receipt(
            new OutboxEntry(ReceiptId + ":0", CapturingConsumer.KindName, null),
            new OutboxEntry(ReceiptId + ":1", CapturingConsumer.KindName, null) { PlayerId = "p_other" });

        (await relay.TryRelayAsync(ReceiptDocument.KeyFor(ReceiptId), receipt, CancellationToken.None)).ShouldBeFalse("the receipt is not stored");

        capture.Deliveries.OrderBy(d => d.Entry.EntryId).Select(d => (d.PlayerId, d.ActorId, d.NamesOwnPlayer)).ShouldBe(
            [("p_actor", "p_actor", false), ("p_other", "p_actor", true)]);
    }

    [Theory]
    [InlineData("p_actor")]
    [InlineData("staff-7")]
    public async Task An_analytics_record_of_an_entry_that_names_its_player_has_that_user_and_no_actor(string actorId)
    {
        var memory = new InMemoryAnalyticsSink();
        await using var kit = await PipelineKit.StartAsync(new AnalyticsOptions(), memory);
        var consumer = new AnalyticsOutboxConsumer(new Lazy<AnalyticsPipeline>(kit.Pipeline), kit.Metrics, NullLogger<AnalyticsOutboxConsumer>.Instance);
        var entry = new OutboxEntry(ReceiptId + ":1", AnalyticsOutbox.Kind, Payload()) { PlayerId = "p_other" };

        await consumer.HandleAsync(new OutboxDelivery(entry, ReceiptId, "p_other", actorId, "identity.take_over_link", CommittedAt), CancellationToken.None);

        var record = memory.Records.ShouldHaveSingleItem();
        record["userID"]!.GetValue<string>().ShouldBe("p_other");
        record.ContainsKey("actorId").ShouldBeFalse();
        record["operation"]!.GetValue<string>().ShouldBe("identity.take_over_link");
        record.ToJsonString().ShouldNotContain(actorId);
    }

    [Fact]
    public async Task The_gm_audit_projection_stores_the_entry_player_and_keeps_the_actor()
    {
        using var h = new RunnerHarness(null, CounterpartyModule.Create());
        var projection = new ProjectionOutboxConsumer("gm_audit", "gm_audit", h.Store, h.Options);
        var entry = new OutboxEntry(ReceiptId + ":0", "gm_audit", new JsonObject()) { PlayerId = "p_other" };

        await projection.HandleAsync(new OutboxDelivery(entry, ReceiptId, "p_other", "staff-7", "x.y", CommittedAt), CancellationToken.None);

        var row = h.Store.Peek(new DocumentKey("gm_audit", "gm_audit::" + entry.EntryId)).ShouldNotBeNull();
        row["playerId"]!.GetValue<string>().ShouldBe("p_other");
        row["actorId"]!.GetValue<string>().ShouldBe("staff-7");
    }

    private static ReceiptDocument Receipt(params OutboxEntry[] entries)
    {
        var receipt = new ReceiptDocument
        {
            ActorId = "p_actor",
            ActorType = "player",
            PlayerId = "p_actor",
            Operation = "cp.give",
            RequestId = "r",
            BodyHash = "h",
            ResultCode = "OK",
            ResultCompact = string.Empty,
            ConfigVersion = "c",
            SchemaVersions = [],
            Aggregates = [],
            ClaimKeys = [],
            CommittedAtUtc = CommittedAt,
            Outbox = [.. entries],
            OutboxPending = true,
        };
        receipt.ReceiptId = ReceiptId;
        return receipt;
    }

    private static JsonObject Payload() => new()
    {
        ["event"] = "identity_link",
        ["schemaVersion"] = 1,
        ["timeField"] = "activeTime",
        ["fields"] = new JsonObject { ["role"] = "giver" },
    };

    private sealed class CapturingConsumer : IOutboxConsumer
    {
        public const string KindName = "capture";

        public System.Collections.Concurrent.ConcurrentBag<OutboxDelivery> Deliveries { get; } = [];

        public string Kind => KindName;

        public Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            Deliveries.Add(delivery);
            return Task.CompletedTask;
        }
    }
}
