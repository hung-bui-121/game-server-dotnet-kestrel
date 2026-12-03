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
        rejected.Code.ShouldBe("NO_ACTIVE_BATTLE");
        rejected.Committed.ShouldBeFalse();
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
