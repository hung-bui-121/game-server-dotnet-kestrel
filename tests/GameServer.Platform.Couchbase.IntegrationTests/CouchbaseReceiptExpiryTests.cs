using System.Diagnostics;
using System.Text.Json.Nodes;
using Couchbase.KeyValue;
using GameServer.Platform.Commands;
using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Persistence;
using Shouldly;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// Slice 019 T006, VERIFY research R1 (FR-003, FR-004): a receipt committed by a transaction (which cannot set an expiry) is
/// finished by one sub-document mutation that removes the relay fields and sets the document expiry; Couchbase then serves the
/// expiry on a read and drops the document once it is reached. A dead letter keeps no expiry. Review r1 M2: what the code relies
/// on is asserted, not reported: every receipt mutation sends its expiry (zero = none, the stored one never preserved), so a
/// failure mark and the supersede path clear an expiry the receipt carries, and a re-finish sets it again whatever a
/// transactional replace did to it.
/// </summary>
public sealed class CouchbaseReceiptExpiryTests(CouchbaseFixture fixture) : IClassFixture<CouchbaseFixture>
{
    private static readonly TransactionRunOptions Transaction = new(TimeSpan.FromSeconds(10));

    /// <summary>Commit time of <see cref="PendingReceipt"/>.</summary>
    private static readonly DateTimeOffset CommittedAt = new(2026, 11, 2, 10, 0, 0, TimeSpan.Zero);

    /// <summary>Longest wait for an expired document to read as missing (the expiry is checked on access).</summary>
    private static readonly TimeSpan ExpiryDeadline = TimeSpan.FromSeconds(20);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private static DocumentKey NewKey() => ReceiptDocument.KeyFor("verify" + Guid.NewGuid().ToString("N")[..26]);

    /// <summary>A pending receipt in the <c>v0.7.0</c> shape: every field the relay strips is present.</summary>
    private static JsonObject PendingReceipt(DocumentKey key) => new()
    {
        ["receiptId"] = key.Key[ReceiptDocument.KeyPrefix.Length..],
        ["gameId"] = "it",
        ["environmentId"] = "it",
        ["actorId"] = "p1",
        ["actorType"] = "player",
        ["playerId"] = "p1",
        ["operation"] = "counter.increment",
        ["requestId"] = "r-1",
        ["bodyHash"] = "00",
        ["resultCode"] = "OK",
        ["resultCompact"] = "AA==",
        ["configVersion"] = "cfg",
        ["schemaVersions"] = new JsonObject(),
        ["aggregates"] = new JsonArray(),
        ["claimKeys"] = new JsonArray(),
        ["committedAtUtc"] = "2026-11-02T10:00:00.000Z",
        ["outbox"] = new JsonArray(new JsonObject { ["entryId"] = "x:0", ["kind"] = "counter_log", ["payload"] = null }),
        ["outboxPending"] = true,
        ["correlationId"] = "r-1",
        ["outboxAttempts"] = 1,
        ["outboxNextAttemptAtUtc"] = "2026-11-02T10:00:30.000Z",
        ["outboxDeadLetter"] = false,
        ["committedAt"] = "2026-11-02T10:00:00+00:00",
    };

    private async Task InsertInTransactionAsync(DocumentKey key, JsonObject content) =>
        await fixture.Store.RunTransactionAsync(async tx =>
        {
            await tx.InsertAsync(key, content);
            return true;
        }, Transaction);

    /// <summary>The document expiry as Couchbase serves it (UTC), or null without one.</summary>
    internal static async Task<DateTime?> ExpiryOfAsync(CouchbaseFixture fixture, DocumentKey key)
    {
        var collection = await fixture.CollectionAsync(key.Collection);
        using var result = await collection.GetAsync(key.Key, new GetOptions().Expiry());
        return result.ExpiryTime is { } time ? (time.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(time, DateTimeKind.Utc) : time.ToUniversalTime()) : null;
    }

    private Task<DateTime?> ExpiryOfAsync(DocumentKey key) => ExpiryOfAsync(fixture, key);

