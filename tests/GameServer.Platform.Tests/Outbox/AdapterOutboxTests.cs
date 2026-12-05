using System.Text.Json.Nodes;
using GameServer.Analytics;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Outbox;

/// <summary>
/// Slice 028 T020 (FR-060..FR-062, US5, FG-064 c): a transaction adapter stages an <see cref="AdapterOutboxBatch"/> in its own
/// transaction; the receipt-format carrier is inserted only if absent, delivered once inline or by the sweeper, and every rule
/// violation throws before the transaction is touched.
/// </summary>
public sealed class AdapterOutboxTests
{
    private const string Player = "p_adapter";
    private const string Operation = "adapter.test_link";
    private static readonly TransactionRunOptions RunOptions = new(TimeSpan.FromSeconds(10));

    [Fact]
    public async Task A_committed_batch_is_a_pending_receipt_format_carrier_delivered_once_inline()
    {
        using var h = new RunnerHarness();
        var outbox = Outbox(h);
        var batch = Batch("b1");

        await CommitAsync(h, outbox, batch);

        var key = AdapterOutbox.CarrierKeyOf(batch);
        var receiptId = key.Key[ReceiptDocument.KeyPrefix.Length..];
        receiptId.ShouldBe(ReceiptIds.Compute("adapter", Player, Operation, "b1"));
        var carrier = h.Store.Peek(key).ShouldNotBeNull().DeepClone().AsObject();
        carrier["configVersion"]!.GetValue<string>().ShouldBe(h.Config.ConfigVersion);
        carrier["configVersion"] = "test";
        carrier.ToJsonString().ShouldBe(
            $"{{\"actorId\":\"adapter\",\"actorType\":\"system\",\"playerId\":\"{Player}\",\"operation\":\"{Operation}\",\"requestId\":\"b1\"," +
            "\"bodyHash\":\"\",\"resultCode\":\"OK\",\"resultCompact\":\"\",\"configVersion\":\"test\",\"schemaVersions\":{},\"aggregates\":[]," +
            $"\"claimKeys\":[],\"committedAtUtc\":\"{AggregateDocumentSerializer.FormatTime(h.Clock.UtcNow)}\",\"outbox\":[{{\"entryId\":\"{receiptId}:0\"," +
            "\"kind\":\"counter_log\",\"payload\":{\"by\":1,\"note\":\"adapter\",\"newValue\":7}}],\"outboxPending\":true}");

        await outbox.RelayAsync(batch, CancellationToken.None);
        await outbox.RelayAsync(batch, CancellationToken.None);

        h.Store.Peek(new DocumentKey(CounterModuleDefinition.LogCollection, $"counter_log::{receiptId}:0"))!["playerId"]!.GetValue<string>().ShouldBe(Player);
        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(1);
        ReceiptDocument.IsPending(h.Store.Peek(key)!).ShouldBeFalse();
    }

    [Fact]
    public async Task With_the_inline_relay_off_the_sweeper_delivers_the_carrier()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        var outbox = Outbox(h);
        var batch = Batch("b2");
        await CommitAsync(h, outbox, batch);

