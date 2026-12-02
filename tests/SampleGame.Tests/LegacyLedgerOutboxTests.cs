using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Modules.Economy;
using GameServer.Platform;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Analytics;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 019 T012 (FR-011): a receipt committed by <c>v0.7.0</c> and still pending across the upgrade holds outbox entries of kind
/// <c>ledger</c>. The compatibility consumer delivers each as the analytics event <c>ledger</c> (event id from the same entry id, the
/// legacy external reference as a digest) and the relay finishes the receipt; a malformed payload is retried, never dropped.
/// </summary>
public sealed class LegacyLedgerOutboxTests
{
    private static Task<int> SweepAsync(TestHost host) => host.Services.GetRequiredService<OutboxSweeper>().SweepOnceAsync(CancellationToken.None);

    /// <summary>A <c>v0.7.0</c> economy receipt with one pending ledger entry carrying <paramref name="payload"/>.</summary>
    private static (string ReceiptId, string EntryId, string CommittedAtUtc) SeedLegacyReceipt(TestHost host, string playerId, JsonNode payload)
    {
        var receiptId = ReceiptIds.Compute(playerId, playerId, "iap.purchase", Guid.NewGuid().ToString("D"));
        var entryId = receiptId + ":0";
        var committedAtUtc = AggregateDocumentSerializer.FormatTime(host.Clock.UtcNow);
        host.Store.Seed(ReceiptDocument.KeyFor(receiptId), new JsonObject
        {
            ["receiptId"] = receiptId,
            ["gameId"] = "sample",
            ["environmentId"] = "dev",
            ["actorId"] = playerId,
            ["actorType"] = "player",
            ["playerId"] = playerId,
            ["operation"] = "iap.purchase",
            ["requestId"] = "00000000-0000-4000-8000-000000000019",
            ["bodyHash"] = ReceiptIds.BodyHash([1]),
            ["resultCode"] = "OK",
            ["resultCompact"] = "AA==",
            ["configVersion"] = "cfg-old",
            ["schemaVersions"] = new JsonObject { ["wallet"] = 1 },
            ["aggregates"] = new JsonArray(new JsonObject { ["aggregateId"] = "wallet", ["newRev"] = 2 }),
            ["claimKeys"] = new JsonArray(),
            ["committedAtUtc"] = committedAtUtc,
            ["outbox"] = new JsonArray(new JsonObject { ["entryId"] = entryId, ["kind"] = "ledger", ["payload"] = payload }),
            ["outboxPending"] = true,
            ["correlationId"] = "00000000-0000-4000-8000-000000000019",
            ["outboxAttempts"] = 0,
            ["outboxNextAttemptAtUtc"] = null,
            ["outboxDeadLetter"] = false,
            ["committedAt"] = host.Clock.UtcNow.ToString("O"),
        });
        return (receiptId, entryId, committedAtUtc);
    }

    [Fact]
    public async Task A_pending_v070_ledger_entry_becomes_one_ledger_record_and_the_receipt_is_finished()
    {
        await using var host = await GameHttp.StartGameAsync();
        var (player, _) = await host.NewPlayerAsync();
        const string token = "legacy-purchase-token-0123456789";
        var (receiptId, entryId, committedAtUtc) = SeedLegacyReceipt(host, player.PlayerId, JsonSerializer.SerializeToNode(
            new LedgerEntry(player.PlayerId, player.PlayerId, "iap", "gem", 100, 250, token, "GPA.legacy-1"), GameServerJson.Options)!);
        host.Clock.Advance(TimeSpan.FromSeconds(11));

        (await SweepAsync(host)).ShouldBe(1);
        await host.FlushAnalyticsAsync();

        var record = host.Analytics.OfEvent(EconomyAnalytics.Ledger.Name).Where(r => r["receiptId"]!.GetValue<string>() == receiptId).ShouldHaveSingleItem();
        record["eventId"]!.GetValue<string>().ShouldBe(AnalyticsEventIds.ForOutboxEntry(entryId, committedAtUtc));
        record["userID"]!.GetValue<string>().ShouldBe(player.PlayerId);
        record["schemaVersion"]!.GetValue<int>().ShouldBe(1);
        record.ContainsKey("changeTime").ShouldBeTrue();
        record["sourceType"]!.GetValue<string>().ShouldBe("iap");
        record["resource"]!.GetValue<string>().ShouldBe("gem");
        record["delta"]!.GetValue<long>().ShouldBe(100);
        record["balanceAfter"]!.GetValue<long>().ShouldBe(250);
        record["externalReference"]!.GetValue<string>().ShouldMatch("^h:[0-9a-f]{32}$");
        record["orderId"]!.GetValue<string>().ShouldBe("GPA.legacy-1");
        record.ContainsKey("actorId").ShouldBeFalse();
        host.Analytics.Lines.ShouldAllBe(l => !l.Contains(token, StringComparison.Ordinal));

        // Finished like any receipt (FR-003, FR-006): slim, and gone after the retention.
        var finished = host.Store.Peek(ReceiptDocument.KeyFor(receiptId)).ShouldNotBeNull();
        finished.ContainsKey("outbox").ShouldBeFalse();
        finished.ContainsKey("gameId").ShouldBeFalse();
        host.Clock.Advance(TimeSpan.FromHours(25));
        host.Store.Peek(ReceiptDocument.KeyFor(receiptId)).ShouldBeNull();
    }

    [Fact]
    public async Task A_malformed_legacy_ledger_payload_keeps_the_receipt_pending_for_a_retry()
    {
        await using var host = await GameHttp.StartGameAsync();
        var (player, _) = await host.NewPlayerAsync();
        var (receiptId, _, _) = SeedLegacyReceipt(host, player.PlayerId, new JsonObject { ["unexpected"] = true });
        host.Clock.Advance(TimeSpan.FromSeconds(11));

        await SweepAsync(host);

        var stored = host.Store.Peek(ReceiptDocument.KeyFor(receiptId)).ShouldNotBeNull();
        stored["outboxPending"]!.GetValue<bool>().ShouldBeTrue();
        stored["outboxAttempts"]!.GetValue<int>().ShouldBe(1);
        host.Analytics.OfEvent(EconomyAnalytics.Ledger.Name).ShouldNotContain(r => r["receiptId"]!.GetValue<string>() == receiptId);
    }
}
