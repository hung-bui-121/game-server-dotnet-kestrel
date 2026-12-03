using System.Diagnostics.Metrics;
using System.Net;
using GameServer.Modules.Identity;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Queries;
using GameServer.Platform.Web.Requests;
using GameServer.Protocol.Core.V1;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using IdentityWire = GameServer.Modules.Identity.Protocol.V1;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 020 T003, T005, T006, T013 (US1, US2, US3; FR-001..FR-004, FR-020..FR-025, FR-030, FR-031; SC-001, SC-003): the query
/// pipeline end to end over the probe module (<see cref="QueryProbeModule"/>), on the store the run uses (in-memory or File).
/// </summary>
public sealed class QueryPipelineTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private CountingStore _counts = null!;
    private (HttpClient Client, string PlayerId) _caller;
    private (HttpClient Client, string PlayerId) _target;

    public async ValueTask InitializeAsync()
    {
        _host = await QueryProbeModule.StartAsync(services: s => _counts = CountingStore.Install(s));
        _caller = await LoginAsync();
        _target = await LoginAsync();
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task A_query_reads_another_players_card_with_no_write_no_transaction_and_no_n1ql()
    {
        await QueryProbeModule.SeedAsync(_host, _target.PlayerId, "Bob", 42);
        _counts.Reset();

        var response = await QueryAsync(QueryProbeModule.Request(_target.PlayerId));

        response.Code.ShouldBe("OK");
        Result(response).ShouldBe("Bob|42");
        response.ServerTimeUtcMs.ShouldBe(_host.Clock.UtcNow.ToUnixTimeMilliseconds());
        _counts.Writes.ShouldBe(0, "SC-001: a query writes nothing");
        _counts.Transactions.ShouldBe(0, "SC-001: a query opens no transaction");
        _counts.Queries.ShouldBe(0, "FR-003: key-value reads only, no N1QL");
        _counts.Reads.ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task Sending_a_query_twice_gives_two_answers_and_stores_no_receipt()
    {
        await QueryProbeModule.SeedAsync(_host, _target.PlayerId, "Bob", 1);
        _counts.Reset();

        // No X-Request-Id: a query needs none (one is generated for correlation only).
        var first = await QueryAsync(QueryProbeModule.Request(_target.PlayerId));
        await QueryProbeModule.SeedAsync(_host, _target.PlayerId, "Bob", 2);
        var second = await QueryAsync(QueryProbeModule.Request(_target.PlayerId));

        Result(first).ShouldBe("Bob|1");
        Result(second).ShouldBe("Bob|2", "nothing replays a query");
        _host.Store.Count(ReceiptDocument.Collection).ShouldBe(0);
    }

    [Fact]
    public async Task A_player_that_never_wrote_the_aggregate_reads_as_its_default_state()
    {
        var response = await QueryAsync(QueryProbeModule.Request(_target.PlayerId));

        response.Code.ShouldBe("OK");
        Result(response).ShouldBe("|0");
    }

    [Fact]
    public async Task A_business_rejection_answers_http_200_with_its_code_and_details()
    {
        var http = await PostAsync(QueryProbeModule.Request(_target.PlayerId, ProbeMode.RejectBusiness));

        http.StatusCode.ShouldBe(HttpStatusCode.OK);
        var response = await http.ReadProtobufAsync<QueryResponse>();
        response.Code.ShouldBe("QPROBE_UNAVAILABLE");
        response.Result.IsEmpty.ShouldBeTrue();
        response.Details["why"].ShouldBe("business");
    }

    [Fact]
    public async Task A_rejection_with_a_non_200_code_answers_the_error_envelope_with_its_details()
    {
        var http = await PostAsync(QueryProbeModule.Request(_target.PlayerId, ProbeMode.RejectConflict));

        http.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var error = await http.ReadErrorAsync();
        error.Code.ShouldBe("QPROBE_CONFLICT");
        error.Details["why"].ShouldBe("conflict");
    }

    [Theory]
    [InlineData("p_00000000000000000000000000")]
    [InlineData("not a player id")]
    [InlineData("")]
    [InlineData("p_" + "0123456789abcdefghjkmnpqrstvwxyz0123456789abcdefghjkmnpqrstvwxyz")]
    public async Task An_unknown_or_malformed_target_is_unavailable_without_an_account_code(string targetId)
    {
        (await QueryAsync(QueryProbeModule.Request(targetId, ProbeMode.Status))).ShouldSatisfyAllConditions(
            r => r.Code.ShouldBe("OK"),
            r => Result(r).ShouldBe("Unavailable"));
        (await QueryAsync(QueryProbeModule.Request(targetId))).Code.ShouldBe("QPROBE_UNAVAILABLE");
    }

    [Fact]
    public async Task A_target_with_a_pending_deletion_is_unavailable_and_the_caller_keeps_its_session()
    {
        await QueryProbeModule.SeedAsync(_host, _target.PlayerId, "Bob", 1);
        await _host.Services.GetRequiredService<GameServer.Platform.Aggregates.IPlayerAggregateWriter>().UpdateAsync<ProfileState>(
            _target.PlayerId,
            IdentityAggregates.Profile,
            p => p with { Deleted = new DeletionInfo { RequestedAtUtc = _host.Clock.UtcNow, PurgeAfterUtc = _host.Clock.UtcNow.AddDays(30) } },
            CancellationToken.None);

        (await QueryAsync(QueryProbeModule.Request(_target.PlayerId, ProbeMode.Status))).Result.ShouldBe(Wire("Unavailable"));
        (await QueryAsync(QueryProbeModule.Request(_target.PlayerId))).Code.ShouldBe("QPROBE_UNAVAILABLE");
        (await QueryAsync(QueryProbeModule.Request(_caller.PlayerId, ProbeMode.Status))).Result.ShouldBe(Wire("Active"));
    }

    [Fact]
    public async Task A_purged_target_without_profile_is_unavailable()
    {
        await QueryProbeModule.SeedAsync(_host, _target.PlayerId, "Bob", 1);
        var key = new DocumentKey(IdentityAggregates.ProfileDescriptor.Collection, _target.PlayerId);
        await _host.Services.GetRequiredService<ITransactionalDocumentStore>().RunTransactionAsync(
            async tx =>
            {
                await tx.RemoveAsync((await tx.GetManyAsync([key]))[0]!);
                return true;
            },
            new TransactionRunOptions(TimeSpan.FromSeconds(10)));

        (await QueryAsync(QueryProbeModule.Request(_target.PlayerId))).Code.ShouldBe("QPROBE_UNAVAILABLE");
    }

    [Fact]
    public async Task A_banned_target_is_still_shown_and_a_command_banned_caller_may_still_query()
    {
        await QueryProbeModule.SeedAsync(_host, _target.PlayerId, "Bob", 5);
        var writer = _host.Services.GetRequiredService<GameServer.Platform.Aggregates.IPlayerAggregateWriter>();
        await writer.UpdateAsync<ProfileState>(_target.PlayerId, IdentityAggregates.Profile,
            p => p with { Ban = new BanInfo { Scope = [BanInfo.LoginScope] } }, CancellationToken.None);
        await writer.UpdateAsync<ProfileState>(_caller.PlayerId, IdentityAggregates.Profile,
            p => p with { Ban = new BanInfo { Scope = ["qprobe"] } }, CancellationToken.None);

        Result(await QueryAsync(QueryProbeModule.Request(_target.PlayerId))).ShouldBe("Bob|5");
    }

    [Theory]
    [InlineData(ProbeMode.RejectAccountDeleted, "ACCOUNT_DELETED")]
    [InlineData(ProbeMode.ThrowSessionReplaced, "SESSION_REPLACED")]
    public async Task An_account_code_from_a_handler_is_answered_internal_with_one_error_line(ProbeMode mode, string code)
    {
        var http = await PostAsync(QueryProbeModule.Request(_target.PlayerId, mode));

        http.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await http.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        var lines = _host.LogEntries.Where(e => e.Category == QueryRunner.LogCategory && e.Level == LogLevel.Error).ToArray();
        lines.ShouldHaveSingleItem().Message.ShouldContain($"Query qprobe.card of actor {_caller.PlayerId} answered {code}");
        _host.LogEntries.ShouldNotContain(e => e.Category.EndsWith("ExceptionMiddleware", StringComparison.Ordinal) && e.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task A_read_outside_the_declared_reads_is_internal()
    {
        var http = await PostAsync(QueryProbeModule.Request(_target.PlayerId, ProbeMode.Undeclared));

        (await http.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        _host.LogEntries.ShouldContain(e => e.Level == LogLevel.Error && e.Exception != null
            && e.Exception.ToString().Contains("read aggregate 'qp_secret' which is not declared in Reads (FR-022)", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_throwing_handler_is_internal_and_logged_with_operation_and_actor()
    {
        var http = await PostAsync(QueryProbeModule.Request(_target.PlayerId, ProbeMode.Throw));

        http.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await http.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        _host.LogEntries.Where(e => e.Category == QueryRunner.LogCategory).ShouldHaveSingleItem().Message
            .ShouldBe($"Query qprobe.card of actor {_caller.PlayerId} failed: System.InvalidOperationException.");
    }

    [Fact]
    public async Task A_self_query_reads_the_callers_server_only_aggregate_but_never_another_player()
    {
        await QueryProbeModule.SeedAsync(_host, _caller.PlayerId, "Me", 1, secret: "mine");
        await QueryProbeModule.SeedAsync(_host, _target.PlayerId, "Bob", 1, secret: "theirs");

        Result(await QueryAsync(QueryProbeModule.Request(_caller.PlayerId), QueryProbeModule.SelfRoute.Template)).ShouldBe("mine");
        var other = await PostAsync(QueryProbeModule.Request(_target.PlayerId), QueryProbeModule.SelfRoute.Template);

        (await other.ReadErrorAsync()).Code.ShouldBe("INTERNAL", "SC-003: a Self query never reads another player");
        (await other.Content.ReadAsStringAsync()).ShouldNotContain("theirs");
    }

    [Fact]
    public async Task A_broken_target_aggregate_is_aggregate_unreadable_unless_the_handler_maps_it()
    {
        QueryProbeModule.SeedBrokenCard(_host, _target.PlayerId);

        var unhandled = await PostAsync(QueryProbeModule.Request(_target.PlayerId));
        unhandled.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        var error = await unhandled.ReadErrorAsync();
        error.Code.ShouldBe("AGGREGATE_UNREADABLE");
        error.Details["aggregate"].ShouldBe(QueryProbeModule.Card);

        (await QueryAsync(QueryProbeModule.Request(_target.PlayerId, ProbeMode.CatchUnreadable))).Code.ShouldBe("QPROBE_BROKEN");
    }

    [Fact]
    public async Task The_request_log_names_the_query_operation_and_code()
    {
        await QueryAsync(QueryProbeModule.Request(_target.PlayerId, ProbeMode.RejectBusiness));

        var entry = await RequestEventAsync(QueryProbeModule.CardRoute.Template);
        entry.Properties["Operation"].ShouldBe("qprobe.card");
        entry.Properties["ResultCode"].ShouldBe("QPROBE_UNAVAILABLE");
        entry.Properties["Replayed"].ShouldBe(false);
        entry.Properties.ShouldContainKey("DurationMs");
    }

    [Fact]
    public async Task A_query_is_counted_by_operation_and_code_with_its_duration()
    {
        var results = new List<(string? Operation, string? Code)>();
        var durations = new List<string?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Name is "query_results_total" or "query_duration_seconds")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
        {
            lock (results)
            {
                results.Add((Tag(tags, "operation"), Tag(tags, "code")));
            }
        });
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
        {
            lock (durations)
            {
                durations.Add(Tag(tags, "operation"));
            }
        });
        listener.Start();

        await QueryAsync(QueryProbeModule.Request(_caller.PlayerId, ProbeMode.Status), QueryProbeModule.CardRoute.Template);
        await QueryAsync(QueryProbeModule.Request(_caller.PlayerId), QueryProbeModule.SelfRoute.Template);

        lock (results)
        {
            results.ShouldContain(("qprobe.card", "OK"));
            results.ShouldContain(("qprobe.self", "OK"));
        }

        lock (durations)
        {
            durations.ShouldContain("qprobe.self");
        }
    }

    private static string? Tag(ReadOnlySpan<KeyValuePair<string, object?>> tags, string name)
    {
        foreach (var tag in tags)
        {
            if (tag.Key == name)
            {
                return tag.Value as string;
            }
        }

        return null;
    }

    private static Google.Protobuf.ByteString Wire(string value) => new IdentityWire.SetDisplayNameResult { DisplayName = value }.ToByteString();

    private static string Result(QueryResponse response) => IdentityWire.SetDisplayNameResult.Parser.ParseFrom(response.Result).DisplayName;

    private async Task<(HttpClient Client, string PlayerId)> LoginAsync()
    {
        var login = await _host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        return (_host.BearerClient(login.SessionToken), login.PlayerId);
    }

    private Task<HttpResponseMessage> PostAsync(Google.Protobuf.IMessage request, string? route = null) =>
        _caller.Client.PostProtobufAsync(route ?? QueryProbeModule.CardRoute.Template, request);

    private async Task<QueryResponse> QueryAsync(Google.Protobuf.IMessage request, string? route = null)
    {
        var http = await PostAsync(request, route);
        if (http.StatusCode != HttpStatusCode.OK)
        {
            throw new InvalidOperationException($"query → {(int)http.StatusCode} {(await http.ReadErrorAsync()).Code}");
        }

        return await http.ReadProtobufAsync<QueryResponse>();
    }

    private async Task<CapturedLog> RequestEventAsync(string route)
    {
        for (var i = 0; i < 100; i++)
        {
            var entry = _host.LogEntries.LastOrDefault(e => e.Category == RequestLog.Category && Equals(e.Properties.GetValueOrDefault("Route"), route));
            if (entry is not null)
            {
                return entry;
            }

            await Task.Delay(50);
        }

        throw new TimeoutException($"No request event for {route}.");
    }
}