    [Fact]
    public async Task A_transaction_committed_receipt_is_stripped_given_an_expiry_and_gone_once_it_passes()
    {
        fixture.RequireCouchbase();
        var key = NewKey();
        await InsertInTransactionAsync(key, PendingReceipt(key));
        (await ExpiryOfAsync(key)).ShouldBeNull();

        var marked = DateTime.UtcNow;
        (await fixture.Store.MarkOutboxRelayedAsync(key, CommittedAt, TimeSpan.FromSeconds(3), CancellationToken.None)).ShouldBe(ReceiptMarkOutcome.Applied);

        var expiry = (await ExpiryOfAsync(key)).ShouldNotBeNull();
        expiry.ShouldBeInRange(marked.AddSeconds(1), marked.AddSeconds(6));
        var stored = (await fixture.Store.GetAsync(key, CancellationToken.None)).ShouldNotBeNull().Content;
        stored.Select(p => p.Key).ShouldBe(
        [
            "actorId", "actorType", "playerId", "operation", "requestId", "bodyHash", "resultCode", "resultCompact", "configVersion",
            "schemaVersions", "aggregates", "claimKeys", "committedAtUtc",
        ], ignoreOrder: true);

        var watch = Stopwatch.StartNew();
        while (await fixture.Store.GetAsync(key, CancellationToken.None) is not null)
        {
            watch.Elapsed.ShouldBeLessThan(ExpiryDeadline, "the receipt was still readable long after its expiry");
            await Task.Delay(PollInterval);
        }

        TestContext.Current.SendDiagnosticMessage(
            $"R1 VERIFY: expiry {expiry:O} read back {(expiry - marked).TotalSeconds:F1} s after the mutation; " +
            $"the receipt read as missing {(DateTime.UtcNow - marked).TotalSeconds:F1} s after it.");
    }

    [Fact]
    public async Task A_dead_lettered_receipt_keeps_its_outbox_and_no_expiry()
    {
        fixture.RequireCouchbase();
        var key = NewKey();
        await InsertInTransactionAsync(key, PendingReceipt(key));

        (await fixture.Store.MarkOutboxFailedAsync(key, CommittedAt, 10, DateTimeOffset.UtcNow, deadLetter: true, CancellationToken.None))
            .ShouldBe(ReceiptMarkOutcome.Applied);

        (await ExpiryOfAsync(key)).ShouldBeNull();
        var stored = (await fixture.Store.GetAsync(key, CancellationToken.None)).ShouldNotBeNull().Content;
        stored["outbox"]!.AsArray().Count.ShouldBe(1);
        stored["outboxDeadLetter"]!.GetValue<bool>().ShouldBeTrue();
    }

    /// <summary>
    /// Review r1 M2 (a): a sub-document mutation that sends "no expiry" (zero, <c>PreserveTtl(false)</c>) clears an expiry the
    /// document carries, so a failure mark on a pending receipt that inherited one (supersede path) leaves it without any.
    /// </summary>
    [Fact]
    public async Task A_failure_mark_clears_an_expiry_the_pending_receipt_carries()
    {
        fixture.RequireCouchbase();
        var key = NewKey();
        await InsertInTransactionAsync(key, PendingReceipt(key));
        await TouchAsync(key, TimeSpan.FromHours(1));
        (await ExpiryOfAsync(key)).ShouldNotBeNull();

        (await fixture.Store.MarkOutboxFailedAsync(key, CommittedAt, 2, DateTimeOffset.UtcNow, deadLetter: false, CancellationToken.None))
            .ShouldBe(ReceiptMarkOutcome.Applied);

        (await ExpiryOfAsync(key)).ShouldBeNull();
    }

