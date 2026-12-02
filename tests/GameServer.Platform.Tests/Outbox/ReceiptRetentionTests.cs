using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Outbox;

/// <summary>
/// Slice 019 T004, T005, T007 (US1, FR-001..FR-004, FR-006) on the in-memory store with a fake clock: every receipt is committed
/// pending and finished by the relay, which keeps only the replay fields and sets the expiry <c>committedAt + ReceiptRetentionHours</c>;
/// a resend replays inside the window, before or after the strip, and runs as a new command once the receipt expired; a dead letter
/// keeps its outbox and never expires; a <c>v0.7.0</c> receipt replays and is finished on its relay.
/// </summary>
public sealed class ReceiptRetentionTests
{
    /// <summary>The fields a finished receipt keeps (FR-002), in stored order; the correlation id is absent (equal to the request id).</summary>
    private static readonly string[] ReplayFields =
    [
        "actorId", "actorType", "playerId", "operation", "requestId", "bodyHash", "resultCode", "resultCompact", "configVersion",
        "schemaVersions", "aggregates", "claimKeys", "committedAtUtc",
    ];

    private static readonly TimeSpan JustBefore = TimeSpan.FromMilliseconds(1);

    private static JsonObject? Receipt(RunnerHarness h, string receiptId) => h.Store.Peek(ReceiptDocument.KeyFor(receiptId));

    /// <summary>The harness actor's correlation id differs from any request id; a client that sends none correlates by request id.</summary>
    private static void UseRequestIdAsCorrelation(RunnerHarness h, string receiptId)
    {
        var key = ReceiptDocument.KeyFor(receiptId);
        var stored = h.Store.Peek(key)!;
        stored["correlationId"] = stored["requestId"]!.GetValue<string>();
        h.Store.Seed(key, stored);
    }

