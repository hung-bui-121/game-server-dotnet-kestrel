using System.Net;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Analytics;
using GameServer.Platform.Commands;
using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Testing;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Platform.Web.Tests;
using GameServer.Protocol.Core.V1;
using GameServer.TestKit;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using PlayGames = GameServer.Modules.Identity.Protocol.V1.PlayGamesCredential;
using ProfileState = GameServer.Modules.Identity.ProfileState;
using WireResult = GameServer.Modules.Identity.Protocol.V1.TakeOverLinkResult;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// Slice 028 T081 (SC-003, VERIFY V-CB30..V-CB34) on a real Couchbase with transactions: the identity take-over serializes with the holder's
/// logins and with other take-overs on the holder's profile, its transaction commits the claim, both profiles and the receipt together and
/// replays, the adapter outbox carrier is found by the sweeper's receipts query, and a returning provider login reads its mapping in the
/// profile transaction's one bundle read.
/// </summary>
/// <remarks>The tests share one scope and one forward-only clock; sweeps may relay other tests' receipts, assertions look at their own.</remarks>
public sealed class CouchbaseLinkTakeOverTests(CouchbaseGameFixture fixture) : IClassFixture<CouchbaseGameFixture>
{
    private const string Provider = "pgs";
    private const int ParallelRounds = 5;

    /// <summary>Past the sweeper's minimum age (10 s) and the first relay backoff (30 s).</summary>
    private static readonly TimeSpan PastBackoff = TimeSpan.FromSeconds(31);

    private static readonly FakeClock Clock = new();

    [Theory]
    [InlineData("RequestDeletion", "ACCOUNT_DELETED", HttpStatusCode.Unauthorized)]
    [InlineData("Keep", "CONCURRENT_UPDATE", HttpStatusCode.Conflict)]
    public async Task V_CB30_a_holder_login_paused_after_its_mapping_read_never_regains_the_identity(string policy, string code, HttpStatusCode status)
    {
        await using var host = await StartAsync(s => s["Identity:LinkTakeOver:FormerHolder"] = policy);
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(caller, pgsId);
        CommandResponse? takeOver = null;

        HttpResponseMessage login;
        using (IdentityTestSeams.PauseAfterMappingRead(host.Services, async _ => takeOver = await TakeOverCommandAsync(caller, ticket)))
        {
            login = await ProviderLoginAsync(host, pgsId);
        }

        takeOver.ShouldNotBeNull().Code.ShouldBe("OK");
        login.StatusCode.ShouldBe(status);
        var error = await login.ReadErrorAsync();
        error.Code.ShouldBe(code);
        if (policy == "Keep")
        {
            error.Details["reason"].ShouldBe(LoginCompletion.IdentityMovedReason);
        }

        (await ProfileAsync(host, holder.PlayerId)).Identities.ShouldNotContain(KeyOf(pgsId));
        (await OwnerAsync(pgsId)).ShouldBe(caller.PlayerId);
        (await (await ProviderLoginAsync(host, pgsId)).ReadProtobufAsync<LoginResponse>()).PlayerId.ShouldBe(caller.PlayerId);
    }

    [Fact]
    public async Task V_CB30_a_holder_login_committing_between_the_take_overs_read_and_commit_conflicts_and_the_take_over_answers_changed()
    {
        var recording = new TransactionRecording();
        await using var host = await StartAsync(services: recording.Install);
        using var metrics = new MetricCollector(host.Services.GetRequiredService<PlatformMetrics>());
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(caller, pgsId);
        var holderProfile = new DocumentKey(IdentityAggregates.ProfileDescriptor.Collection, holder.PlayerId);
        var fired = 0;
        HttpResponseMessage? login = null;

        // The first transaction that reads B's profile after this point is the take-over's: B's login commits a new profile revision
        // before the take-over stages its replace, so the take-over's write meets a CAS conflict on Couchbase and its attempt re-runs.
        recording.AfterRead = async keys =>
        {
            if (keys.Contains(holderProfile) && Interlocked.Exchange(ref fired, 1) == 0)
            {
                login = await ProviderLoginAsync(host, pgsId);
            }
        };
        var response = await TakeOverCommandAsync(caller, ticket);
        recording.AfterRead = null;

        login.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Code.ShouldBe("LINK_NOT_CONFLICTED");
        response.Details[LinkTakeOverRules.StateDetail].ShouldBe("changed");
        metrics.SumTagged("txn_retries_total", ("operation", TakeOverLinkHandler.Operation)).ShouldBeGreaterThanOrEqualTo(1);
        (await OwnerAsync(pgsId)).ShouldBe(holder.PlayerId);
        (await ProfileAsync(host, holder.PlayerId)).Deleted.ShouldBeNull();
    }

