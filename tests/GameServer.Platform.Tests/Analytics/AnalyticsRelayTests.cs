using GameServer.Errors;
using GameServer.Platform.Analytics;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Platform.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using static GameServer.Platform.Tests.Analytics.AnalyticsOutboxTests;

namespace GameServer.Platform.Tests.Analytics;

/// <summary>The relay of a receipt with several analytics entries (gate G9, FR-013: one delivery bound per receipt).</summary>
public sealed class AnalyticsRelayTests
{
    private const int Entries = 3;

    [Fact]
    public async Task The_analytics_entries_of_a_receipt_are_queued_together_and_written_in_one_batch()
    {
        // Inline relay off: the test relays the committed receipt itself, through the real consumer and pipeline.
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false, EmitModule());
        var execution = await h.RunAsync(EmitHandler.Operation, new EmitRequest("test_event", 1, "eventTime", Reject: false, Count: Entries));
        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        var key = ReceiptDocument.KeyFor(execution.ReceiptId!);
        var receipt = ReceiptDocument.FromJson(key, h.Store.Peek(key)!);
        receipt.Outbox.Count.ShouldBe(Entries);

        var gate = new GateSink();
        await using var kit = await PipelineKit.StartAsync(new AnalyticsOptions { DeliveryTimeoutMs = 5_000 }, gate);
        var consumer = new AnalyticsOutboxConsumer(new Lazy<AnalyticsPipeline>(kit.Pipeline), kit.Metrics, NullLogger<AnalyticsOutboxConsumer>.Instance);
        var relay = new OutboxRelay([consumer], h.Registry, h.Store, h.Clock, h.Options, h.Metrics, NullLogger<OutboxRelay>.Instance);

        // Hold the dispatcher in a write, so whatever the relay hands over waits in the queue.
        kit.Emit("blocker").ShouldBeTrue();
        await gate.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        var relaying = relay.TryRelayAsync(key, receipt, CancellationToken.None);

        // Every entry is queued before the relay waits for any ack: one entry at a time would leave one here and cost the
        // receipt one sink write (one fsync, or one DeliveryTimeoutMs when the disk is slow) per entry.
        kit.Pipeline.Status.QueueLength.ShouldBe(Entries);
        gate.Open();
        (await relaying.WaitAsync(TimeSpan.FromSeconds(10))).ShouldBeTrue();

        gate.BatchSizes.ToArray().ShouldBe([1, Entries]);
        gate.Inner.OfEvent("test_event").Count.ShouldBe(Entries);
        h.Store.Peek(key)!["outboxPending"].ShouldBeNull();
    }
}