    [Fact]
    public async Task A_relayed_receipt_keeps_only_the_replay_fields_and_expires_retention_hours_after_its_commit()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        var execution = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(2, "hello"));
        UseRequestIdAsCorrelation(h, execution.ReceiptId!);
        h.Clock.Advance(TimeSpan.FromSeconds(11));

        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);

        h.Store.Count(CounterModuleDefinition.LogCollection).ShouldBe(1);
        Receipt(h, execution.ReceiptId!)!.Select(p => p.Key).ShouldBe(ReplayFields);

        // Expiry = commit + 25 h (ReplayWindowHours 24 + 1), not relay time + 25 h.
        h.Clock.Advance(TimeSpan.FromHours(25) - TimeSpan.FromSeconds(11) - JustBefore);
        Receipt(h, execution.ReceiptId!).ShouldNotBeNull();
        h.Clock.Advance(JustBefore);
        Receipt(h, execution.ReceiptId!).ShouldBeNull();
    }

    [Fact]
    public async Task A_receipt_without_outbox_entries_is_finished_on_the_same_schedule()
    {
        using var h = new RunnerHarness(o => o.Commands.ReceiptRetentionHours = 30);

        var execution = await h.RunAsync("probe.nochange", JsonSerializer.Deserialize("{}", h.Registry.GetCommand("probe.nochange").RequestType)!, body: "{}");

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        var stored = Receipt(h, execution.ReceiptId!).ShouldNotBeNull();
        stored.ContainsKey("outbox").ShouldBeFalse();
        stored.ContainsKey("outboxPending").ShouldBeFalse();
        h.Clock.Advance(TimeSpan.FromHours(30) - JustBefore);
        Receipt(h, execution.ReceiptId!).ShouldNotBeNull();
        h.Clock.Advance(JustBefore);
        Receipt(h, execution.ReceiptId!).ShouldBeNull();
    }

    [Fact]
    public async Task A_resend_inside_the_window_replays_the_same_bytes_before_and_after_the_strip()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        var requestId = Guid.NewGuid().ToString("D");
        var first = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(5, "x"), requestId: requestId);

        var beforeStrip = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(5, "x"), requestId: requestId);
        Receipt(h, first.ReceiptId!)!.ContainsKey("outbox").ShouldBeTrue();

        h.Clock.Advance(TimeSpan.FromSeconds(11));
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
        Receipt(h, first.ReceiptId!)!.ContainsKey("outbox").ShouldBeFalse();
        h.Clock.Advance(TimeSpan.FromHours(24) - TimeSpan.FromSeconds(12));
        var afterStrip = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(5, "x"), requestId: requestId);

        foreach (var replay in new[] { beforeStrip, afterStrip })
        {
            replay.Replayed.ShouldBeTrue();
            replay.ReceiptId.ShouldBe(first.ReceiptId);
            replay.Result.ShouldBe(first.Result);
        }

        h.Store.Peek(new DocumentKey("pa_counter", "p1"))!["state"]!["value"]!.GetValue<long>().ShouldBe(5);
    }

    [Fact]
    public async Task A_resend_after_the_receipt_expired_runs_as_a_new_command()
    {
        using var h = new RunnerHarness();
        var requestId = Guid.NewGuid().ToString("D");
        var first = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(5, null), requestId: requestId);
        h.Clock.Advance(TimeSpan.FromHours(25));
        Receipt(h, first.ReceiptId!).ShouldBeNull();

        var again = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(5, null), requestId: requestId);

        again.Replayed.ShouldBeFalse();
        again.ReceiptId.ShouldBe(first.ReceiptId);
        h.Store.Peek(new DocumentKey("pa_counter", "p1"))!["state"]!["value"]!.GetValue<long>().ShouldBe(10);
        Receipt(h, again.ReceiptId!).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_dead_lettered_receipt_keeps_its_outbox_and_never_expires()
    {
        using var h = new RunnerHarness(o => o.Outbox.MaxRelayAttempts = 1);

        // probe_log has no consumer: the inline relay fails once, which is the last allowed attempt.
        var execution = await h.RunAsync("probe.outboxflood", 3);

        execution.Code.ShouldBe(CoreErrorCodes.Ok);
        var stored = Receipt(h, execution.ReceiptId!).ShouldNotBeNull();
        stored["outboxDeadLetter"]!.GetValue<bool>().ShouldBeTrue();
        h.Clock.Advance(TimeSpan.FromDays(365));
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(0);

        var kept = Receipt(h, execution.ReceiptId!).ShouldNotBeNull();
        kept["outbox"]!.AsArray().ShouldHaveSingleItem()!["kind"]!.GetValue<string>().ShouldBe("probe_log");
        kept["outboxPending"]!.GetValue<bool>().ShouldBeTrue();
    }

    [Fact]
    public async Task A_v070_receipt_replays_and_gets_the_new_shape_and_expiry_on_its_relay()
    {
        using var h = new RunnerHarness(o => o.Outbox.InlineRelayEnabled = false);
        var requestId = Guid.NewGuid().ToString("D");
        var first = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(3, "old"), requestId: requestId);
        var key = ReceiptDocument.KeyFor(first.ReceiptId!);
        h.Store.Seed(key, AsV070(first.ReceiptId!, h.Store.Peek(key)!));

        var replay = await h.RunAsync(IncrementHandler.Operation, new IncrementCommand(3, "old"), requestId: requestId);

        replay.Replayed.ShouldBeTrue();
        replay.Result.ShouldBe(first.Result);

        h.Clock.Advance(TimeSpan.FromHours(1));
        (await h.Sweeper.SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
        Receipt(h, first.ReceiptId!)!.Select(p => p.Key).ShouldBe(ReplayFields);
        h.Clock.Advance(TimeSpan.FromHours(24) - JustBefore);
        Receipt(h, first.ReceiptId!).ShouldNotBeNull();
        h.Clock.Advance(JustBefore);
        Receipt(h, first.ReceiptId!).ShouldBeNull();
    }

    /// <summary>The <c>v0.7.0</c> shape of a receipt: every field written, padded standard base64, the computed time.</summary>
    private static JsonObject AsV070(string receiptId, JsonObject current)
    {
        var result = ReceiptResultEncoding.Decode(current["resultCompact"]!.GetValue<string>());
        var old = new JsonObject { ["receiptId"] = receiptId, ["gameId"] = "test", ["environmentId"] = "dev" };
        foreach (var (name, value) in current)
        {
            old[name] = name == "resultCompact" ? Convert.ToBase64String(result) : value?.DeepClone();
        }

        old["correlationId"] = current["requestId"]!.GetValue<string>();
        old["outboxAttempts"] = 0;
        old["outboxNextAttemptAtUtc"] = null;
        old["outboxDeadLetter"] = false;
        old["committedAt"] = ReceiptDocument.FromJson(ReceiptDocument.KeyFor(receiptId), current).CommittedAt.ToString("O");
        return old;
    }
}
