using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Analytics;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Testing;
using GameServer.Platform.Tests.Analytics;
using GameServer.Platform.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Outbox;

/// <summary>Outbox in receipt, inline relay and sweeper (JOB-02, OPS-05).</summary>
public sealed class OutboxTests : IDisposable
{
    private readonly MetricCollector _metrics = new();

    public void Dispose() => _metrics.Dispose();

    /// <summary>A relayed receipt has no <c>outboxPending</c> field left (slice 019 FR-003).</summary>
    private static bool Pending(RunnerHarness h, string receiptId) =>
        h.Store.Peek(ReceiptDocument.KeyFor(receiptId))!["outboxPending"]?.GetValue<bool>() == true;

    [Fact]
    public async Task Inline_relay_projects_entries_and_clears_pending()
    {
        using var h = new RunnerHarness();

        var execution = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(2, "hello"));

        var log = h.Store.Peek(new DocumentKey(CounterModuleDefinition.LogCollection, $"counter_log::{execution.ReceiptId}:0")).ShouldNotBeNull();
        log["payload"]!["note"]!.GetValue<string>().ShouldBe("hello");
        log["payload"]!["newValue"]!.GetValue<long>().ShouldBe(2);
        log["receiptId"]!.GetValue<string>().ShouldBe(execution.ReceiptId);
        Pending(h, execution.ReceiptId!).ShouldBeFalse();
    }

    [Fact]
    public async Task Sweeper_relays_what_inline_relay_missed_without_duplicates()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        var execution = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(2, null));
        Pending(h, execution.ReceiptId!).ShouldBeTrue();
        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(0);

        // Too young for the sweeper: left to the inline relay window.
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);

        h.Clock.Advance(TimeSpan.FromSeconds(11));
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);

        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(1);
        Pending(h, execution.ReceiptId!).ShouldBeFalse();
        _metrics.Values("outbox_pending_age_seconds").ShouldContain(v => v >= 11);
    }

    [Fact]
    public async Task Relaying_the_same_receipt_twice_is_idempotent()
    {
        using var h = new RunnerHarness();
        var execution = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(2, null));
        var key = ReceiptDocument.KeyFor(execution.ReceiptId!);
        var receipt = ReceiptDocument.FromJson(key, h.Store.Peek(key)!);

        (await h.Relay.TryRelayAsync(key, receipt, CancellationToken.None)).ShouldBeTrue();
        (await h.Relay.TryRelayAsync(key, receipt, CancellationToken.None)).ShouldBeTrue();

        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(1);
    }

    [Fact]
    public async Task Rejected_command_relays_nothing()
    {
        using var h = new RunnerHarness();

        var execution = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(50, null));

        execution.Code.ShouldBe(CounterErrors.LimitExceeded);
        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(0);
    }

    [Fact]
    public async Task Relay_failure_keeps_command_successful_and_receipt_pending()
    {
        using var h = new RunnerHarness();

        // This harness's meter only: other classes relay probe_log without a consumer in parallel (ReceiptRetentionTests).
        using var metrics = new MetricCollector(h.Metrics);

        // probe_log has no consumer: relay fails, command still commits.
        var execution = await h.RunAsync("probe.outboxflood", 10);

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        Pending(h, execution.ReceiptId!).ShouldBeTrue();
        metrics.Sum("outbox_relay_inline_failures_total", "kind", "probe_log").ShouldBe(1);
    }

    /// <summary>
    /// Gate G9 (review m5): the entries of a receipt are delivered concurrently, so a failing first entry does not stop the
    /// later ones; the receipt stays pending with one recorded attempt, and a retry repeats the delivered entry with its eventId.
    /// </summary>
    [Fact]
    public async Task One_failed_entry_keeps_the_receipt_pending_while_the_other_entries_are_delivered()
    {
        // Inline relay off: the test relays the committed receipt itself, through the real analytics consumer and pipeline.
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false, MixedOutboxModule());
        var execution = await h.RunAsync(MixedOutboxHandler.Operation, new MixedOutboxRequest(1));
        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        var key = ReceiptDocument.KeyFor(execution.ReceiptId!);
        var receipt = ReceiptDocument.FromJson(key, h.Store.Peek(key)!);
        // The failing entry comes first: a sequential relay that stopped at the first failure would deliver nothing.
        receipt.Outbox.Select(e => e.Kind).ShouldBe([MixedOutboxHandler.UnconsumedKind, AnalyticsOutbox.Kind]);

        var memory = new InMemoryAnalyticsSink();
        await using var kit = await PipelineKit.StartAsync(new AnalyticsOptions(), memory);
        var consumer = new AnalyticsOutboxConsumer(new Lazy<AnalyticsPipeline>(kit.Pipeline), kit.Metrics, NullLogger<AnalyticsOutboxConsumer>.Instance);
        var relay = new OutboxRelay([consumer], h.Registry, h.Store, h.Clock, h.Options, h.Metrics, NullLogger<OutboxRelay>.Instance);

        (await relay.TryRelayAsync(key, receipt, CancellationToken.None)).ShouldBeFalse();

        memory.OfEvent(MixedOutboxHandler.EventName).Count.ShouldBe(1, "the analytics entry is delivered although its sibling fails");
        Pending(h, execution.ReceiptId!).ShouldBeTrue();
        ReceiptDocument.FromJson(key, h.Store.Peek(key)!).OutboxAttempts.ShouldBe(1);

        // The retry repeats the delivered entry under the same eventId (consumers dedupe) and the receipt stays pending.
        (await relay.TryRelayAsync(key, ReceiptDocument.FromJson(key, h.Store.Peek(key)!), CancellationToken.None)).ShouldBeFalse();
        var copies = memory.OfEvent(MixedOutboxHandler.EventName);
        copies.Count.ShouldBe(2);
        copies.Select(r => r["eventId"]!.GetValue<string>()).Distinct().Count().ShouldBe(1);
        ReceiptDocument.FromJson(key, h.Store.Peek(key)!).OutboxAttempts.ShouldBe(2);
    }

    private static DescriptorModule MixedOutboxModule() => new(new ModuleDescriptor
    {
        Name = "mixed_outbox_probe",
        DependsOn = ["probe"],
        Commands = [Command.Define<MixedOutboxRequest, Unit>(MixedOutboxHandler.Descriptor).HandledBy<MixedOutboxHandler>()],
        ErrorCodes = new ErrorCodeSet(20200, 20299),
    });

    public sealed record MixedOutboxRequest(int Level);

    /// <summary>Adds one entry of a kind no consumer handles (index 0), then one analytics event.</summary>
    public sealed class MixedOutboxHandler : ICommandHandler<MixedOutboxRequest, Unit>
    {
        public const string Operation = "mixed_outbox_probe.emit";
        public const string EventName = "mixed_event";
        public const string UnconsumedKind = "mixed_unconsumed";

        public static CommandDescriptor Descriptor { get; } = new(Operation, touches: [ProbeAggregates.Probe]);

        public ValueTask<CommandOutcome<Unit>> HandleAsync(MixedOutboxRequest request, ICommandContext context)
        {
            context.AddOutbox(UnconsumedKind, new { level = request.Level });
            context.AddAnalyticsEvent(new AnalyticsEventType(EventName, 1, "eventTime"), new { level = request.Level });
            return ValueTask.FromResult(CommandOutcome<Unit>.Ok(Unit.Value));
        }
    }
}