    /// <summary>
    /// Review r1 M2 (b), M1, m2: a resend after the replay window replaces a finished, expiring receipt in a transaction. Whatever
    /// the replace did to the old expiry (reported), the runner's follow-up clears it, and a late finish or failure of the
    /// replaced receipt (its own commit time) changes nothing on the new one.
    /// </summary>
    [Fact]
    public async Task A_receipt_that_supersedes_an_expiring_one_keeps_no_expiry()
    {
        fixture.RequireCouchbase();
        var key = NewKey();
        await InsertInTransactionAsync(key, PendingReceipt(key));
        (await fixture.Store.MarkOutboxRelayedAsync(key, CommittedAt, TimeSpan.FromHours(1), CancellationToken.None)).ShouldBe(ReceiptMarkOutcome.Applied);
        (await ExpiryOfAsync(key)).ShouldNotBeNull();

        var newer = CommittedAt.AddHours(24.5);
        await fixture.Store.RunTransactionAsync(async tx =>
        {
            var current = (await tx.GetManyAsync([key])).Single().ShouldNotBeNull();
            var superseding = PendingReceipt(key);
            superseding["committedAtUtc"] = "2026-11-03T10:30:00.000Z";
            await tx.ReplaceAsync(current, superseding);
            return true;
        }, Transaction);
        var inherited = await ExpiryOfAsync(key);
        TestContext.Current.SendDiagnosticMessage($"Expiry after a transactional replace: {(inherited is null ? "none" : inherited.Value.ToString("O"))}.");

        (await fixture.Store.ClearPendingReceiptExpiryAsync(key, newer, CancellationToken.None)).ShouldBe(ReceiptMarkOutcome.Applied);
        (await ExpiryOfAsync(key)).ShouldBeNull();

        (await fixture.Store.MarkOutboxRelayedAsync(key, CommittedAt, TimeSpan.FromSeconds(1), CancellationToken.None)).ShouldBe(ReceiptMarkOutcome.Skipped);
        (await fixture.Store.MarkOutboxFailedAsync(key, CommittedAt, 10, DateTimeOffset.UtcNow, deadLetter: true, CancellationToken.None))
            .ShouldBe(ReceiptMarkOutcome.Skipped);
        (await ExpiryOfAsync(key)).ShouldBeNull();
        var stored = (await fixture.Store.GetAsync(key, CancellationToken.None)).ShouldNotBeNull().Content;
        stored["outboxPending"]!.GetValue<bool>().ShouldBeTrue();
        stored["outboxDeadLetter"]!.GetValue<bool>().ShouldBeFalse();
    }

    /// <summary>
    /// A later transactional rewrite of a finished receipt (the account purge's anonymization) may keep or drop its expiry (what
    /// it did is reported); re-finishing it (nothing left to remove: a rewrite of its commit time under the CAS) sets the expiry
    /// the purge asks for either way, and a failure mark recorded late on the finished receipt changes nothing (review r1 M1).
    /// </summary>
    [Fact]
    public async Task A_transactionally_rewritten_finished_receipt_gets_its_expiry_back()
    {
        fixture.RequireCouchbase();
        var key = NewKey();
        await InsertInTransactionAsync(key, PendingReceipt(key));
        (await fixture.Store.MarkOutboxRelayedAsync(key, CommittedAt, TimeSpan.FromHours(1), CancellationToken.None)).ShouldBe(ReceiptMarkOutcome.Applied);
        (await ExpiryOfAsync(key)).ShouldNotBeNull();

        await fixture.Store.RunTransactionAsync(async tx =>
        {
            var current = (await tx.GetManyAsync([key])).Single().ShouldNotBeNull();
            var rewritten = (JsonObject)current.Content.DeepClone();
            rewritten["playerId"] = "anon_1";
            await tx.ReplaceAsync(current, rewritten);
            return true;
        }, Transaction);

        var afterReplace = await ExpiryOfAsync(key);
        TestContext.Current.SendDiagnosticMessage($"Expiry after a transactional replace: {(afterReplace is null ? "none" : afterReplace.Value.ToString("O"))}.");

        var marked = DateTime.UtcNow;
        (await fixture.Store.MarkOutboxRelayedAsync(key, CommittedAt, TimeSpan.FromHours(2), CancellationToken.None)).ShouldBe(ReceiptMarkOutcome.Applied);

        (await ExpiryOfAsync(key)).ShouldNotBeNull().ShouldBeInRange(marked.AddHours(2).AddSeconds(-5), marked.AddHours(2).AddSeconds(5));
        (await fixture.Store.GetAsync(key, CancellationToken.None)).ShouldNotBeNull().Content["playerId"]!.GetValue<string>().ShouldBe("anon_1");

        (await fixture.Store.MarkOutboxFailedAsync(key, CommittedAt, 10, DateTimeOffset.UtcNow, deadLetter: true, CancellationToken.None))
            .ShouldBe(ReceiptMarkOutcome.Skipped);
        (await ExpiryOfAsync(key)).ShouldNotBeNull().ShouldBeInRange(marked.AddHours(2).AddSeconds(-5), marked.AddHours(2).AddSeconds(5));
        (await fixture.Store.GetAsync(key, CancellationToken.None)).ShouldNotBeNull().Content.ContainsKey("outboxDeadLetter").ShouldBeFalse();
    }

    private async Task TouchAsync(DocumentKey key, TimeSpan expiry)
    {
        var collection = await fixture.CollectionAsync(key.Collection);
        await collection.TouchAsync(key.Key, expiry);
    }
}
