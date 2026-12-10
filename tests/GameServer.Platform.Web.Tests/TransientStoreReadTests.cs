using System.Net;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Commands;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Persistence;
using GameServer.Platform.Queries;
using GameServer.Platform.Web.Requests;
using GameServer.Protocol.Core.V1;
using GameServer.TestKit;
using GameServer.Tests.Shared;
using Microsoft.Extensions.Logging;
using Sample.Counter.Protocol.V1;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// A store read that fails for a passing reason (<see cref="TransientStoreException"/>: on Couchbase a key-value timeout or temporary
/// failure; here <see cref="StoreFaultInjector.TransientReads"/>) is answered the retryable 503 <c>REQUEST_TIMEOUT</c> with
/// <c>retry_after_ms</c> 1000 and one Warning, never 500 <c>INTERNAL</c> with an Error line: by the query runner for a query, by the
/// error middleware for the snapshot. A command's ambiguous commit keeps <c>COMMIT_UNKNOWN_RETRY</c>.
/// </summary>
public sealed class TransientStoreReadTests
{
    private const string Snapshot = "/api/v1/player/snapshot";
    private const string Caller = "p_caller";

    [Fact]
    public async Task A_query_whose_read_times_out_is_request_timeout_with_one_warning_of_the_runner()
    {
        // The test player header authenticates without a store read (a bearer session is read from the store, before the runner):
        // the first read of the request is the target's status, inside the handler.
        await using var host = await QueryProbeModule.StartAsync();
        var target = (await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret())).PlayerId;
        var client = host.PlayerClient(Caller);
        await QueryProbeModule.SeedAsync(host, target, "Bob", 42);
        var logged = host.LogEntries.Count;
        host.Store.Faults.TransientReads = true;

