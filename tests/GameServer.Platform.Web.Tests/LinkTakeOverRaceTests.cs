using System.Net;
using GameServer.Actors;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Commands;
using GameServer.Platform.Jobs;
using GameServer.Platform.LocalStore;
using GameServer.Protocol.Core.V1;
using GameServer.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using static GameServer.Platform.Web.Tests.LinkTakeOverHttp;
using WireResult = GameServer.Modules.Identity.Protocol.V1.TakeOverLinkResult;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T046 (US3; FR-045, FR-050..FR-053): logins, take-overs, purges and bans of the holder serialize on the holder's profile, so
/// one provider identity is never linked to two players. Interleavings use the kit's login pauses and a commit gate (the next
/// transaction attempt awaits an action after its reads and before its commit).
/// </summary>
public sealed class LinkTakeOverRaceTests
{
    [Theory]
    [InlineData("RequestDeletion", "ACCOUNT_DELETED", HttpStatusCode.Unauthorized)]
    [InlineData("Keep", "CONCURRENT_UPDATE", HttpStatusCode.Conflict)]
    public async Task A_holder_login_paused_after_its_mapping_read_never_regains_the_identity(string policy, string code, HttpStatusCode status)
    {
        await using var host = await TestHost.StartAsync(settings: s => s["Identity:LinkTakeOver:FormerHolder"] = policy);
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        CommandResponse? takeOver = null;

        HttpResponseMessage login;
        using (IdentityTestSeams.PauseAfterMappingRead(host.Services, async _ => takeOver = await TakeOverCommandAsync(host, caller, ticket)))
        {
            login = await host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) });
        }

        takeOver.ShouldNotBeNull().Code.ShouldBe("OK");
        login.StatusCode.ShouldBe(status);
        var error = await login.ReadErrorAsync();
        error.Code.ShouldBe(code);
        if (policy == "Keep")
        {
            error.Details["reason"].ShouldBe(LoginCompletion.IdentityMovedReason);
        }

        Profile(host, holder.PlayerId)!.Identities.ShouldNotContain(KeyOf(pgsId));
        Owner(host, pgsId).ShouldBe(caller.PlayerId);
        var again = await host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) });
        (await again.ReadProtobufAsync<LoginResponse>()).PlayerId.ShouldBe(caller.PlayerId, "the next login maps to the new owner");
    }

    [Fact]
    public async Task A_holder_login_committing_during_the_take_over_makes_it_rerun_and_answer_changed()
    {
        CountingStore gate = null!;
        await using var host = await TestHost.StartAsync(services: s => gate = CountingStore.Install(s));
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        HttpResponseMessage? login = null;
        gate.BeforeNextCommit(async () =>
            login = await host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) }));

        var response = await TakeOverCommandAsync(host, caller, ticket);

        login.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Code.ShouldBe("LINK_NOT_CONFLICTED");
        response.Details[LinkTakeOverRules.StateDetail].ShouldBe("changed");
        Owner(host, pgsId).ShouldBe(holder.PlayerId);
        Profile(host, holder.PlayerId)!.Deleted.ShouldBeNull();
    }

    /// <summary>
    /// Round 2 I2 (FR-052): an orphan take-over writes no holder profile. From its claim read on it serializes with the orphan's first
    /// login on the mapping document, which the account creation rewrites: whichever commits first keeps the identity; the other answers
    /// on that result. A login that commits before the claim read is the next test.
    /// </summary>
    [Theory]
    [InlineData("take-over first")]
    [InlineData("login first")]
    public async Task A_first_login_racing_an_orphan_take_over_ends_on_one_holder(string order)
    {
        CountingStore gate = null!;
        await using var host = await TestHost.StartAsync(services: s => gate = CountingStore.Install(s));
        var pgsId = NewPgsId();
        var orphanId = SeedOrphanMapping(host, pgsId);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        CommandResponse? takeOver = null;
        HttpResponseMessage? login = null;
        Task<HttpResponseMessage> LoginAsync() =>
            host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) });

        if (order == "take-over first")
        {
            // The login read the mapping (the orphan player); the take-over commits before the login creates the account.
            using (IdentityTestSeams.PauseAfterMappingRead(host.Services, async _ => takeOver = await TakeOverCommandAsync(host, caller, ticket)))
            {
                login = await LoginAsync();
            }

            takeOver.ShouldNotBeNull().Code.ShouldBe("OK");
            login.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
            (await login.ReadErrorAsync()).Code.ShouldBe("ACCOUNT_DELETED", "the creation anchor names another player now");
            Owner(host, pgsId).ShouldBe(caller.PlayerId);
            Profile(host, orphanId).ShouldBeNull("the login created nothing");
            Profile(host, caller.PlayerId)!.Identities.ShouldContain(KeyOf(pgsId));
        }
        else
        {
            // The take-over read the mapping and no profile; the login creates the account before the take-over commits.
            gate.BeforeNextCommit(async () => login = await LoginAsync());
            takeOver = await TakeOverCommandAsync(host, caller, ticket);

            login.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.OK);
            (await login.ReadProtobufAsync<LoginResponse>()).PlayerId.ShouldBe(orphanId);
            takeOver.Code.ShouldBe("LINK_NOT_CONFLICTED");
            takeOver.Details[LinkTakeOverRules.StateDetail].ShouldBe("changed", "the holder has a profile now and its epoch is not the ticket's");
            Owner(host, pgsId).ShouldBe(orphanId);
            Profile(host, orphanId)!.Identities.ShouldContain(KeyOf(pgsId));
            Profile(host, caller.PlayerId)!.Identities.ShouldNotContain(KeyOf(pgsId));
        }

        var again = await LoginAsync();
        (await again.ReadProtobufAsync<LoginResponse>()).PlayerId.ShouldBe(Owner(host, pgsId), "the next login enters the one holder");
    }

    /// <summary>
    /// Review r2 C1: the orphan's first login commits after the take-over's bundle read (holder profile: missing) and before its claim
    /// read, which then sees the mapping as the login rewrote it (same player, new version). Neither store validates a read at commit,
    /// so the runner re-reads the missing holder profile after it staged the claim move and re-runs the attempt: the identity stays with
    /// the account the login created.
    /// </summary>
    [Fact]
    public async Task A_first_login_committing_between_the_bundle_read_and_the_claim_read_of_an_orphan_take_over_keeps_the_identity()
    {
        CountingStore gate = null!;
        await using var host = await TestHost.StartAsync(services: s => gate = CountingStore.Install(s));
        var pgsId = NewPgsId();
        var orphanId = SeedOrphanMapping(host, pgsId);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        HttpResponseMessage? login = null;
        Task<HttpResponseMessage> LoginAsync() =>
            host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) });
        gate.BeforeNextTransactionalReadOf(IdentityCollections.Identities, async () => login = await LoginAsync());

        var takeOver = await TakeOverCommandAsync(host, caller, ticket);

        login.ShouldNotBeNull().StatusCode.ShouldBe(HttpStatusCode.OK);
        (await login.ReadProtobufAsync<LoginResponse>()).PlayerId.ShouldBe(orphanId);
        takeOver.Code.ShouldBe("LINK_NOT_CONFLICTED");
        takeOver.Details[LinkTakeOverRules.StateDetail].ShouldBe("changed", "the re-run attempt read the profile the login created");
        Owner(host, pgsId).ShouldBe(orphanId, "never a live account that lists the identity while its mapping names another player");
        Profile(host, orphanId)!.Identities.ShouldContain(KeyOf(pgsId));
        Profile(host, caller.PlayerId)!.Identities.ShouldNotContain(KeyOf(pgsId));
        var again = await LoginAsync();
        (await again.ReadProtobufAsync<LoginResponse>()).PlayerId.ShouldBe(orphanId, "the next login enters the one holder");
    }

    [Fact]
    public async Task Two_callers_taking_over_from_the_same_holder_state_move_the_identity_once()
    {
        await using var host = await TestHost.StartAsync();
        for (var round = 0; round < 10; round++)
        {
            var (holder, pgsId) = await HolderAsync(host);
            var first = await GuestAsync(host);
            var second = await GuestAsync(host);
            var firstTicket = await ConflictTicketAsync(host, first, pgsId);
            var secondTicket = await ConflictTicketAsync(host, second, pgsId);

            var responses = await Task.WhenAll(TakeOverCommandAsync(host, first, firstTicket), TakeOverCommandAsync(host, second, secondTicket));

            responses.Count(r => r.Code == "OK").ShouldBe(1);
            var loser = responses.Single(r => r.Code != "OK");
            loser.Code.ShouldBe("LINK_NOT_CONFLICTED");
            loser.Details[LinkTakeOverRules.StateDetail].ShouldBe("changed");
            var winner = responses[0].Code == "OK" ? first : second;
            var other = winner == first ? second : first;
            Owner(host, pgsId).ShouldBe(winner.PlayerId);
            Profile(host, other.PlayerId)!.Deleted.ShouldBeNull("the loser is not marked for deletion");
            Profile(host, other.PlayerId)!.Identities.ShouldNotContain(KeyOf(pgsId));
            Profile(host, holder.PlayerId)!.SessionEpoch.ShouldBe(2, "one move: login 1, take-over + 1");
        }
    }

    [Fact]
    public async Task The_same_request_id_twice_in_parallel_moves_once_with_one_receipt()
    {
        await using var host = await TestHost.StartAsync();
        for (var round = 0; round < 10; round++)
        {
            var (holder, pgsId) = await HolderAsync(host);
            var caller = await GuestAsync(host);
            var ticket = await ConflictTicketAsync(host, caller, pgsId);
            var requestId = ProtobufHttp.NewRequestId();
            var receipts = Receipts(host);

            var responses = await Task.WhenAll(TakeOverCommandAsync(host, caller, ticket, requestId), TakeOverCommandAsync(host, caller, ticket, requestId));

            responses.ShouldAllBe(r => r.Code == "OK");
            responses[0].ReceiptId.ShouldBe(responses[1].ReceiptId);
            responses.Count(r => r.Replayed).ShouldBe(1);
            Receipts(host).ShouldBe(receipts + 1);
            Profile(host, holder.PlayerId)!.SessionEpoch.ShouldBe(2);
        }
    }

    [Fact]
    public async Task A_gm_ban_committing_during_the_take_over_makes_it_answer_suspended()
    {
        CountingStore gate = null!;
        await using var host = await TestHost.StartAsync(services: s => gate = CountingStore.Install(s));
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        gate.BeforeNextCommit(async () =>
        {
            var gm = new ActorContext("staff-1", ActorType.Gm, holder.PlayerId, "test", "test", new HashSet<string> { IdentityPermissions.PlayerBan }, "corr-ban");
            var ban = await host.Services.GetRequiredService<ICommandRunner>().ExecuteAsync(
                new CommandInvocation(
                    BanPlayerHandler.Operation, gm, Guid.NewGuid().ToString("D"), new string('b', 64), new BanPlayerCommand("abuse", null, ["shop"]), _ => [1]),
                CancellationToken.None);
            ban.Code.Name.ShouldBe("OK");
        });

        var response = await TakeOverCommandAsync(host, caller, ticket);

        response.Code.ShouldBe("LINK_HOLDER_SUSPENDED");
        Owner(host, pgsId).ShouldBe(holder.PlayerId);
    }

    [Fact]
    public async Task A_purge_of_the_holder_during_the_take_over_serializes_and_never_gives_the_identity_to_two_players()
    {
        CountingStore gate = null!;
        await using var host = await TestHost.StartAsync(services: s => gate = CountingStore.Install(s));
        var (holder, pgsId) = await HolderAsync(host);
        (await host.BearerClient(holder.Token).PostProtobufAsync(IdentityModule.DeleteAccountRoute, new RequestAccountDeletionRequest(), ProtobufHttp.NewRequestId()))
            .StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromDays(31));
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        gate.BeforeNextCommit(() => host.Services.GetRequiredService<LeaseJobRunner>().RunOnceAsync(AccountPurgeJob.JobName, CancellationToken.None));

        var response = await TakeOverCommandAsync(host, caller, ticket);

        // The purge committed first: the holder is purging (or already gone with its claim), so nothing moves.
        new[] { "LINK_HOLDER_PURGING", "LINK_NOT_CONFLICTED" }.ShouldContain(response.Code);
        Owner(host, pgsId).ShouldNotBe(caller.PlayerId);
        Profile(host, caller.PlayerId)!.Identities.ShouldNotContain(KeyOf(pgsId));
    }

    [Fact]
    public async Task A_later_purge_of_the_former_holder_keeps_the_moved_claim()
    {
        await using var host = await TestHost.StartAsync();
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        (await TakeOverCommandAsync(host, caller, await ConflictTicketAsync(host, caller, pgsId))).Code.ShouldBe("OK");
        host.Clock.Advance(TimeSpan.FromDays(31));

        await host.Services.GetRequiredService<LeaseJobRunner>().RunOnceAsync(AccountPurgeJob.JobName, CancellationToken.None);

        Profile(host, holder.PlayerId).ShouldBeNull("the former holder is purged");
        Owner(host, pgsId).ShouldBe(caller.PlayerId);
        Profile(host, caller.PlayerId)!.Identities.ShouldContain(KeyOf(pgsId));
    }

    [Theory]
    [InlineData(StoreFault.AmbiguousAfterCommit, true)]
    [InlineData(StoreFault.AmbiguousBeforeCommit, false)]
    public async Task An_ambiguous_commit_resent_with_the_same_id_replays_or_runs_and_never_asks_for_a_proof(StoreFault fault, bool committed)
    {
        await using var host = await TestHost.StartAsync();
        var (_, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        var requestId = ProtobufHttp.NewRequestId();
        host.Store.Faults.OnlyWhenWritingCollection = IdentityCollections.Identities;
        host.Store.Faults.Enqueue(fault);

        var ambiguous = await TakeOverAsync(host, caller, ticket, requestId);
        var resent = await TakeOverCommandAsync(host, caller, ticket, requestId);

        (await ambiguous.ReadErrorAsync()).Code.ShouldBe("COMMIT_UNKNOWN_RETRY");
        resent.Code.ShouldBe("OK");
        resent.Replayed.ShouldBe(committed);
        WireResult.Parser.ParseFrom(resent.Result).AlreadyLinked.ShouldBeFalse();
        Owner(host, pgsId).ShouldBe(caller.PlayerId);
    }
}
