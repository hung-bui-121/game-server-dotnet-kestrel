using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Platform.Commands;
using GameServer.Platform.Tests.Infrastructure;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Outbox;

/// <summary>
/// With <c>GameServer:Outbox:FinishQueueCapacity</c> above 0 a receipt without outbox entries is finished after its command
/// answered: committed pending as before (slice 019 FR-004), then finished by the queue's workers or, when the queue could not take
/// it, by the sweeper. A receipt with entries is still relayed before the answer.
/// </summary>
public sealed class ReceiptFinisherTests
{
    private const string NoEntries = "probe.nochange";

    private static readonly TimeSpan JustBefore = TimeSpan.FromMilliseconds(1);

    private static JsonObject? Stored(RunnerHarness h, string receiptId) => h.Store.Peek(ReceiptDocument.KeyFor(receiptId));

    private static bool Pending(RunnerHarness h, string receiptId) => ReceiptDocument.IsPending(Stored(h, receiptId).ShouldNotBeNull());

    /// <summary>A committed command whose receipt has no outbox entries.</summary>
    private static async Task<string> RunWithoutEntriesAsync(RunnerHarness h)
    {
        var request = JsonSerializer.Deserialize("{}", h.Registry.GetCommand(NoEntries).RequestType)!;
        var execution = await h.RunAsync(NoEntries, request, body: "{}");
        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        return execution.ReceiptId!;
    }

    [Fact]
    public async Task A_receipt_without_entries_is_pending_after_the_answer_and_finished_with_its_expiry_by_the_queue()
    {
        using var h = new RunnerHarness(o => o.Outbox.FinishQueueCapacity = 8);

        var receiptId = await RunWithoutEntriesAsync(h);

        Pending(h, receiptId).ShouldBeTrue();
        h.Finisher.QueuedCount.ShouldBe(1);

        (await h.Finisher.DrainOnceAsync(CancellationToken.None)).ShouldBe(1);

        var stored = Stored(h, receiptId).ShouldNotBeNull();
        stored.ContainsKey("outboxPending").ShouldBeFalse();
        stored.ContainsKey("outbox").ShouldBeFalse();
        h.Finisher.QueuedCount.ShouldBe(0);

        // The expiry counts from the commit: 25 h (ReplayWindowHours 24 + 1).
        h.Clock.Advance(TimeSpan.FromHours(25) - JustBefore);
        Stored(h, receiptId).ShouldNotBeNull();
        h.Clock.Advance(JustBefore);
        Stored(h, receiptId).ShouldBeNull();
    }

    [Fact]
    public async Task A_receipt_with_entries_is_relayed_before_the_answer_and_never_queued()
    {
        using var h = new RunnerHarness(o => o.Outbox.FinishQueueCapacity = 8);

        var execution = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(2, "hello"));

        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(1);
        Pending(h, execution.ReceiptId!).ShouldBeFalse();
        h.Finisher.QueuedCount.ShouldBe(0);
    }

    [Fact]
    public async Task A_receipt_that_finds_the_queue_full_is_counted_and_finished_by_the_sweeper()
    {
        using var h = new RunnerHarness(o => o.Outbox.FinishQueueCapacity = 1);
        using var metrics = new MetricCollector(h.Metrics);

        var queued = await RunWithoutEntriesAsync(h);
        var dropped = await RunWithoutEntriesAsync(h);

        metrics.Sum("outbox_finish_queue_dropped_total", "reason", "full").ShouldBe(1);
        metrics.Sum("outbox_finish_queue_dropped_total").ShouldBe(1);
        h.Finisher.QueuedCount.ShouldBe(1);
        (await h.Finisher.DrainOnceAsync(CancellationToken.None)).ShouldBe(1);
        Pending(h, queued).ShouldBeFalse();
        Pending(h, dropped).ShouldBeTrue();

        // Too young for the sweeper, then past MinAgeSeconds (10).
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);
        h.Clock.Advance(TimeSpan.FromSeconds(11));
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
        Pending(h, dropped).ShouldBeFalse();
    }

    [Fact]
    public async Task Capacity_zero_finishes_before_the_answer()
    {
        using var h = new RunnerHarness(o => o.Outbox.FinishQueueCapacity = 0);

        var receiptId = await RunWithoutEntriesAsync(h);

        Pending(h, receiptId).ShouldBeFalse();
        h.Finisher.QueuedCount.ShouldBe(0);
    }

    [Fact]
    public async Task With_the_inline_relay_off_nothing_is_queued()
    {
        using var h = new RunnerHarness(o =>
        {
            o.Outbox.InlineRelayEnabled = false;
            o.Outbox.FinishQueueCapacity = 8;
        });

        var receiptId = await RunWithoutEntriesAsync(h);

        Pending(h, receiptId).ShouldBeTrue();
        h.Finisher.QueuedCount.ShouldBe(0);
        (await h.Finisher.DrainOnceAsync(CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task The_started_service_finishes_queued_receipts_and_flush_waits_for_them()
    {
        using var h = new RunnerHarness(o => o.Outbox.FinishQueueCapacity = 8);
        await h.Finisher.StartAsync(CancellationToken.None);
        try
        {
            var receipts = new List<string>();
            for (var i = 0; i < 5; i++)
            {
                receipts.Add(await RunWithoutEntriesAsync(h));
                await h.Finisher.FlushAsync(CancellationToken.None);
            }

            receipts.ShouldAllBe(id => !Pending(h, id));
            h.Finisher.QueuedCount.ShouldBe(0);
        }
        finally
        {
            await h.Finisher.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Stopping_drains_the_queue_and_a_later_receipt_is_left_to_the_sweeper()
    {
        using var h = new RunnerHarness(o => o.Outbox.FinishQueueCapacity = 8);
        using var metrics = new MetricCollector(h.Metrics);

        // Queued before the workers exist, so StopAsync is what gives them the time to empty the queue.
        var receipts = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            receipts.Add(await RunWithoutEntriesAsync(h));
        }

        h.Finisher.QueuedCount.ShouldBe(5);
        await h.Finisher.StartAsync(CancellationToken.None);
        await h.Finisher.StopAsync(CancellationToken.None);

        receipts.ShouldAllBe(id => !Pending(h, id));
        h.Finisher.QueuedCount.ShouldBe(0);
        await h.Finisher.FlushAsync(CancellationToken.None);

        var late = await RunWithoutEntriesAsync(h);

        Pending(h, late).ShouldBeTrue();
        metrics.Sum("outbox_finish_queue_dropped_total", "reason", "stopping").ShouldBe(1);
        metrics.Sum("outbox_finish_queue_dropped_total").ShouldBe(1);
        h.Clock.Advance(TimeSpan.FromSeconds(11));
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
        Pending(h, late).ShouldBeFalse();
    }
}