        var failed = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(target));

        host.Store.Faults.TransientReads = false;
        await ShouldBeRequestTimeoutAsync(failed);
        var line = FailureLines(host, logged).ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Warning);
        line.Category.ShouldBe(QueryRunner.LogCategory);
        line.Message.ShouldBe(
            $"Query qprobe.card of actor {Caller} could not read the store ({typeof(TransientStoreException).FullName}); " +
            "the answer is REQUEST_TIMEOUT, retry after 1000 ms.");
        line.Exception.ShouldBeOfType<TransientStoreException>();

        // The retry the SDK makes after retry_after_ms reads the store again.
        (await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(target))).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_bearer_session_whose_read_times_out_is_request_timeout_with_one_warning_of_the_middleware()
    {
        await using var host = await QueryProbeModule.StartAsync();
        var caller = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var client = host.BearerClient(caller.SessionToken);
        var logged = host.LogEntries.Count;
        host.Store.Faults.TransientReads = true;

        var failed = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(caller.PlayerId, ProbeMode.Status));

        host.Store.Faults.TransientReads = false;
        await ShouldBeRequestTimeoutAsync(failed);
        var line = FailureLines(host, logged).ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Warning);
        line.Category.ShouldEndWith("ExceptionMiddleware");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_snapshot_whose_read_times_out_is_request_timeout_with_one_warning_of_the_middleware(bool filtered)
    {
        await using var host = await SampleTestHost.StartAsync();
        var player = host.PlayerClient("p1");
        var request = new SnapshotRequest();
        if (filtered)
        {
            request.Sections.Add("counter");
        }

        (await player.PostProtobufAsync(Snapshot, request)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var logged = host.LogEntries.Count;
        host.Store.Faults.TransientReads = true;

        var failed = await player.PostProtobufAsync(Snapshot, request);

        host.Store.Faults.TransientReads = false;
        await ShouldBeRequestTimeoutAsync(failed);
        var line = FailureLines(host, logged).ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Warning);
        line.Category.ShouldEndWith("ExceptionMiddleware");
        line.Message.ShouldBe($"Store read failed ({typeof(TransientStoreException).FullName}); the answer is REQUEST_TIMEOUT, retry after 1000 ms.");
        (await player.PostProtobufAsync(Snapshot, request)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>
    /// A command's first read is the replay read of its receipt, outside the transaction. The fault touches reads outside a transaction
    /// only (as on Couchbase, where a transaction never reports this exception), so nothing was staged.
    /// </summary>
    [Fact]
    public async Task A_command_whose_replay_read_times_out_is_request_timeout_and_its_retry_commits()
    {
        await using var host = await SampleTestHost.StartAsync();
        var player = host.PlayerClient("p1");
        var requestId = ProtobufHttp.NewRequestId();
        var logged = host.LogEntries.Count;
        host.Store.Faults.TransientReads = true;

        var failed = await player.PostProtobufAsync("/api/v1/counter/increment", new IncrementRequest { By = 3 }, requestId);

        host.Store.Faults.TransientReads = false;
        await ShouldBeRequestTimeoutAsync(failed);

        // The gate's own read fails first and keeps the previous gate state (its own Warning); the command's failure is one line.
        var lines = FailureLines(host, logged);
        lines.ShouldAllBe(l => l.Level == LogLevel.Warning);
        lines.Where(l => l.Category.EndsWith("ExceptionMiddleware", StringComparison.Ordinal)).ShouldHaveSingleItem().Message.ShouldBe(
            $"Store read failed ({typeof(TransientStoreException).FullName}); the answer is REQUEST_TIMEOUT, retry after 1000 ms.");
        var retry = await (await player.PostProtobufAsync("/api/v1/counter/increment", new IncrementRequest { By = 3 }, requestId)).ReadProtobufAsync<CommandResponse>();
        retry.Replayed.ShouldBeFalse();
    }

    /// <summary>The fault is a failed read: a transaction (and the reads inside it) is not affected.</summary>
    [Fact]
    public async Task The_transient_read_fault_leaves_transactions_alone()
    {
        await using var host = await SampleTestHost.StartAsync();
        var store = host.Store;
        var key = ReceiptDocument.KeyFor("never-written");
        store.Faults.TransientReads = true;

        var read = await store.RunTransactionAsync(async tx => (await tx.GetManyAsync([key])).Count, new TransactionRunOptions(TimeSpan.FromSeconds(1)));

        read.ShouldBe(1);
        await Should.ThrowAsync<TransientStoreException>(() => store.GetAsync(key, CancellationToken.None));
        await Should.ThrowAsync<TransientStoreException>(() => store.GetManyAsync([key], CancellationToken.None));
    }

    [Fact]
    public async Task An_ambiguous_commit_of_a_command_is_still_commit_unknown_retry()
    {
        await using var host = await SampleTestHost.StartAsync();
        var player = host.PlayerClient("p1");
        var requestId = ProtobufHttp.NewRequestId();
        host.Store.Faults.Enqueue(StoreFault.AmbiguousAfterCommit);

        var ambiguous = await player.PostProtobufAsync("/api/v1/counter/increment", new IncrementRequest { By = 3 }, requestId);

        ambiguous.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        var error = await ambiguous.ReadErrorAsync();
        error.Code.ShouldBe("COMMIT_UNKNOWN_RETRY");
        error.Retryable.ShouldBeTrue();
        error.RetryAfterMs.ShouldBe(1000);
        var retry = await (await player.PostProtobufAsync("/api/v1/counter/increment", new IncrementRequest { By = 3 }, requestId)).ReadProtobufAsync<CommandResponse>();
        retry.Replayed.ShouldBeTrue();
    }

    /// <summary>
    /// The Warning and Error lines logged since <paramref name="logged"/>, without the request event: that one line per request takes
    /// its level from the HTTP status (Error for every 5xx, <see cref="RequestLog"/>), whatever failed.
    /// </summary>
    private static CapturedLog[] FailureLines(TestHost host, int logged) =>
        host.LogEntries.Skip(logged).Where(e => e.Level >= LogLevel.Warning && e.Category != RequestLog.Category).ToArray();

    private static async Task ShouldBeRequestTimeoutAsync(HttpResponseMessage response)
    {
        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter.ShouldNotBeNull();
        var error = await response.ReadErrorAsync();
        error.Code.ShouldBe("REQUEST_TIMEOUT");
        error.Retryable.ShouldBeTrue();
        error.RetryAfterMs.ShouldBe(1000);
    }
}