        await outbox.RelayAsync(batch, CancellationToken.None);
        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(0, "the inline relay is off");
        h.Clock.Advance(TimeSpan.FromSeconds(11));

        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(1);
    }

    [Fact]
    public async Task A_rolled_back_transaction_leaves_nothing_to_deliver()
    {
        using var h = new RunnerHarness();
        var outbox = Outbox(h);
        var batch = Batch("b3");

        await Should.ThrowAsync<TimeoutException>(() => h.TransactionalStore.RunTransactionAsync<int>(
            async tx =>
            {
                await outbox.StageAsync(tx, batch);
                throw new TimeoutException("the adapter's own write failed");
            },
            RunOptions));
        await outbox.RelayAsync(batch, CancellationToken.None);
        h.Clock.Advance(TimeSpan.FromSeconds(11));

        h.Store.Peek(AdapterOutbox.CarrierKeyOf(batch)).ShouldBeNull();
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);
        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(0);
    }

    [Fact]
    public async Task A_re_run_attempt_and_a_retried_batch_id_write_one_carrier()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        var outbox = Outbox(h);
        var runs = 0;
        h.Store.Faults.Enqueue(StoreFault.ConflictOnce);

        await h.TransactionalStore.RunTransactionAsync(
            async tx =>
            {
                runs++;
                await outbox.StageAsync(tx, Batch("b4"));
                return 0;
            },
            RunOptions);
        var first = h.Store.Peek(AdapterOutbox.CarrierKeyOf(Batch("b4")))!.ToJsonString();
        h.Clock.Advance(TimeSpan.FromSeconds(5));
        var retried = new AdapterOutboxBatch(Player, Operation, "b4");
        retried.AddOutbox(IncrementHandler.LogKind, new { by = 2 });
        await CommitAsync(h, outbox, retried);

        runs.ShouldBe(2, "the conflict re-ran the attempt");
        h.Store.Count(ReceiptDocument.Collection).ShouldBe(1);
        h.Store.Peek(AdapterOutbox.CarrierKeyOf(retried))!.ToJsonString().ShouldBe(first, "the retried batch id wrote nothing new");
    }

    [Theory]
    [InlineData("operation", "has an operation that is not <module>.<name>")]
    [InlineData("command", "names a registered command")]
    [InlineData("empty", "holds 0 entries")]
    [InlineData("many", "holds 17 entries")]
    [InlineData("kind", "has an entry of kind 'nobody' that no consumer handles")]
    [InlineData("size", "bytes; ReceiptMaxBytes is 4096")]
    public async Task A_rule_violation_throws_before_the_transaction_is_touched(string fault, string message)
    {
        using var h = new RunnerHarness();
        var batch = fault switch
        {
            "operation" => new AdapterOutboxBatch(Player, "AdapterLink", "b5"),
            "command" => new AdapterOutboxBatch(Player, IncrementHandler.Operation, "b5"),
            _ => new AdapterOutboxBatch(Player, Operation, "b5"),
        };
        var entries = fault switch
        {
            "empty" => 0,
            "many" => AdapterOutbox.MaxEntries + 1,
            _ => 1,
        };
        for (var i = 0; i < entries; i++)
        {
            batch.AddOutbox(fault == "kind" ? "nobody" : IncrementHandler.LogKind, new { note = fault == "size" ? new string('x', 5000) : "n" });
        }

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => Outbox(h).StageAsync(new UntouchedTransaction(), batch));

        ex.Message.ShouldContain(message);
        ex.Message.ShouldContain("nothing was staged. Fix:");
    }

    [Fact]
    public void An_entry_for_another_player_throws_and_the_batch_player_is_accepted()
    {
        var batch = Batch("b6");

        Should.Throw<InvalidOperationException>(() => batch.AddOutbox(IncrementHandler.LogKind, new { }, "p_other"))
            .Message.ShouldContain("for a player other than the batch player");
        Should.Throw<InvalidOperationException>(() => batch.AddAnalyticsEvent(new AnalyticsEventType("adapter_test", 1, "eventTime"), new { a = 1 }, "p_other"));
        batch.AddAnalyticsEvent(new AnalyticsEventType("adapter_test", 1, "eventTime"), new { a = 1, b = (string?)null }, Player);
        Should.Throw<ArgumentException>(() => batch.AddAnalyticsEvent(new AnalyticsEventType("Bad-Name", 1, "eventTime"), new { a = 1 }));

        batch.Kinds.ShouldBe([IncrementHandler.LogKind, AnalyticsOutbox.Kind]);
        var payload = batch.Entries[1].Payload!.AsObject();
        payload["event"]!.GetValue<string>().ShouldBe("adapter_test");
        payload["fields"]!.ToJsonString().ShouldBe("{\"a\":1}", "the analytics field rules apply (nulls omitted)");
    }

    /// <summary>Review r1 m7: the batch player is a player id (the GM route rule), checked when the batch is built.</summary>
    [Theory]
    [InlineData("p 1")]
    [InlineData("p/1")]
    [InlineData("p:1")]
    [InlineData("é")]
    public void A_batch_player_that_is_not_a_player_id_throws_an_argument_exception(string playerId)
    {
        var ex = Should.Throw<ArgumentException>(() => new AdapterOutboxBatch(playerId, Operation, "b8"));

        ex.ParamName.ShouldBe("playerId");
        ex.Message.ShouldContain("is not a player id");
        new AdapterOutboxBatch(new string('p', 64), Operation, "b8").PlayerId.Length.ShouldBe(64);
        Should.Throw<ArgumentException>(() => new AdapterOutboxBatch(new string('p', 65), Operation, "b8"));
    }

    [Fact]
    public async Task A_relay_failure_is_left_to_the_sweeper_and_never_thrown()
    {
        using var h = new RunnerHarness();
        var batch = Batch("b7");
        await CommitAsync(h, Outbox(h), batch);
        h.Store.Faults.Unavailable = true;

        await Outbox(h).RelayAsync(batch, CancellationToken.None);

        h.Store.Faults.Unavailable = false;
        ReceiptDocument.IsPending(h.Store.Peek(AdapterOutbox.CarrierKeyOf(batch))!).ShouldBeTrue();
    }

    private static AdapterOutbox Outbox(RunnerHarness h) =>
        new(h.Registry, [], h.TransactionalStore, h.Relay, h.Config, h.Clock, h.Options, NullLogger<AdapterOutbox>.Instance);

    private static AdapterOutboxBatch Batch(string batchId)
    {
        var batch = new AdapterOutboxBatch(Player, Operation, batchId);
        batch.AddOutbox(IncrementHandler.LogKind, new { by = 1, note = "adapter", newValue = 7 });
        return batch;
    }

    private static Task<int> CommitAsync(RunnerHarness h, AdapterOutbox outbox, AdapterOutboxBatch batch) =>
        h.TransactionalStore.RunTransactionAsync(
            async tx =>
            {
                await outbox.StageAsync(tx, batch);
                return 0;
            },
            RunOptions);

    /// <summary>A transaction that fails the test if the outbox reads or writes before its rules passed.</summary>
    private sealed class UntouchedTransaction : ITransactionContext
    {
        public Task<IReadOnlyList<StoredDocument?>> GetManyAsync(IReadOnlyList<DocumentKey> keys) => throw new InvalidOperationException("read");

        public Task InsertAsync(DocumentKey key, JsonObject content) => throw new InvalidOperationException("insert");

        public Task ReplaceAsync(StoredDocument existing, JsonObject content) => throw new InvalidOperationException("replace");

        public Task RemoveAsync(StoredDocument existing) => throw new InvalidOperationException("remove");
    }
}
