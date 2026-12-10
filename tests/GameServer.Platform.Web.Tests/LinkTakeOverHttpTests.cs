using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using static GameServer.Platform.Web.Tests.LinkTakeOverHttp;
using ProfileState = GameServer.Modules.Identity.ProfileState;
using WireResult = GameServer.Modules.Identity.Protocol.V1.TakeOverLinkResult;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T044 (US1 3–5, US2, FR-040..FR-049): <c>identity.take_over_link</c> over HTTP with the fake provider and the fake clock — the
/// move in one commit, the holder's sessions ending on this instance, provider login entering the caller, replay, <c>already_linked</c>
/// and the self-heal, every refusal writing nothing, policy <c>Keep</c>, the two analytics records, the ticket length rule and the ban
/// guard.
/// </summary>
public sealed class LinkTakeOverHttpTests
{
    private static readonly ErrorCode GameCode = new(19001, "TAKE_OVER_REFUSED_BY_GAME", 200, false, "The game refuses the take-over.");

    [Fact]
    public async Task The_take_over_moves_the_identity_and_puts_the_holder_on_the_deletion_path_in_one_commit()
    {
        await using var host = await TestHost.StartAsync();
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        var holderEpoch = Profile(host, holder.PlayerId)!.SessionEpoch;
        var attributes = host.Store.Peek(new DocumentKey(IdentityCollections.Identities, KeyOf(pgsId)))!["attributes"]?.ToJsonString();
        var counted = new List<string>();
        using var listener = Listen(counted);

        var response = await TakeOverCommandAsync(host, caller, ticket);

        response.Code.ShouldBe("OK");
        var result = WireResult.Parser.ParseFrom(response.Result);
        result.Provider.ShouldBe(Provider);
        result.AlreadyLinked.ShouldBeFalse();
        var purgeAfter = host.Clock.UtcNow.AddDays(30);
        result.FormerHolderPurgeAfterUtcMs.ShouldBe(purgeAfter.ToUnixTimeMilliseconds());
        var claim = host.Store.Peek(new DocumentKey(IdentityCollections.Identities, KeyOf(pgsId)))!;
        claim["playerId"]!.GetValue<string>().ShouldBe(caller.PlayerId);
        claim["receiptId"]!.GetValue<string>().ShouldBe(response.ReceiptId);
        claim["reassignedAtUtc"].ShouldNotBeNull();
        (claim["attributes"]?.ToJsonString()).ShouldBe(attributes);
        Profile(host, caller.PlayerId)!.Identities.ShouldContain(KeyOf(pgsId));
        var former = Profile(host, holder.PlayerId)!;
        former.Identities.ShouldNotContain(KeyOf(pgsId));
        former.SessionEpoch.ShouldBe(holderEpoch + 1);
        former.Deleted.ShouldBe(new DeletionInfo { RequestedAtUtc = host.Clock.UtcNow, PurgeAfterUtc = purgeAfter });
        response.Updates.ShouldHaveSingleItem().Id.ShouldBe(IdentityAggregates.Profile);
        lock (counted)
        {
            counted.ShouldContain("moved", "other tests of this process may count too");
        }

        host.Logs.ShouldContain(l => l.Contains(
            $"Link take-over: {Provider} identity moved from player {holder.PlayerId} to player {caller.PlayerId}; policy RequestDeletion.",
            StringComparison.Ordinal));

        // The holder's sessions end at once on this instance; a provider login with the identity enters the caller.
        var blocked = await host.BearerClient(holder.Token).PostProtobufAsync(
            IdentityModule.DisplayNameRoute, new SetDisplayNameRequest { DisplayName = "Back" }, ProtobufHttp.NewRequestId());
        blocked.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var error = await blocked.ReadErrorAsync();
        error.Code.ShouldBe("ACCOUNT_DELETED");
        error.Details["purgeAfter"].ShouldBe(purgeAfter.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture));
        var login = await host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) });
        (await login.ReadProtobufAsync<LoginResponse>()).PlayerId.ShouldBe(caller.PlayerId);
    }

    [Fact]
    public async Task A_resend_replays_a_new_request_is_already_linked_and_a_missing_key_is_healed()
    {
        await using var host = await TestHost.StartAsync();
        var (_, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        var requestId = ProtobufHttp.NewRequestId();
        var first = await TakeOverCommandAsync(host, caller, ticket, requestId);
        host.Clock.Advance(TimeSpan.FromMinutes(10));

        var resent = await TakeOverCommandAsync(host, caller, ticket, requestId);
        var again = await TakeOverCommandAsync(host, caller, ticket);

        resent.Replayed.ShouldBeTrue();
        resent.ReceiptId.ShouldBe(first.ReceiptId);
        resent.Result.ShouldBe(first.Result);
        again.Code.ShouldBe("OK");
        WireResult.Parser.ParseFrom(again.Result).ShouldBe(new WireResult { Provider = Provider, AlreadyLinked = true });
        again.Updates.ShouldBeEmpty("nothing to write");

        SetProfile(host, caller.PlayerId, p => p with { Identities = [.. p.Identities.Where(k => k != KeyOf(pgsId))] });
        var receipts = Receipts(host);
        var healed = await TakeOverCommandAsync(host, caller, ticket);

        healed.Code.ShouldBe("OK");
        WireResult.Parser.ParseFrom(healed.Result).AlreadyLinked.ShouldBeTrue();
        Profile(host, caller.PlayerId)!.Identities.ShouldContain(KeyOf(pgsId));
        healed.Updates.ShouldHaveSingleItem();
        Receipts(host).ShouldBe(receipts + 1);
    }

    public static TheoryData<string, string, string?> Refusals() => new()
    {
        { "forged", "LINK_NOT_CONFLICTED", "changed" },
        { "other caller", "LINK_NOT_CONFLICTED", "changed" },
        { "unlinked", "LINK_NOT_CONFLICTED", "unlinked" },
        { "expired", "LINK_NOT_CONFLICTED", "expired" },
        { "third holder", "LINK_NOT_CONFLICTED", "changed" },
        { "same provider", "PROVIDER_ALREADY_LINKED", null },
        { "holder purging", "LINK_HOLDER_PURGING", null },
        { "holder gone", "LINK_HOLDER_PURGING", null },
        { "holder logged in", "LINK_NOT_CONFLICTED", "changed" },
        { "holder banned", "LINK_HOLDER_SUSPENDED", null },
        { "game rule", "TAKE_OVER_REFUSED_BY_GAME", null },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task Every_refusal_writes_nothing_and_has_no_receipt(string scenario, string code, string? state)
    {
        await using var host = await TestHost.StartAsync(
            services: s =>
            {
                if (scenario == "game rule")
                {
                    s.AddSingleton<ILinkTakeOverRule>(new RefuseAll());
                }
            });
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        var claimKey = new DocumentKey(IdentityCollections.Identities, KeyOf(pgsId));
        switch (scenario)
        {
            case "forged": ticket = ticket[..^4] + "AAAA"; break;
            case "other caller": ticket = await ConflictTicketAsync(host, await GuestAsync(host), pgsId); break;
            case "unlinked": await host.Services.GetRequiredService<IKeyValueStore>().RemoveAsync(claimKey, CancellationToken.None); break;
            case "expired": host.Clock.Advance(TimeSpan.FromSeconds(300)); break;
            case "third holder":
                var claim = host.Store.Peek(claimKey)!;
                claim["playerId"] = "p_third";
                host.Store.Seed(claimKey, claim);
                break;
            case "same provider": (await LinkAsync(host, caller, NewPgsId())).StatusCode.ShouldBe(HttpStatusCode.OK); break;
            case "holder purging":
                SetProfile(host, holder.PlayerId, p => p with
                {
                    Deleted = new DeletionInfo { RequestedAtUtc = host.Clock.UtcNow, PurgeAfterUtc = host.Clock.UtcNow, PurgeStartedAtUtc = host.Clock.UtcNow },
                });
                break;
            case "holder gone":
                await RemoveProfileAsync(host, holder.PlayerId);
                break;
            case "holder logged in":
                var login = await host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) });
                login.StatusCode.ShouldBe(HttpStatusCode.OK);
                break;
            case "holder banned":
                SetProfile(host, holder.PlayerId, p => p with { Ban = new BanInfo { Scope = ["shop"], UntilUtc = host.Clock.UtcNow.AddDays(1) } });
                break;
        }

        var before = Snapshot(host, caller, holder, pgsId);
        var receipts = Receipts(host);

        var response = await TakeOverCommandAsync(host, caller, ticket);

        response.Code.ShouldBe(code);
        response.ReceiptId.ShouldBeEmpty();
        if (state is not null)
        {
            response.Details[LinkTakeOverRules.StateDetail].ShouldBe(state);
        }

        Receipts(host).ShouldBe(receipts);
        Snapshot(host, caller, holder, pgsId).ShouldBe(before);
    }

    [Fact]
    public async Task Policy_keep_ends_the_holders_sessions_without_deleting_it_and_the_holder_logs_in_as_guest_without_the_identity()
    {
        await using var host = await TestHost.StartAsync(settings: s => s["Identity:LinkTakeOver:FormerHolder"] = "Keep");
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var guest = await host.Client().LoginAsync(localId, secret);
        var holder = new Party(guest.PlayerId, guest.SessionToken);
        var pgsId = NewPgsId();
        (await LinkAsync(host, holder, pgsId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var caller = await GuestAsync(host);

        var response = await TakeOverCommandAsync(host, caller, await ConflictTicketAsync(host, caller, pgsId));

        WireResult.Parser.ParseFrom(response.Result).FormerHolderPurgeAfterUtcMs.ShouldBe(0);
        Profile(host, holder.PlayerId)!.Deleted.ShouldBeNull();
        (await host.BearerClient(holder.Token).PostProtobufAsync(
                IdentityModule.DisplayNameRoute, new SetDisplayNameRequest { DisplayName = "Old" }, ProtobufHttp.NewRequestId()))
            .StatusCode.ShouldBe(HttpStatusCode.Unauthorized, "the old session ended");
        var again = await host.Client().LoginAsync(localId, secret);
        again.PlayerId.ShouldBe(holder.PlayerId);
        Profile(host, holder.PlayerId)!.Identities.ShouldNotContain(KeyOf(pgsId));
        host.Logs.ShouldContain(l => l.Contains("policy Keep.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Each_player_gets_its_own_identity_link_record_joined_by_the_link_change_id()
    {
        await using var host = await TestHost.StartAsync();
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);

        var response = await TakeOverCommandAsync(host, caller, await ConflictTicketAsync(host, caller, pgsId));
        await host.FlushAnalyticsAsync();

        var records = host.Analytics.OfEvent(TakeOverLinkHandler.IdentityLink.Name);
        records.Count.ShouldBe(2);
        var receiver = records.Single(r => r["role"]!.GetValue<string>() == "receiver");
        var giver = records.Single(r => r["role"]!.GetValue<string>() == "giver");
        receiver["userID"]!.GetValue<string>().ShouldBe(caller.PlayerId);
        giver["userID"]!.GetValue<string>().ShouldBe(holder.PlayerId);
        giver["linkChangeId"]!.GetValue<string>().ShouldBe(receiver["linkChangeId"]!.GetValue<string>());
        foreach (var record in records)
        {
            record["action"]!.GetValue<string>().ShouldBe("take_over");
            record["provider"]!.GetValue<string>().ShouldBe(Provider);
            record["operation"]!.GetValue<string>().ShouldBe(TakeOverLinkHandler.Operation);
            record.ToJsonString().ShouldNotContain(pgsId, customMessage: "never the provider subject");
        }

        giver.ContainsKey("actorId").ShouldBeFalse("the caller's id never lands in the holder's record");
        giver.ToJsonString().ShouldNotContain(caller.PlayerId);
        receiver.ToJsonString().ShouldNotContain(holder.PlayerId);
        response.Code.ShouldBe("OK");
    }

    /// <summary>
    /// Round 2 I2: a provider login that inserted the mapping and then failed to create the account leaves a mapping without a profile.
    /// The identity is not held by a purging account: both calls answer OK and the move writes the claim and the caller only.
    /// </summary>
    [Fact]
    public async Task Link_conflict_and_take_over_of_an_orphan_mapping_answer_OK()
    {
        await using var host = await TestHost.StartAsync();
        var pgsId = NewPgsId();
        var orphanId = SeedOrphanMapping(host, pgsId);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        Open(host, ticket, caller.PlayerId).HolderSessionEpoch.ShouldBe(0, "no profile: the ticket is sealed with epoch 0 (FR-021)");

        var summary = await SummaryQueryAsync(host, caller, ticket);
        var response = await TakeOverCommandAsync(host, caller, ticket);
        await host.FlushAnalyticsAsync();

        summary.Code.ShouldBe("OK");
        var conflict = LinkConflictResult.Parser.ParseFrom(summary.Result);
        conflict.PendingDeletionUntilUtcMs.ShouldBe(0);
        conflict.Summary.IsEmpty.ShouldBeTrue();
        response.Code.ShouldBe("OK");
        var result = WireResult.Parser.ParseFrom(response.Result);
        result.AlreadyLinked.ShouldBeFalse();
        result.FormerHolderPurgeAfterUtcMs.ShouldBe(0);
        Owner(host, pgsId).ShouldBe(caller.PlayerId);
        Profile(host, caller.PlayerId)!.Identities.ShouldContain(KeyOf(pgsId));
        Profile(host, orphanId).ShouldBeNull("a command never creates another player's data");
        response.Updates.ShouldHaveSingleItem().Id.ShouldBe(IdentityAggregates.Profile);
        var record = host.Analytics.OfEvent(TakeOverLinkHandler.IdentityLink.Name).ShouldHaveSingleItem();
        record["role"]!.GetValue<string>().ShouldBe("receiver");
        record["userID"]!.GetValue<string>().ShouldBe(caller.PlayerId);
        (await TakeOverCommandAsync(host, caller, conflict.ConflictTicket)).Code.ShouldBe("OK", "the re-bound ticket is as good");
        var login = await host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) });
        (await login.ReadProtobufAsync<LoginResponse>()).PlayerId.ShouldBe(caller.PlayerId);
    }

    [Fact]
    public async Task A_ticket_above_1024_characters_is_a_bad_request_before_any_work()
    {
        await using var host = await TestHost.StartAsync();
        var caller = await GuestAsync(host);
        var receipts = Receipts(host);

        var response = await TakeOverAsync(host, caller, new string('A', 1025));

        response.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await response.ReadErrorAsync()).Code.ShouldBe("BAD_REQUEST");
        Receipts(host).ShouldBe(receipts);
    }

    [Fact]
    public async Task A_caller_banned_from_the_identity_command_group_is_refused_by_the_guard()
    {
        await using var host = await TestHost.StartAsync();
        var (_, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        var ticket = await ConflictTicketAsync(host, caller, pgsId);
        SetProfile(host, caller.PlayerId, p => p with { Ban = new BanInfo { Scope = ["identity"], UntilUtc = host.Clock.UtcNow.AddDays(1) } });

        var response = await TakeOverAsync(host, caller, ticket);

        (await response.ReadErrorAsync()).Code.ShouldBe("ACCOUNT_SUSPENDED");
        Owner(host, pgsId).ShouldNotBe(caller.PlayerId);
    }

    /// <summary>Replaces a player's profile state in the store (seed) and refreshes this instance's cache.</summary>
    internal static void SetProfile(TestHost host, string playerId, Func<ProfileState, ProfileState> change)
    {
        var key = new DocumentKey(IdentityAggregates.ProfileDescriptor.Collection, playerId);
        var document = host.Store.Peek(key)!;
        var state = Profile(host, playerId)!;
        document["state"] = JsonNode.Parse(AggregateDocumentSerializer.SerializeState(change(state), IdentityAggregates.ProfileDescriptor));
        host.Store.Seed(key, document);
        Profile(host, playerId);
    }

    private static string Snapshot(TestHost host, Party caller, Party holder, string pgsId) =>
        string.Join(
            "|",
            host.Store.Peek(new DocumentKey(IdentityAggregates.ProfileDescriptor.Collection, caller.PlayerId))?.ToJsonString(),
            host.Store.Peek(new DocumentKey(IdentityAggregates.ProfileDescriptor.Collection, holder.PlayerId))?.ToJsonString(),
            host.Store.Peek(new DocumentKey(IdentityCollections.Identities, KeyOf(pgsId)))?.ToJsonString());

    private static MeterListener Listen(List<string> sink)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == IdentityMetrics.MeterName && instrument.Name == "identity_link_take_over_total")
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                lock (sink)
                {
                    sink.Add((string)tag.Value!);
                }
            }
        });
        listener.Start();
        return listener;
    }

    private sealed class RefuseAll : ILinkTakeOverRule
    {
        public ErrorCode? Check(LinkTakeOverFacts facts) => GameCode;
    }
}
