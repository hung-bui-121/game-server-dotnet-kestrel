extern alias sdk;

using sdk::GameServer.Client;
using Shouldly;
using SdkCore = sdk::GameServer.Protocol.Core.V1;

namespace GameServer.Client.Tests;

/// <summary>
/// Slice 028 T051 (FR-080, FR-082, US7 1–2): an error about the targeted player (<c>subject=target</c>) keeps the session and raises
/// nothing on any route; <c>retry=new_request</c> is never resent with the same request id and removes the pending entry, also after an
/// earlier attempt that may have committed; without the details every code behaves as before.
/// </summary>
public sealed class ErrorDetailsClientTests
{
    private static readonly Dictionary<string, string> Target = new() { ["subject"] = "target" };

    private static readonly Dictionary<string, string> NewRequest = new() { ["retry"] = "new_request" };

    public static TheoryData<string, int, int> AccountCodes() => new()
    {
        { ErrorCodes.AccountDeleted, 17, 401 },
        { ErrorCodes.AccountSuspended, 16, 403 },
        { ErrorCodes.SwitchAccount, 19, 409 },
        { ErrorCodes.SessionReplaced, 18, 401 },
    };

    [Theory]
    [MemberData(nameof(AccountCodes))]
    public async Task An_error_about_the_target_keeps_the_session_and_raises_nothing(string code, int codeNumber, int status)
    {
        var (client, transport, _, _) = PendingClients.Create(store: null);
        var events = Watch(client);
        transport.ThenAnswer(FakeTransport.Envelope(status, code, retryable: false, codeNumber, details: Target));

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.Code.ShouldBe(code);
        ex.Error.Details["subject"].ShouldBe("target");
        client.HasSession.ShouldBeTrue();
        events.ShouldBeEmpty();
        transport.Requests.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Account_deleted_without_the_detail_clears_the_session_and_raises_account_blocked_as_before()
    {
        var (client, transport, _, _) = PendingClients.Create(store: null);
        var events = Watch(client);
        transport.ThenAnswer(FakeTransport.Envelope(401, ErrorCodes.AccountDeleted, retryable: false, codeNumber: 17));

        await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        client.HasSession.ShouldBeFalse();
        events.ShouldBe(["blocked:" + ErrorCodes.AccountDeleted]);
    }

    [Fact]
    public async Task Retry_new_request_after_a_commit_unknown_attempt_is_not_resent_and_removes_the_pending_entry()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store, maxRetries: 3);
        transport
            .ThenAnswer(FakeTransport.Envelope(503, ErrorCodes.CommitUnknownRetry, retryable: true, codeNumber: 13, retryAfterMs: 1))
            .ThenAnswer(FakeTransport.Envelope(401, ErrorCodes.IdentityProofInvalid, retryable: false, codeNumber: 14003, details: NewRequest));

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.Code.ShouldBe(ErrorCodes.IdentityProofInvalid);
        ex.Error.RetryWithNewRequest.ShouldBeTrue();
        ex.Error.EarlierAttemptMayHaveCommitted.ShouldBeTrue("the first attempt's outcome stays unknown to the caller");
        transport.Requests.Count.ShouldBe(2);
        store.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Retry_new_request_on_a_retryable_code_is_not_resent()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store, maxRetries: 3);
        transport.Otherwise = _ => FakeTransport.Envelope(503, ErrorCodes.ProviderUnavailable, retryable: true, codeNumber: 14004, retryAfterMs: 1, details: NewRequest);

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.RetryWithNewRequest.ShouldBeTrue();
        transport.Requests.ShouldHaveSingleItem();
        store.Entries.ShouldBeEmpty();
    }

    [Fact]
    public async Task Without_the_detail_a_commit_unknown_then_a_final_code_keeps_the_entry_as_before()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store, maxRetries: 3);
        transport
            .ThenAnswer(FakeTransport.Envelope(503, ErrorCodes.CommitUnknownRetry, retryable: true, codeNumber: 13, retryAfterMs: 1))
            .ThenAnswer(FakeTransport.Envelope(401, ErrorCodes.IdentityProofInvalid, retryable: false, codeNumber: 14003));

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.RetryWithNewRequest.ShouldBeFalse();
        transport.Requests.Count.ShouldBe(2);
        store.Entries.ShouldHaveSingleItem();
    }

    private static Task<CommandResult<SdkCore.SnapshotResponse>> SendAsync(GameServerClient client) =>
        client.SendCommandAsync(PendingClients.Route, PendingClients.Request(), SdkCore.SnapshotResponse.Parser, GameServerClient.NewRequestId());

    private static List<string> Watch(GameServerClient client)
    {
        var events = new List<string>();
        client.AccountBlocked += e => events.Add("blocked:" + e.Code);
        client.SessionReplaced += e => events.Add("replaced:" + e.Code);
        client.Maintenance += e => events.Add("maintenance:" + e.Code);
        client.UpdateRequired += e => events.Add("update:" + e.Code);
        return events;
    }
}
