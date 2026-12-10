extern alias sdk;

using Google.Protobuf;
using sdk::GameServer.Client;
using Shouldly;
using Economy = sdk::GameServer.Modules.Economy.Protocol.V1;
using SampleWire = SampleGame.Protocol.V1;
using SdkCore = sdk::GameServer.Protocol.Core.V1;

namespace GameServer.Client.Tests;

/// <summary>
/// Slice 022 review r1: C1 — <c>IsDefinitelyNotCommitted</c> describes the whole SDK call, so an earlier attempt that may have
/// committed turns it false and keeps the pending entry; M1 — <c>CommandResult.Committed</c> (a business code can be committed);
/// M2 — a throwing <c>HandlerFailed</c> subscriber never cuts a section batch short nor escapes a login or a committed command.
/// </summary>
public sealed class WholeCallCommitTests
{
    private const string CallerId = "7c2e9a10-4b3d-4e5f-8a6b-1c2d3e4f5a6b";
    private const string Grant = "api/v1/cheat/grant";
    private const string StartRoute = "api/v1/battle/start";
    private const string EndRoute = "api/v1/battle/end";

    private static Task<CommandResult<SdkCore.SnapshotResponse>> SendAsync(GameServerClient client) =>
        client.SendCommandAsync(PendingClients.Route, PendingClients.Request(), SdkCore.SnapshotResponse.Parser, CallerId);

    private static Func<TransportRequest, TransportResponse> FirstAttempt(string kind) => kind switch
    {
        "no response" => _ => throw new TransportException("dropped after the commit"),
        "COMMIT_UNKNOWN_RETRY" => _ => FakeTransport.Envelope(503, ErrorCodes.CommitUnknownRetry, retryable: true, codeNumber: 13),
        "REQUEST_TIMEOUT" => _ => FakeTransport.Envelope(503, ErrorCodes.RequestTimeout, retryable: true, codeNumber: 9),
        "proxy 502" => _ => new TransportResponse(502, "text/html", [1]),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static TransportResponse SecondAnswer(string code) => code switch
    {
        ErrorCodes.Maintenance => FakeTransport.Envelope(503, code, retryable: true, codeNumber: 10),
        ErrorCodes.UpdateRequired => FakeTransport.Envelope(426, code, retryable: false, codeNumber: 11),
        ErrorCodes.Forbidden => FakeTransport.Envelope(403, code, retryable: false, codeNumber: 3),
        ErrorCodes.SessionReplaced => FakeTransport.Envelope(401, code, retryable: false, codeNumber: 18),
        ErrorCodes.AccountSuspended => FakeTransport.Envelope(403, code, retryable: false, codeNumber: 16),
        ErrorCodes.RateLimited => FakeTransport.Envelope(429, code, retryable: true, codeNumber: 7, retryAfterMs: 3_600_000),
        _ => throw new ArgumentOutOfRangeException(nameof(code)),
    };

    public static TheoryData<string, string> UncertainThenNotCommitted()
    {
        var data = new TheoryData<string, string>();
        foreach (var first in new[] { "no response", "COMMIT_UNKNOWN_RETRY", "REQUEST_TIMEOUT", "proxy 502" })
        {
            foreach (var second in new[] { ErrorCodes.Maintenance, ErrorCodes.UpdateRequired, ErrorCodes.Forbidden, ErrorCodes.SessionReplaced, ErrorCodes.AccountSuspended, ErrorCodes.RateLimited })
            {
                data.Add(first, second);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(UncertainThenNotCommitted))]
    public async Task A_not_committed_code_after_an_uncertain_attempt_is_not_definitely_not_committed_and_keeps_the_entry(string first, string second)
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        transport.Then(FirstAttempt(first)).ThenAnswer(SecondAnswer(second));
        GameServerError? raised = null;
        client.Maintenance += e => raised = e;
        client.UpdateRequired += e => raised = e;

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.Code.ShouldBe(second);
        ErrorCodes.IsDefinitelyNotCommitted(second).ShouldBeTrue("the code alone says this attempt committed nothing");
        ex.Error.EarlierAttemptMayHaveCommitted.ShouldBeTrue();
        ex.Error.IsDefinitelyNotCommitted.ShouldBeFalse("the first attempt may have committed");
        transport.Requests.Count.ShouldBe(2);
        store.Entries.ShouldHaveSingleItem().RequestId.ShouldBe(CallerId, "a resend with the same id replays the commit");
        raised?.EarlierAttemptMayHaveCommitted.ShouldBeTrue("the gate events carry the same error");
    }

    private static PendingCommand Pending(GameServerClient client) =>
        new(CallerId, PendingClients.PlayerId, PendingClients.Route, PendingClients.Request().ToByteArray(), client.ServerNow);

    public static TheoryData<string> GateAnswers() => new(ErrorCodes.UpdateRequired, ErrorCodes.Maintenance, ErrorCodes.Forbidden);

    /// <summary>
    /// Review r2 C1: a pending entry exists because an earlier call (maybe in an earlier app run) left its outcome unknown, so its
    /// resend cannot prove nothing committed even on its first attempt, and a final answer keeps the entry.
    /// </summary>
    [Theory]
    [MemberData(nameof(GateAnswers))]
    public async Task A_resend_answered_by_the_gate_is_not_definitely_not_committed_and_keeps_the_entry(string code)
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        var entry = Pending(client);
        store.Record(entry);
        transport.ThenAnswer(SecondAnswer(code));

        var ex = await Should.ThrowAsync<GameServerException>(() => client.ResendPendingAsync(entry, SdkCore.SnapshotResponse.Parser));

        ex.Error.Code.ShouldBe(code);
        transport.Requests.Count.ShouldBe(1);
        ex.Error.EarlierAttemptMayHaveCommitted.ShouldBeTrue();
        ex.Error.IsDefinitelyNotCommitted.ShouldBeFalse();
        store.Entries.ShouldHaveSingleItem().RequestId.ShouldBe(CallerId);
    }

