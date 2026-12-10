using System.Reflection;
using System.Text.Json.Nodes;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Outbox;

/// <summary>
/// One sweep run drains a backlog batch by batch within its budget (OPS-05), and a pending receipt that cannot be read is retried
/// with backoff and dead-lettered like a failed relay instead of stopping the relay of every receipt behind it.
/// </summary>
public sealed class OutboxSweeperDrainTests
{
    private static readonly TimeSpan PastMinAge = TimeSpan.FromSeconds(11);

    private static JsonObject Stored(RunnerHarness h, string receiptId) => h.Store.Peek(ReceiptDocument.KeyFor(receiptId)).ShouldNotBeNull();

    /// <summary>Commits one receipt with a <c>counter_log</c> entry that stays pending (inline relay off); each has its own commit time.</summary>
    private static async Task<string> CommitAsync(RunnerHarness h)
    {
        var execution = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(1, null));
        h.Clock.Advance(TimeSpan.FromSeconds(1));
        return execution.ReceiptId!;
    }

    /// <summary>Makes a committed receipt unreadable: <c>aggregates</c> is no list. The fields the pending query reads are untouched.</summary>
    private static void Break(RunnerHarness h, string receiptId)
    {
        var stored = Stored(h, receiptId);
        stored["aggregates"] = "not a list";
        h.Store.Seed(ReceiptDocument.KeyFor(receiptId), stored);
    }

    private static OutboxSweeper Sweeper(RunnerHarness h, ITransactionalDocumentStore? store = null, TimeProvider? time = null, ILoggerFactory? logs = null) =>
        new(store ?? h.Store, h.Relay, h.Clock, h.Options, h.Metrics, (logs ?? new CapturingLoggerFactory()).CreateLogger<OutboxSweeper>(), time);

    [Fact]
    public async Task One_run_drains_a_backlog_larger_than_the_batch()
    {
        using var h = new RunnerHarness(o =>
        {
            o.Outbox.InlineRelayEnabled = false;
            o.Outbox.BatchSize = 2;
        });
        var receipts = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            receipts.Add(await CommitAsync(h));
        }

        h.Clock.Advance(PastMinAge);

        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(5);

        receipts.ShouldAllBe(id => !ReceiptDocument.IsPending(Stored(h, id)));
        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(5);
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);
    }

    [Fact]
    public async Task A_run_past_its_budget_stops_after_the_batch_it_is_in()
    {
        using var h = new RunnerHarness(o =>
        {
            o.Outbox.InlineRelayEnabled = false;
            o.Outbox.BatchSize = 2;
            o.Outbox.SweepBudgetSeconds = 20;
        });
        for (var i = 0; i < 5; i++)
        {
            await CommitAsync(h);
        }

        h.Clock.Advance(PastMinAge);

        // Every reading of the time is 21 s after the one before: the budget is spent when the first batch is done.
        var sweeper = Sweeper(h, time: new SteppingTime(TimeSpan.FromSeconds(21)));

        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(2);
        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(2);
        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
    }

    [Fact]
    public async Task A_run_inside_its_budget_goes_on()
    {
        using var h = new RunnerHarness(o =>
        {
            o.Outbox.InlineRelayEnabled = false;
            o.Outbox.BatchSize = 2;
            o.Outbox.SweepBudgetSeconds = 20;
        });
        for (var i = 0; i < 5; i++)
        {
            await CommitAsync(h);
        }

        h.Clock.Advance(PastMinAge);

        (await Sweeper(h, time: new SteppingTime(TimeSpan.FromSeconds(1))).SweepOnceAsync(CancellationToken.None)).ShouldBe(5);
    }

    /// <summary>An outage (here: no consumer for the kind) must not make a run fetch batch after batch.</summary>
    [Fact]
    public async Task A_full_batch_that_relays_nothing_ends_the_run()
    {
        using var h = new RunnerHarness(o =>
        {
            o.Outbox.InlineRelayEnabled = false;
            o.Outbox.BatchSize = 2;
        });
        var receipts = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            receipts.Add((await h.RunAsync("probe.outboxflood", 10, requestId: $"flood-{i}")).ReceiptId!);
            h.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        h.Clock.Advance(PastMinAge);

        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);

        // The two oldest were tried (and wait for their retry); the third was never fetched.
        receipts.Select(id => ReceiptDocument.FromJson(ReceiptDocument.KeyFor(id), Stored(h, id)).OutboxAttempts).ShouldBe([1, 1, 0]);
    }

    [Fact]
    public async Task A_cancelled_run_relays_nothing_more()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        var receiptId = await CommitAsync(h);
        h.Clock.Advance(PastMinAge);
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();

        (await h.Sweeper.SweepOnceAsync(stopping.Token)).ShouldBe(0);

        ReceiptDocument.IsPending(Stored(h, receiptId)).ShouldBeTrue();
        Stored(h, receiptId).ContainsKey("outboxAttempts").ShouldBeFalse();
    }

    [Fact]
    public async Task An_unreadable_receipt_is_retried_with_backoff_and_does_not_keep_a_newer_one_from_being_relayed()
    {
        using var h = new RunnerHarness(o =>
        {
            o.Outbox.InlineRelayEnabled = false;
            o.Outbox.BatchSize = 1;
        });
        using var metrics = new MetricCollector(h.Metrics);
        var logs = new CapturingLoggerFactory();
        var sweeper = Sweeper(h, logs: logs);
        var broken = await CommitAsync(h);
        Break(h, broken);
        var good = await CommitAsync(h);
        h.Clock.Advance(PastMinAge);

        // BatchSize 1: the broken receipt is the whole first batch and relays nothing, which ends that run.
        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);

        var stored = Stored(h, broken);
        stored["outboxAttempts"]!.GetValue<int>().ShouldBe(1);
        stored["outboxNextAttemptAtUtc"]!.GetValue<string>().ShouldNotBeNullOrEmpty();
        stored["outboxDeadLetter"]!.GetValue<bool>().ShouldBeFalse();
        metrics.Sum("outbox_unreadable_receipts_total").ShouldBe(1);
        var line = logs.Lines.ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Error);
        line.Message.ShouldContain(ReceiptDocument.KeyFor(broken).Key);
        line.Message.ShouldContain("JsonException");
        line.Message.ShouldNotContain("not a list");
        line.Exception.ShouldBeNull();

        // It left the head of the pending query: the next run reaches the good receipt and does not meet the broken one.
        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
        ReceiptDocument.IsPending(Stored(h, good)).ShouldBeFalse();
        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);
        Stored(h, broken)["outboxAttempts"]!.GetValue<int>().ShouldBe(1);
        metrics.Sum("outbox_unreadable_receipts_total").ShouldBe(1);
    }

    [Fact]
    public async Task An_unreadable_receipt_is_dead_lettered_after_the_maximum_attempts()
    {
        using var h = new RunnerHarness(o =>
        {
            o.Outbox.InlineRelayEnabled = false;
            o.Outbox.MaxRelayAttempts = 3;
        });
        using var metrics = new MetricCollector(h.Metrics);
        var broken = await CommitAsync(h);
        Break(h, broken);
        h.Clock.Advance(PastMinAge);

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);
            Stored(h, broken)["outboxAttempts"]!.GetValue<int>().ShouldBe(attempt);
            Stored(h, broken)["outboxDeadLetter"]!.GetValue<bool>().ShouldBe(attempt == 3);
            h.Clock.Advance(TimeSpan.FromSeconds(h.Options.Outbox.MaxRetryDelaySeconds + 1));
        }

        // Dead-lettered: never fetched again, still pending and without expiry for an operator.
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);
        Stored(h, broken)["outboxAttempts"]!.GetValue<int>().ShouldBe(3);
        ReceiptDocument.IsPending(Stored(h, broken)).ShouldBeTrue();
        metrics.Sum("outbox_unreadable_receipts_total").ShouldBe(3);
        metrics.Sum("outbox_dead_letter_total").ShouldBe(1);
    }

    /// <summary>
    /// The store refuses to record the failure (here: it always answers Skipped), so the broken receipt stays first in every
    /// pending query: the instance remembers its key, skips it and asks for one row more.
    /// </summary>
    [Fact]
    public async Task An_unreadable_receipt_whose_failure_cannot_be_recorded_is_skipped_by_later_runs()
    {
        using var h = new RunnerHarness(o =>
        {
            o.Outbox.InlineRelayEnabled = false;
            o.Outbox.BatchSize = 1;
        });
        using var metrics = new MetricCollector(h.Metrics);
        var logs = new CapturingLoggerFactory();
        var sweeper = Sweeper(h, SkippedFailureStore.Over(h.Store), logs: logs);
        var broken = await CommitAsync(h);
        Break(h, broken);
        var first = await CommitAsync(h);
        var second = await CommitAsync(h);
        h.Clock.Advance(PastMinAge);

        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);
        Stored(h, broken).ContainsKey("outboxAttempts").ShouldBeFalse();

        // The second run asks for BatchSize + 1 rows per batch and drains both good receipts behind the broken one.
        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(2);
        ReceiptDocument.IsPending(Stored(h, first)).ShouldBeFalse();
        ReceiptDocument.IsPending(Stored(h, second)).ShouldBeFalse();
        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);

        // Met once, then skipped silently.
        metrics.Sum("outbox_unreadable_receipts_total").ShouldBe(1);
        logs.Lines.ShouldHaveSingleItem().Level.ShouldBe(LogLevel.Error);
    }

    /// <summary>A remembered receipt that was repaired (or removed) is forgotten: it is relayed like any other.</summary>
    [Fact]
    public async Task A_remembered_receipt_that_was_repaired_is_relayed()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        var sweeper = Sweeper(h, SkippedFailureStore.Over(h.Store));
        var broken = await CommitAsync(h);
        var intact = Stored(h, broken);
        Break(h, broken);
        h.Clock.Advance(PastMinAge);
        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);

        h.Store.Seed(ReceiptDocument.KeyFor(broken), intact);

        (await sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
        ReceiptDocument.IsPending(Stored(h, broken)).ShouldBeFalse();
    }

    /// <summary>Real elapsed time for the budget of a run: every reading is <paramref name="step"/> after the one before.</summary>
    private sealed class SteppingTime(TimeSpan step) : TimeProvider
    {
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Add(ref _ticks, step.Ticks);
    }

    /// <summary>The store with <see cref="ITransactionalDocumentStore.MarkOutboxFailedAsync"/> always answering Skipped.</summary>
    public class SkippedFailureStore : DispatchProxy
    {
        private ITransactionalDocumentStore _inner = null!;

        public static ITransactionalDocumentStore Over(ITransactionalDocumentStore inner)
        {
            var proxy = Create<ITransactionalDocumentStore, SkippedFailureStore>();
            ((SkippedFailureStore)(object)proxy)._inner = inner;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) =>
            targetMethod!.Name == nameof(ITransactionalDocumentStore.MarkOutboxFailedAsync)
                ? Task.FromResult(ReceiptMarkOutcome.Skipped)
                : targetMethod.Invoke(_inner, args);
    }
}
