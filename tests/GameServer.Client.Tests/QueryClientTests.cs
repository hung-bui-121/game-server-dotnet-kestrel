extern alias sdk;

using Google.Protobuf;
using sdk::GameServer.Client;
using Shouldly;
using SdkCore = sdk::GameServer.Protocol.Core.V1;
using SdkIdentity = sdk::GameServer.Modules.Identity.Protocol.V1;
using Wire = SampleGame.Protocol.V1;

namespace GameServer.Client.Tests;

/// <summary>
/// Slice 020 T020 (FR-040, FR-041, US4): <c>SendQueryAsync</c> — the value or the business code without an exception, retries like a
/// read, nothing recorded in the pending-command store, no section applied; against a scripted transport and the real SampleGame host.
/// </summary>
public sealed class QueryClientTests
{
    private const string Route = "api/v1/test/query";

    private static TransportResponse Query(string code, IMessage? result = null, long serverTimeUtcMs = 0, params (string Key, string Value)[] details)
    {
        var response = new SdkCore.QueryResponse { Code = code, ServerTimeUtcMs = serverTimeUtcMs };
        if (result is not null)
        {
            response.Result = result.ToByteString();
        }

        foreach (var (key, value) in details)
        {
            response.Details[key] = value;
        }

        return new TransportResponse(200, GameServerClient.ProtobufContentType, response.ToByteArray());
    }

    private static Task<QueryResult<SdkIdentity.SetDisplayNameResult>> SendAsync(GameServerClient client) =>
        client.SendQueryAsync(Route, new SdkIdentity.SetDisplayNameRequest { DisplayName = "x" }, SdkIdentity.SetDisplayNameResult.Parser);

    [Fact]
    public async Task An_ok_answer_is_the_parsed_value_and_nothing_is_recorded_in_the_pending_store()
    {
        var store = new InMemoryPendingCommandStore();
        var (client, transport, _, _) = PendingClients.Create(store);
        var entriesDuringSend = -1;
        transport.OnSend = _ => entriesDuringSend = store.Entries.Count;
        transport.ThenAnswer(Query("OK", new SdkIdentity.SetDisplayNameResult { DisplayName = "Ann" }, serverTimeUtcMs: 1_700_000_000_000));

        var result = await SendAsync(client);

        result.IsOk.ShouldBeTrue();
        result.Code.ShouldBe(ErrorCodes.Ok);
        result.Value!.DisplayName.ShouldBe("Ann");
        result.Details.ShouldBeEmpty();
        result.Response.ServerTimeUtcMs.ShouldBe(1_700_000_000_000);
        entriesDuringSend.ShouldBe(0);
        store.Entries.ShouldBeEmpty();
        var request = transport.Requests.ShouldHaveSingleItem();
        request.Method.ShouldBe("POST");
        request.Url.AbsolutePath.ShouldBe("/" + Route);
        request.Headers.ContainsKey(GameServerClient.RequestIdHeader).ShouldBeTrue();
    }

    [Fact]
    public async Task A_business_code_is_a_result_with_its_details_not_an_exception()
    {
        var (client, transport, _, _) = PendingClients.Create(new InMemoryPendingCommandStore());
        transport.ThenAnswer(Query("PLAYER_UNAVAILABLE", details: ("why", "gone")));

        var result = await SendAsync(client);

        result.IsOk.ShouldBeFalse();
        result.Code.ShouldBe("PLAYER_UNAVAILABLE");
        result.Value.ShouldBeNull();
        result.Details["why"].ShouldBe("gone");
        transport.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_lost_answer_and_a_retryable_envelope_are_retried_like_a_read()
    {
        var (client, transport, _, _) = PendingClients.Create(new InMemoryPendingCommandStore());
        transport.ThenDrop()
            .ThenAnswer(FakeTransport.Envelope(503, ErrorCodes.RequestTimeout, retryable: true))
            .ThenAnswer(Query("OK", new SdkIdentity.SetDisplayNameResult { DisplayName = "Ann" }));

        (await SendAsync(client)).Value!.DisplayName.ShouldBe("Ann");

        transport.Requests.Count.ShouldBe(3);
        transport.Requests.Select(PendingClients.RequestIdOf).Distinct().ShouldHaveSingleItem();
    }

    [Fact]
    public async Task Each_query_call_has_its_own_request_id()
    {
        var (client, transport, _, _) = PendingClients.Create(null);
        transport.Otherwise = _ => Query("OK", new SdkIdentity.SetDisplayNameResult());

        await SendAsync(client);
        await SendAsync(client);

        transport.Requests.Select(PendingClients.RequestIdOf).Distinct().Count().ShouldBe(2);
    }

    [Fact]
    public async Task A_non_200_code_throws()
    {
        var (client, transport, _, _) = PendingClients.Create(null);
        transport.ThenAnswer(FakeTransport.Envelope(409, "QPROBE_CONFLICT", retryable: false, codeNumber: 21102));

        var ex = await Should.ThrowAsync<GameServerException>(() => SendAsync(client));

        ex.Error.Code.ShouldBe("QPROBE_CONFLICT");
        transport.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task An_answer_without_a_code_or_with_an_unreadable_result_is_an_invalid_response()
    {
        var (client, transport, _, _) = PendingClients.Create(null);
        transport.ThenAnswer(Query(string.Empty))
            .ThenAnswer(new TransportResponse(200, GameServerClient.ProtobufContentType, new SdkCore.QueryResponse
            {
                Code = "OK",
                Result = ByteString.CopyFrom(0xFF, 0xFF, 0xFF),
            }.ToByteArray()));

        (await Should.ThrowAsync<GameServerException>(() => SendAsync(client))).Error.Code.ShouldBe(ErrorCodes.InvalidResponse);
        (await Should.ThrowAsync<GameServerException>(() => SendAsync(client))).Error.Code.ShouldBe(ErrorCodes.InvalidResponse);
    }

    [Fact]
    public async Task Another_players_card_from_the_sample_host_leaves_the_callers_sections_unchanged()
    {
        await using var harness = await SdkHarness.StartAsync();
        var (caller, _, _) = harness.NewClient();
        var (target, _, _) = harness.NewClient();
        var (callerId, callerSecret) = SdkHarness.NewDevice();
        var (targetId, targetSecret) = SdkHarness.NewDevice();
        await caller.LoginGuestAsync(callerId, callerSecret);
        await target.LoginGuestAsync(targetId, targetSecret);
        var revs = new[] { "profile", "progression", "wallet" }.ToDictionary(id => id, caller.Sections.RevOf);

        var card = await caller.SendQueryAsync(
            "api/v1/sample/player-card",
            new Wire.PlayerCardRequest { PlayerId = target.PlayerId },
            Wire.PlayerCardResult.Parser);
        var missing = await caller.SendQueryAsync(
            "api/v1/sample/player-card",
            new Wire.PlayerCardRequest { PlayerId = "p_nobody_here" },
            Wire.PlayerCardResult.Parser);

        card.IsOk.ShouldBeTrue();
        card.Value!.PlayerId.ShouldBe(target.PlayerId);
        missing.Code.ShouldBe("PLAYER_UNAVAILABLE");
        revs.Keys.ToDictionary(id => id, caller.Sections.RevOf).ShouldBe(revs);
        caller.HasSession.ShouldBeTrue();
    }
}
