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
/// expiry on a read and drops the document once it is reached. A dead letter keeps no expiry.
/// </summary>
public sealed class CouchbaseReceiptExpiryTests(CouchbaseFixture fixture) : IClassFixture<CouchbaseFixture>
{
    private static readonly TransactionRunOptions Transaction = new(TimeSpan.FromSeconds(10));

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
        await fixture.Store.MarkOutboxRelayedAsync(key, TimeSpan.FromSeconds(3), CancellationToken.None);

        var expiry = (await ExpiryOfAsync(key)).ShouldNotBeNull();
        expiry.ShouldBeInRange(marked.AddSeconds(1), marked.AddSeconds(6));
        var stored = (await fixture.Store.GetAsync(key, CancellationToken.None)).ShouldNotBeNull().Content;
        stored.Select(p => p.Key).ShouldBe(
        [
            "actorId", "actorType", "playerId", "operation", "requestId", "bodyHash", "resultCode", "resultCompact", "configVersion",
            "schemaVersions", "aggregates", "claimKeys", "committedAtUtc",
        ]);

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

        await fixture.Store.MarkOutboxFailedAsync(key, 10, DateTimeOffset.UtcNow, deadLetter: true, CancellationToken.None);

        (await ExpiryOfAsync(key)).ShouldBeNull();
        var stored = (await fixture.Store.GetAsync(key, CancellationToken.None)).ShouldNotBeNull().Content;
        stored["outbox"]!.AsArray().Count.ShouldBe(1);
        stored["outboxDeadLetter"]!.GetValue<bool>().ShouldBeTrue();
    }

    /// <summary>
    /// A later transactional rewrite of a finished receipt (the account purge's anonymization) may drop its expiry, as a
    /// transaction cannot write one; marking it relayed again (nothing left to remove: a touch) sets it back. What the replace
    /// itself did is reported, not asserted: the purge sets the expiry again either way.
    /// </summary>
    [Fact]
    public async Task A_transactionally_rewritten_finished_receipt_gets_its_expiry_back()
    {
        fixture.RequireCouchbase();
        var key = NewKey();
        await InsertInTransactionAsync(key, PendingReceipt(key));
        await fixture.Store.MarkOutboxRelayedAsync(key, TimeSpan.FromHours(1), CancellationToken.None);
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
        await fixture.Store.MarkOutboxRelayedAsync(key, TimeSpan.FromHours(2), CancellationToken.None);

        (await ExpiryOfAsync(key)).ShouldNotBeNull().ShouldBeInRange(marked.AddHours(2).AddSeconds(-5), marked.AddHours(2).AddSeconds(5));
        (await fixture.Store.GetAsync(key, CancellationToken.None)).ShouldNotBeNull().Content["playerId"]!.GetValue<string>().ShouldBe("anon_1");
    }
}