    [Fact]
    public async Task V_CB31_two_callers_taking_over_from_the_same_holder_state_move_the_identity_once()
    {
        await using var host = await StartAsync();
        for (var round = 0; round < ParallelRounds; round++)
        {
            var (holder, pgsId) = await HolderAsync(host);
            var first = await GuestAsync(host);
            var second = await GuestAsync(host);
            var firstTicket = await ConflictTicketAsync(first, pgsId);
            var secondTicket = await ConflictTicketAsync(second, pgsId);

            var responses = await Task.WhenAll(
                Task.Run(() => TakeOverCommandAsync(first, firstTicket)), Task.Run(() => TakeOverCommandAsync(second, secondTicket)));

            responses.Count(r => r.Code == "OK").ShouldBe(1);
            var loser = responses.Single(r => r.Code != "OK");
            loser.Code.ShouldBe("LINK_NOT_CONFLICTED");
            loser.Details[LinkTakeOverRules.StateDetail].ShouldBe("changed");
            var winner = responses[0].Code == "OK" ? first : second;
            var other = winner == first ? second : first;
            (await OwnerAsync(pgsId)).ShouldBe(winner.PlayerId);
            var loserProfile = await ProfileAsync(host, other.PlayerId);
            loserProfile.Deleted.ShouldBeNull("the loser is not marked for deletion");
            loserProfile.Identities.ShouldNotContain(KeyOf(pgsId));
            (await ProfileAsync(host, holder.PlayerId)).SessionEpoch.ShouldBe(2, "one move: login 1, take-over + 1");
        }
    }

    [Fact]
    public async Task V_CB31_the_same_request_id_twice_in_parallel_moves_once_with_one_receipt()
    {
        await using var host = await StartAsync();
        for (var round = 0; round < ParallelRounds; round++)
        {
            var (holder, pgsId) = await HolderAsync(host);
            var caller = await GuestAsync(host);
            var ticket = await ConflictTicketAsync(caller, pgsId);
            var requestId = ProtobufHttp.NewRequestId();

            var responses = await Task.WhenAll(
                Task.Run(() => TakeOverCommandAsync(caller, ticket, requestId)), Task.Run(() => TakeOverCommandAsync(caller, ticket, requestId)));

            responses.ShouldAllBe(r => r.Code == "OK");
            responses[0].ReceiptId.ShouldBe(responses[1].ReceiptId);
            responses.Count(r => r.Replayed).ShouldBe(1);
            (await OwnerAsync(pgsId)).ShouldBe(caller.PlayerId);
            (await ProfileAsync(host, holder.PlayerId)).SessionEpoch.ShouldBe(2);
        }
    }

    [Fact]
    public async Task V_CB32_an_adapter_outbox_carrier_committed_without_its_inline_relay_is_delivered_by_the_sweeper()
    {
        var sink = new InMemoryAnalyticsSink();
        await using var host = await StartAsync(services: s => s.AddSingleton<IAnalyticsSink>(sink));
        var outbox = host.Services.GetRequiredService<AdapterOutbox>();
        var store = host.Services.GetRequiredService<ITransactionalDocumentStore>();
        var playerId = "p_adapter_" + Guid.NewGuid().ToString("N")[..16];
        var batch = new AdapterOutboxBatch(playerId, "adapter.cb_link", Guid.NewGuid().ToString("N"));
        batch.AddAnalyticsEvent(TakeOverLinkHandler.IdentityLink, new { action = "probe", role = "receiver", provider = Provider });

        // The adapter's transaction commits; the instance then "crashes" before AdapterOutbox.RelayAsync.
        await store.RunTransactionAsync(
            async tx =>
            {
                await outbox.StageAsync(tx, batch);
                return 0;
            },
            new TransactionRunOptions(TimeSpan.FromSeconds(10)));
        var carrierKey = AdapterOutbox.CarrierKeyOf(batch);
        ReceiptDocument.IsPending((await fixture.Store.GetAsync(carrierKey, CancellationToken.None)).ShouldNotBeNull().Content).ShouldBeTrue();
        sink.OfEvent(TakeOverLinkHandler.IdentityLink.Name).ShouldNotContain(r => r["userID"]!.GetValue<string>() == playerId);

        Clock.Advance(PastBackoff);
        (await host.Services.GetRequiredService<OutboxSweeper>().SweepOnceAsync(CancellationToken.None)).ShouldBeGreaterThanOrEqualTo(1);

        var record = sink.OfEvent(TakeOverLinkHandler.IdentityLink.Name).Where(r => r["userID"]!.GetValue<string>() == playerId).ShouldHaveSingleItem();
        record["action"]!.GetValue<string>().ShouldBe("probe");
        ReceiptDocument.IsPending((await fixture.Store.GetAsync(carrierKey, CancellationToken.None)).ShouldNotBeNull().Content)
            .ShouldBeFalse("the sweeper finished the carrier");
    }