    /// <summary>Review r2 C1: a caller-owned id still in the pending store was sent by an earlier call.</summary>
    [Theory]
    [MemberData(nameof(GateAnswers))]
    public async Task A_caller_owned_id_already_pending_is_not_definitely_not_committed_and_keeps_the_entry(string code)
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        store.Record(Pending(client));
        transport.ThenAnswer(SecondAnswer(code));

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.EarlierAttemptMayHaveCommitted.ShouldBeTrue();
        ex.Error.IsDefinitelyNotCommitted.ShouldBeFalse();
        store.Entries.ShouldHaveSingleItem().RequestId.ShouldBe(CallerId);
    }

    private static readonly TimeSpan MaxAge = new GameServerClientOptions(new Uri("http://x/"), "1", "p", "b").PendingCommandMaxAge;

    /// <summary>
    /// Review r3 M1: an Expired entry may be past the server's replay window, so sending its id again could run the command a second
    /// time; it is refused before any request.
    /// </summary>
    [Fact]
    public async Task Sending_an_expired_pending_id_is_refused_before_any_request()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        var old = new PendingCommand(
            CallerId, PendingClients.PlayerId, PendingClients.Route, PendingClients.Request().ToByteArray(), client.ServerNow - MaxAge - TimeSpan.FromHours(1));
        store.Record(old);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => SendAsync(client));

        ex.Message.ShouldBe($"Pending command {CallerId} is Expired: a resend may run it again on the server. Discard it (DiscardPendingCommand).");
        transport.Requests.ShouldBeEmpty();
        store.Entries.ShouldHaveSingleItem().RecordedAtServerUtc.ShouldBe(old.RecordedAtServerUtc);
    }

    /// <summary>Review r3 M1: every resend through SendCommandAsync keeps the first send's time, so the entry still ages.</summary>
    [Fact]
    public async Task Re_recording_a_pending_id_keeps_the_first_send_time()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, clock) = PendingClients.Create(store);
        transport.Otherwise = _ => FakeTransport.Envelope(503, ErrorCodes.Maintenance, retryable: true, codeNumber: 10);
        await Should.ThrowAsync<GameServerException>(() => SendAsync(client));
        var first = store.Entries.ShouldHaveSingleItem().RecordedAtServerUtc;

        clock.UtcNow += TimeSpan.FromHours(10);
        clock.Monotonic += TimeSpan.FromHours(10);
        await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        store.Entries.ShouldHaveSingleItem().RecordedAtServerUtc.ShouldBe(first);
        client.StatusOf(store.Entries[0]).ShouldBe(PendingCommandStatus.Resendable);

        clock.UtcNow += MaxAge;
        clock.Monotonic += MaxAge;
        client.StatusOf(store.Entries[0]).ShouldBe(PendingCommandStatus.Expired, "the resends did not make it younger");
        await Should.ThrowAsync<InvalidOperationException>(() => SendAsync(client));
        transport.Requests.Count.ShouldBe(2);
    }

    /// <summary>Review r3 M1: an entry recorded for another player is never taken over by this session.</summary>
    [Fact]
    public async Task Sending_another_player_s_pending_id_is_refused_and_the_entry_is_untouched()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        var other = new PendingCommand(CallerId, "p_other", PendingClients.Route, PendingClients.Request().ToByteArray(), client.ServerNow);
        store.Record(other);

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => SendAsync(client));

        ex.Message.ShouldStartWith($"Pending command {CallerId} was recorded for another player");
        transport.Requests.ShouldBeEmpty();
        store.Entries.ShouldHaveSingleItem().PlayerId.ShouldBe("p_other");
    }

    /// <summary>Review r3 m1: the same id with other bytes (or another route) would leave a broken entry; refused before anything.</summary>
    [Theory]
    [InlineData("other bytes")]
    [InlineData("other route")]
    public async Task Sending_a_pending_id_with_other_bytes_or_route_is_refused(string change)
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        var entry = Pending(client);
        store.Record(entry);

        var ex = await Should.ThrowAsync<ArgumentException>(() => change == "other bytes"
            ? client.SendCommandAsync(PendingClients.Route, PendingClients.Request("inventory"), SdkCore.SnapshotResponse.Parser, CallerId)
            : client.SendCommandAsync("api/v1/test/other", PendingClients.Request(), SdkCore.SnapshotResponse.Parser, CallerId));

        ex.Message.ShouldStartWith($"Request id {CallerId} is already pending with other bytes or another route");
        transport.Requests.ShouldBeEmpty();
        store.Entries.ShouldHaveSingleItem().Body.ShouldBe(entry.Body);
    }

    /// <summary>Review r4 m1: a pending id sent before login gets the client UNAUTHENTICATED, which must not claim nothing committed.</summary>
    [Fact]
    public async Task Sending_a_pending_id_without_a_session_is_unauthenticated_and_not_definitely_not_committed()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, session, _) = PendingClients.Create(store);
        var entry = Pending(client);
        store.Record(entry);
        session.Clear();

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.Code.ShouldBe(ErrorCodes.Unauthenticated);
        ex.Error.EarlierAttemptMayHaveCommitted.ShouldBeTrue();
        ex.Error.IsDefinitelyNotCommitted.ShouldBeFalse();
        transport.Requests.ShouldBeEmpty();
        var kept = store.Entries.ShouldHaveSingleItem();
        kept.RecordedAtServerUtc.ShouldBe(entry.RecordedAtServerUtc);
        kept.PlayerId.ShouldBe(entry.PlayerId);
        kept.BodyBytes.ShouldBe(entry.BodyBytes);

        var fresh = await Should.ThrowAsync<GameServerException>(() =>
            client.SendCommandAsync(PendingClients.Route, PendingClients.Request(), SdkCore.SnapshotResponse.Parser, GameServerClient.NewRequestId()));
        fresh.Error.IsDefinitelyNotCommitted.ShouldBeTrue("a new id without a session never reached the server");
    }

    [Fact]
    public async Task A_new_caller_owned_id_answered_by_the_gate_is_definitely_not_committed()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        transport.ThenAnswer(SecondAnswer(ErrorCodes.UpdateRequired));

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.IsDefinitelyNotCommitted.ShouldBeTrue();
        store.Entries.ShouldBeEmpty();
    }

    /// <summary>Review r2 m1: a rejection answer after an uncertain attempt or call says only that this answer rejected.</summary>
    [Theory]
    [InlineData("first answer")]
    [InlineData("after a lost attempt")]
    [InlineData("resend")]
    public async Task A_rejection_result_reports_whether_an_earlier_attempt_may_have_committed(string path)
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        if (path == "after a lost attempt")
        {
            transport.ThenDrop();
        }

        transport.ThenAnswer(FakeTransport.Command("SHOP_SOLD_OUT", codeNumber: 30001));
        CommandResult<SdkCore.SnapshotResponse> result;
        if (path == "resend")
        {
            var entry = Pending(client);
            store.Record(entry);
            result = await client.ResendPendingAsync(entry, SdkCore.SnapshotResponse.Parser);
        }
        else
        {
            result = await SendAsync(client);
        }

        result.Code.ShouldBe("SHOP_SOLD_OUT");
        result.Committed.ShouldBeFalse();
        result.EarlierAttemptMayHaveCommitted.ShouldBe(path != "first answer");

        // FG-067: a command response (HTTP 200, any code) is the server's answer for this id, so a rejected resend leaves no entry.
        store.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_rate_limited_first_attempt_keeps_the_call_definitely_not_committed()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        transport.ThenAnswer(FakeTransport.Envelope(429, ErrorCodes.RateLimited, retryable: true, codeNumber: 7, retryAfterMs: 10))
            .ThenAnswer(FakeTransport.Envelope(426, ErrorCodes.UpdateRequired, retryable: false, codeNumber: 11));

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.EarlierAttemptMayHaveCommitted.ShouldBeFalse();
        ex.Error.IsDefinitelyNotCommitted.ShouldBeTrue();
        store.Entries.ShouldBeEmpty("a final answer after attempts that committed nothing removes the entry (unchanged)");
    }

    [Fact]
    public async Task A_first_attempt_answer_is_unchanged()
    {
        var (client, transport, _, _) = PendingClients.Create(new InMemoryPendingCommandStore());
        transport.ThenAnswer(FakeTransport.Envelope(503, ErrorCodes.Maintenance, retryable: true, codeNumber: 10));

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.EarlierAttemptMayHaveCommitted.ShouldBeFalse();
        ex.Error.IsDefinitelyNotCommitted.ShouldBeTrue();
    }

    [Fact]
    public async Task No_response_after_every_attempt_is_unknown()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store, maxRetries: 1);
        transport.Otherwise = _ => throw new TransportException("dropped");

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.Code.ShouldBe(ErrorCodes.NetworkError);
        ex.Error.EarlierAttemptMayHaveCommitted.ShouldBeTrue();
        ex.Error.IsDefinitelyNotCommitted.ShouldBeFalse();
        store.Entries.ShouldHaveSingleItem();
    }

    /// <summary>Logins never retry an uncertain attempt, so their errors keep the per-code meaning (C1 does not change them).</summary>
    [Fact]
    public async Task A_guest_login_retried_on_409_stays_definitely_not_committed()
    {
        await using var harness = await SdkHarness.StartAsync();
        var (client, transport, _) = harness.NewClient();
        transport.Before = (request, _) => request.Url.AbsolutePath.TrimStart('/') == GameServerClient.LoginRoute
            ? ScriptedTransport.Error(409, ErrorCodes.ConcurrentUpdate, true, 10)
            : null;
        var (localId, secret) = SdkHarness.NewDevice();

        var ex = await Should.ThrowAsync<GameServerException>(() => client.LoginGuestAsync(localId, secret));

        ex.Error.Code.ShouldBe(ErrorCodes.ConcurrentUpdate);
        transport.RequestsTo(GameServerClient.LoginRoute).Count().ShouldBeGreaterThan(1);
        ex.Error.EarlierAttemptMayHaveCommitted.ShouldBeFalse();
        ex.Error.IsDefinitelyNotCommitted.ShouldBeTrue();
    }

    [Fact]
    public void Committed_follows_the_receipt()
    {
        static CommandResult<SdkCore.SnapshotResponse> Result(string code, string receiptId) =>
            new(new SdkCore.CommandResponse { Code = code, ReceiptId = receiptId }, null, false, false);

        Result("OK", "r1").Committed.ShouldBeTrue();
        Result("BATTLE_EXPIRED", "r2").Committed.ShouldBeTrue("a business code committed with CommandOutcome.Commit(result, code)");
        Result("INSUFFICIENT_FUNDS", string.Empty).Committed.ShouldBeFalse("a rejection has no receipt");
    }

    [Fact]
    public async Task A_business_code_committed_by_the_server_reports_committed_and_a_rejection_does_not()
    {
        await using var harness = await SdkHarness.StartAsync();
        var (client, _, _) = harness.NewClient();
        var (localId, secret) = SdkHarness.NewDevice();
        await client.LoginGuestAsync(localId, secret);

        var start = await client.SendCommandAsync(StartRoute, new SampleWire.StartBattleRequest { Stage = 1 }, SampleWire.StartBattleResult.Parser);
        harness.Host.Clock.Advance(TimeSpan.FromDays(2));
        var expired = await client.SendCommandAsync(
            EndRoute, new SampleWire.EndBattleRequest { BattleId = start.Result!.BattleId, Won = true }, SampleWire.EndBattleResult.Parser);
        var rejected = await client.SendCommandAsync(
            EndRoute, new SampleWire.EndBattleRequest { BattleId = start.Result!.BattleId, Won = true }, SampleWire.EndBattleResult.Parser);

        expired.Code.ShouldBe("BATTLE_EXPIRED");
        expired.Committed.ShouldBeTrue();
        expired.ReceiptId.ShouldNotBeNullOrEmpty();
        expired.Result.ShouldNotBeNull("a committed business code carries its committed result (v0.8.0 gate F1)");
        rejected.Code.ShouldBe("NO_ACTIVE_BATTLE");
        rejected.Committed.ShouldBeFalse();
        rejected.Result.ShouldBeNull();
        start.Committed.ShouldBeTrue();
    }

    [Fact]
    public async Task A_throwing_handler_failed_subscriber_never_breaks_a_login_or_a_committed_command()
    {
        await using var harness = await SdkHarness.StartAsync();
        var (client, _, _) = harness.NewClient();
        var seen = new List<string>();
        var resets = 0;
        var reported = 0;
        var storeReported = 0;
        client.Sections.SectionChanged += _ => throw new InvalidOperationException("game handler bug");
        client.Sections.SectionChanged += seen.Add;
        client.Sections.SectionsReset += _ => resets++;
        client.HandlerFailed += _ => throw new InvalidOperationException("error handler bug");
        client.HandlerFailed += _ => reported++;
        client.Sections.HandlerFailed += _ => throw new InvalidOperationException("store error handler bug");
        client.Sections.HandlerFailed += _ => storeReported++;
        var (localId, secret) = SdkHarness.NewDevice();

        var login = await client.LoginGuestAsync(localId, secret);

        var sections = login.Sections.Select(s => s.Id).ToList();
        seen.ShouldBe(sections, "every SectionChanged of the login batch still fired");
        resets.ShouldBe(1);
        reported.ShouldBe(sections.Count);
        storeReported.ShouldBe(sections.Count);
        client.HasSession.ShouldBeTrue();

        seen.Clear();
        var grant = await client.SendCommandAsync(Grant, new Economy.CheatGrantRequest { Resource = "gold", Quantity = 5 }, Economy.CheatGrantResult.Parser);

        grant.Code.ShouldBe("OK");
        grant.Committed.ShouldBeTrue();
        seen.ShouldContain("wallet");
        reported.ShouldBe(sections.Count + seen.Count);
    }

    [Fact]
    public void A_throwing_store_handler_failed_subscriber_never_cuts_a_clear_short()
    {
        var store = new SectionStore();
        store.Set(new SdkCore.Section { Id = "a", Rev = 1, Payload = ByteString.CopyFromUtf8("a") });
        store.Set(new SdkCore.Section { Id = "b", Rev = 1, Payload = ByteString.CopyFromUtf8("b") });
        var seen = new List<string>();
        var resets = 0;
        store.SectionChanged += _ => throw new InvalidOperationException("handler bug");
        store.SectionChanged += seen.Add;
        store.SectionsReset += _ => resets++;
        store.HandlerFailed += _ => throw new InvalidOperationException("error handler bug");

        store.Clear();

        seen.ShouldBe(["a", "b"]);
        resets.ShouldBe(1);
    }
}
