using GameServer.Errors;
using GameServer.Platform.Commands;
using GameServer.Platform.Outbox;
using GameServer.Platform.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace GameServer.Platform.Tests.Outbox;

/// <summary>A relay cut short by its cancellation token (the instance stops) is no failed attempt: nothing is recorded, counted or warned.</summary>
public sealed class OutboxRelayCancellationTests
{
    private const string Kind = "probe_log";

    [Fact]
    public async Task A_delivery_cancelled_by_the_token_records_no_attempt_and_counts_no_failure()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        using var metrics = new MetricCollector(h.Metrics);
        var logs = new CapturingLoggerFactory();
        var consumer = new CancellableConsumer();
        var relay = new OutboxRelay([consumer], h.Registry, h.Store, h.Clock, h.Options, h.Metrics, logs.CreateLogger<OutboxRelay>());
        var execution = await h.RunAsync("probe.outboxflood", 10);
        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        var key = ReceiptDocument.KeyFor(execution.ReceiptId!);
        var receipt = ReceiptDocument.FromJson(key, h.Store.Peek(key)!);
        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();

        (await relay.TryRelayAsync(key, receipt, stopping.Token)).ShouldBeFalse();

        consumer.Calls.ShouldBe(1);
        var stored = h.Store.Peek(key).ShouldNotBeNull();
        ReceiptDocument.IsPending(stored).ShouldBeTrue();
        stored.ContainsKey("outboxAttempts").ShouldBeFalse();
        stored.ContainsKey("outboxNextAttemptAtUtc").ShouldBeFalse();
        ReceiptDocument.FromJson(key, stored).OutboxAttempts.ShouldBe(0);
        metrics.Sum("outbox_relay_inline_failures_total").ShouldBe(0);
        logs.Lines.Where(l => l.Level >= LogLevel.Warning).ShouldBeEmpty();
    }

    /// <summary>The same consumer failing for another reason is a failed attempt as before.</summary>
    [Fact]
    public async Task A_delivery_that_throws_while_the_token_is_not_cancelled_is_still_a_failed_attempt()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        using var metrics = new MetricCollector(h.Metrics);
        var consumer = new CancellableConsumer { ThrowAlways = true };
        var relay = new OutboxRelay([consumer], h.Registry, h.Store, h.Clock, h.Options, h.Metrics, new CapturingLoggerFactory().CreateLogger<OutboxRelay>());
        var execution = await h.RunAsync("probe.outboxflood", 10);
        var key = ReceiptDocument.KeyFor(execution.ReceiptId!);

        (await relay.TryRelayAsync(key, ReceiptDocument.FromJson(key, h.Store.Peek(key)!), CancellationToken.None)).ShouldBeFalse();

        ReceiptDocument.FromJson(key, h.Store.Peek(key)!).OutboxAttempts.ShouldBe(1);
        metrics.Sum("outbox_relay_inline_failures_total", "kind", Kind).ShouldBe(1);
    }

    private sealed class CancellableConsumer : IOutboxConsumer
    {
        public string Kind => OutboxRelayCancellationTests.Kind;

        public int Calls { get; private set; }

        public bool ThrowAlways { get; init; }

        public Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
        {
            Calls++;
            cancellationToken.ThrowIfCancellationRequested();
            return ThrowAlways ? throw new OperationCanceledException("not the relay's token") : Task.CompletedTask;
        }
    }
}