    [Fact]
    public async Task V_CB33_the_take_over_commits_the_claim_both_profiles_and_the_receipt_and_its_resend_replays()
    {
        var sink = new InMemoryAnalyticsSink();
        await using var host = await StartAsync(services: s => s.AddSingleton<IAnalyticsSink>(sink));
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(caller, pgsId);
        var requestId = ProtobufHttp.NewRequestId();

        var response = await TakeOverCommandAsync(caller, ticket, requestId);

        response.Code.ShouldBe("OK");
        response.Replayed.ShouldBeFalse();
        var result = WireResult.Parser.ParseFrom(response.Result);
        result.AlreadyLinked.ShouldBeFalse();
        (await OwnerAsync(pgsId)).ShouldBe(caller.PlayerId);
        (await ProfileAsync(host, caller.PlayerId)).Identities.ShouldContain(KeyOf(pgsId));
        var former = await ProfileAsync(host, holder.PlayerId);
        former.Identities.ShouldNotContain(KeyOf(pgsId));
        former.Deleted.ShouldNotBeNull("default former holder policy RequestDeletion");
        former.SessionEpoch.ShouldBe(2);
        (await fixture.Store.GetAsync(ReceiptDocument.KeyFor(response.ReceiptId), CancellationToken.None)).ShouldNotBeNull();
        sink.OfEvent(TakeOverLinkHandler.IdentityLink.Name).Where(r => r["receiptId"]!.GetValue<string>() == response.ReceiptId)
            .Select(r => r["userID"]!.GetValue<string>()).Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(new[] { caller.PlayerId, holder.PlayerId }.Order(StringComparer.Ordinal).ToArray(), "one identity_link event per player (FR-013)");

        var resent = await TakeOverCommandAsync(caller, ticket, requestId);

        resent.Code.ShouldBe("OK");
        resent.Replayed.ShouldBeTrue();
        resent.ReceiptId.ShouldBe(response.ReceiptId);
        resent.Result.ShouldBe(response.Result);
        (await ProfileAsync(host, holder.PlayerId)).SessionEpoch.ShouldBe(2, "the replay moves nothing");
    }

    [Fact]
    public async Task V_CB34_a_returning_provider_login_reads_its_mapping_with_the_profile_in_one_bundle_read()
    {
        var recording = new TransactionRecording();
        await using var host = await StartAsync(services: recording.Install);
        var (holder, pgsId) = await HolderAsync(host);
        var bundle = new[]
        {
            new DocumentKey(IdentityAggregates.ProfileDescriptor.Collection, holder.PlayerId),
            new DocumentKey(IdentityCollections.Identities, KeyOf(pgsId)),
        };
        recording.Clear();

        var login = await (await ProviderLoginAsync(host, pgsId)).ReadProtobufAsync<LoginResponse>();

        login.PlayerId.ShouldBe(holder.PlayerId);
        login.IsNewPlayer.ShouldBeFalse();
        recording.ReadKeys.ShouldContain(keys => keys.SequenceEqual(bundle), "the profile transaction reads the anchor key with the profile");
    }

    private Task<CouchbaseGameHost> StartAsync(Action<Dictionary<string, string?>>? settings = null, Action<IServiceCollection>? services = null)
    {
        fixture.RequireCouchbase();
        return CouchbaseGameHost.StartAsync(fixture, Clock, settings, services: services);
    }

    private static string KeyOf(string pgsId) => Provider + ":" + pgsId;

    private static ProviderCredential Pgs(string pgsId) => new() { PlayGames = new PlayGames { ServerAuthCode = FakeIdentityAdapter.Prefix + pgsId } };

    private static async Task<GamePlayer> GuestAsync(CouchbaseGameHost host)
    {
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        return new GamePlayer(host.BearerClient(login.SessionToken), login.PlayerId);
    }

    /// <summary>A guest that linked a new Play Games identity (fake adapter of the Development host).</summary>
    private static async Task<(GamePlayer Holder, string PgsId)> HolderAsync(CouchbaseGameHost host)
    {
        var holder = await GuestAsync(host);
        var pgsId = "g" + Guid.NewGuid().ToString("N")[..20];
        (await holder.CommandAsync(IdentityModule.LinkRoute, new LinkIdentityRequest { Credential = Pgs(pgsId) })).Code.ShouldBe("OK");
        return (holder, pgsId);
    }

    private static async Task<string> ConflictTicketAsync(GamePlayer caller, string pgsId)
    {
        var refused = await caller.PostAsync(IdentityModule.LinkRoute, new LinkIdentityRequest { Credential = Pgs(pgsId) });
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        return (await refused.ReadErrorAsync()).Details["conflict_ticket"];
    }

    private static async Task<CommandResponse> TakeOverCommandAsync(GamePlayer caller, string ticket, string? requestId = null)
    {
        var response = await caller.PostAsync(IdentityModule.TakeOverLinkRoute, new TakeOverLinkRequest { ConflictTicket = ticket }, requestId);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadProtobufAsync<CommandResponse>();
    }

    private static Task<HttpResponseMessage> ProviderLoginAsync(CouchbaseGameHost host, string pgsId) =>
        host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) });

    private static async Task<ProfileState> ProfileAsync(CouchbaseGameHost host, string playerId) =>
        (await host.Services.GetRequiredService<ProfileCache>().ReadFreshAsync(playerId, CancellationToken.None)).ShouldNotBeNull();

    private async Task<string?> OwnerAsync(string pgsId) =>
        (await fixture.Store.GetAsync(new DocumentKey(IdentityCollections.Identities, KeyOf(pgsId)), CancellationToken.None))?.Content["playerId"]?.GetValue<string>();
}
