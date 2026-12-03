using System.Net;
using GameServer.Modules.Economy;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Commands;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 022 T021 (FG-034, FR-010, SC-002): what a failed guest login left in the store, per code. The identity mapping is written
/// before and outside the profile transaction, so it exists after every failed first login (a retry reuses it). 409
/// <c>CONCURRENT_UPDATE</c> and 500 <c>INTERNAL</c> of a failed transaction commit nothing else (a retried first login is new);
/// 503 <c>COMMIT_UNKNOWN_RETRY</c> after the commit and 500 <c>INTERNAL</c> after the profile commit leave the profile written
/// (epoch + 1, creation), so the retry is a returning login. In-memory and, with <c>GAMESERVER_TEST_STORE=File</c>, File store.
/// The three lost insert races (also 409) are pinned on the writer (<c>AccountWriterTests</c>).
/// </summary>
public sealed class LoginCommitStateTests
{
    private const long StartingGold = 100;
    private const string SnapshotRoute = "/api/v1/player/snapshot";

    private static readonly string ProfileCollection = IdentityAggregates.ProfileDescriptor.Collection;

    private static readonly string[] SeededCollections =
    [
        ProfileCollection,
        "pa_" + EconomyAggregates.Wallet,
        "pa_" + StartingStateAggregates.Starter,
        ReceiptDocument.Collection,
        StartingStateModule.ClaimCollection,
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_expired_profile_transaction_answers_409_and_commits_nothing_but_the_mapping(bool returning)
    {
        // Expiration 0: the first write conflict expires the transaction (an expired transaction never reached its commit point).
        await using var host = await StartAsync(s => s["GameServer:Transactions:ExpirationSeconds"] = "0");
        var (localId, secret, first) = await PrepareAsync(host, returning);
        var before = Counts(host);
        host.Store.Faults.OnlyWhenWritingCollection = ProfileCollection;
        host.Store.Faults.Enqueue(StoreFault.ConflictOnce);

        await ShouldFailAsync(host, localId, secret, HttpStatusCode.Conflict, "CONCURRENT_UPDATE", retryable: true);

        host.Store.Faults.Pending.ShouldBe(0);
        await ShouldHaveCommittedNothingAsync(host, localId, secret, first, before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_profile_transaction_answers_500_and_commits_nothing_but_the_mapping(bool returning)
    {
        await using var host = await StartAsync();
        var (localId, secret, first) = await PrepareAsync(host, returning);
        var before = Counts(host);
        host.Store.Faults.OnlyWhenWritingCollection = ProfileCollection;
        host.Store.Faults.Enqueue(StoreFault.FailBeforeCommit);

        await ShouldFailAsync(host, localId, secret, HttpStatusCode.InternalServerError, "INTERNAL", retryable: false);

        await ShouldHaveCommittedNothingAsync(host, localId, secret, first, before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ambiguous_commit_after_the_profile_write_answers_503_and_the_retry_is_a_returning_login(bool returning)
    {
        await using var host = await StartAsync();
        var (localId, secret, first) = await PrepareAsync(host, returning);
        var before = Counts(host);
        host.Store.Faults.OnlyWhenWritingCollection = ProfileCollection;
        host.Store.Faults.Enqueue(StoreFault.AmbiguousAfterCommit);

        await ShouldFailAsync(host, localId, secret, HttpStatusCode.ServiceUnavailable, "COMMIT_UNKNOWN_RETRY", retryable: true);

        await ShouldHaveCommittedTheProfileAsync(host, localId, secret, first, before);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failure_after_the_profile_commit_answers_500_and_the_retry_is_a_returning_login(bool returning)
    {
        await using var host = await StartAsync();
        var (localId, secret, first) = await PrepareAsync(host, returning);
        var before = Counts(host);
        var completion = host.Services.GetRequiredService<LoginCompletion>();
        completion.AfterProfileWritten = _ =>
        {
            completion.AfterProfileWritten = null;
            throw new InvalidOperationException("Injected failure after the profile commit (session write).");
        };

        await ShouldFailAsync(host, localId, secret, HttpStatusCode.InternalServerError, "INTERNAL", retryable: false);

        await ShouldHaveCommittedTheProfileAsync(host, localId, secret, first, before);
    }

    private static async Task<(string LocalId, byte[] Secret, LoginResponse? First)> PrepareAsync(TestHost host, bool returning)
    {
        var (localId, secret) = (IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var first = returning ? await host.Client().LoginAsync(localId, secret) : null;
        return (localId, secret, first);
    }

    private static async Task ShouldFailAsync(TestHost host, string localId, byte[] secret, HttpStatusCode status, string code, bool retryable)
    {
        var refused = await host.Client().PostLoginAsync(localId, secret);
        refused.StatusCode.ShouldBe(status);
        var error = await refused.ReadErrorAsync();
        error.Code.ShouldBe(code);
        error.Retryable.ShouldBe(retryable);
    }

    /// <summary>Nothing but the mapping: no profile change, the old session still works, a retried first login creates the player.</summary>
    private static async Task ShouldHaveCommittedNothingAsync(TestHost host, string localId, byte[] secret, LoginResponse? first, int[] before)
    {
        Delta(before, Counts(host)).ShouldBe([0, 0, 0, 0, 0]);
        var playerId = MappedPlayer(host, localId);
        if (first is null)
        {
            host.Store.Peek(new DocumentKey(ProfileCollection, playerId)).ShouldBeNull();
        }
        else
        {
            Epoch(host, playerId).ShouldBe(1);
            (await SnapshotAsync(host, first.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK, "the session is unchanged");
        }

        var retry = await host.Client().LoginAsync(localId, secret);

        retry.PlayerId.ShouldBe(playerId, "the retry reuses the mapping");
        retry.IsNewPlayer.ShouldBe(first is null);
        Epoch(host, playerId).ShouldBe(first is null ? 1 : 2);
        Delta(before, Counts(host)).ShouldBe(first is null ? [1, 1, 1, 1, 0] : [0, 0, 0, 0, 0]);
    }

    /// <summary>The profile commit happened (epoch + 1, creation once); the old token is replaced; the retry is not new.</summary>
    private static async Task ShouldHaveCommittedTheProfileAsync(TestHost host, string localId, byte[] secret, LoginResponse? first, int[] before)
    {
        var playerId = MappedPlayer(host, localId);
        Delta(before, Counts(host)).ShouldBe(first is null ? [1, 1, 1, 1, 0] : [0, 0, 0, 0, 0]);
        Epoch(host, playerId).ShouldBe(first is null ? 1 : 2);
        if (first is not null)
        {
            var old = await SnapshotAsync(host, first.SessionToken);
            old.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await old.ReadErrorAsync()).Code.ShouldBe("SESSION_REPLACED");
        }

        var retry = await host.Client().LoginAsync(localId, secret);

        retry.PlayerId.ShouldBe(playerId);
        retry.IsNewPlayer.ShouldBeFalse("the creation was committed by the failed attempt");
        Epoch(host, playerId).ShouldBe(first is null ? 2 : 3);
        Delta(before, Counts(host)).ShouldBe(first is null ? [1, 1, 1, 1, 0] : [0, 0, 0, 0, 0], "the creation and its receipt exist once");
        (await SnapshotAsync(host, retry.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    private static string MappedPlayer(TestHost host, string localId) =>
        host.Store.Peek(new DocumentKey(IdentityCollections.Identities, GuestCredentials.MappingKey(localId)))
            .ShouldNotBeNull("the mapping is written before the profile transaction")["playerId"]!.GetValue<string>();

    private static long Epoch(TestHost host, string playerId) =>
        host.Store.Peek(new DocumentKey(ProfileCollection, playerId)).ShouldNotBeNull()["state"]!["sessionEpoch"]!.GetValue<long>();

    private static Task<HttpResponseMessage> SnapshotAsync(TestHost host, string token) =>
        host.BearerClient(token).PostProtobufAsync(SnapshotRoute, new SnapshotRequest());

    private static Task<TestHost> StartAsync(Action<Dictionary<string, string?>>? settings = null) =>
        SampleTestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule<EconomyModule>().AddModule(new StartingStateModule()),
            settings: s =>
            {
                s["Identity:LoginPerLocalIdPerMinute"] = "100";
                settings?.Invoke(s);
            },
            services: s => s.AddSingleton(StartingStateBehaviour.Grant(StartingGold)));

    private static int[] Counts(TestHost host) => SeededCollections.Select(host.Store.Count).ToArray();

    private static int[] Delta(int[] before, int[] after) => after.Select((n, i) => n - before[i]).ToArray();
}
