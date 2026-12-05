using System.Net;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Shouldly;
using Wire = SampleGame.Protocol.V1;
using WireProfile = GameServer.Modules.Identity.Protocol.V1.ProfileState;
using WireTakeOver = GameServer.Modules.Identity.Protocol.V1.TakeOverLinkResult;

namespace SampleGame.Tests;

/// <summary>
/// Slice 028 T061 (FR-090, SC-002): the sample's identity take-over over HTTP with the test Play Games provider — guest B links G, guest A's
/// link of G is refused with a ticket, the summary shows B's progression and currencies (<see cref="Adapters.SampleLinkConflictSummary"/>),
/// the take-over moves G and the next provider login with G enters A; new accounts start with a <c>HERO_</c> name
/// (<see cref="SampleDefaultDisplayName"/>). Runs on the store of the test run (in-memory or File).
/// </summary>
public sealed class LinkTakeOverSampleTests : IAsyncLifetime
{
    private TestHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await GameHttp.StartGameAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task A_conflict_shows_the_holders_progress_and_the_take_over_moves_the_identity_to_the_caller()
    {
        var pgsId = "g" + Guid.NewGuid().ToString("N")[..16];
        var (holder, _) = await _host.NewPlayerAsync();
        (await holder.CommandAsync(IdentityModule.LinkRoute, new LinkIdentityRequest { Credential = Pgs(pgsId) })).Code.ShouldBe("OK");
        (await holder.CheatAsync("gem", 7)).Code.ShouldBe("OK");
        var battle = Wire.StartBattleResult.Parser.ParseFrom((await holder.StartBattleAsync(1)).Result);
        (await holder.EndBattleAsync(battle.BattleId, won: true)).Code.ShouldBe("OK");
        var progression = await holder.ProgressionAsync();
        var wallet = await holder.WalletAsync();
        var (caller, _) = await _host.NewPlayerAsync();

        var refused = await caller.PostAsync(IdentityModule.LinkRoute, new LinkIdentityRequest { Credential = Pgs(pgsId) });
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var ticket = (await refused.ReadErrorAsync()).Details["conflict_ticket"];
        var query = await (await caller.PostAsync(IdentityModule.LinkConflictRoute, new LinkConflictRequest { ConflictTicket = ticket }))
            .ReadProtobufAsync<QueryResponse>();

        query.Code.ShouldBe("OK");
        var conflict = LinkConflictResult.Parser.ParseFrom(query.Result);
        Wire.SampleLinkSummary.Parser.ParseFrom(conflict.Summary).ShouldBe(new Wire.SampleLinkSummary
        {
            Level = progression.Level,
            Stage = progression.Stage,
            Gold = wallet.Balances.GetValueOrDefault("gold"),
            Gem = 7,
        });

        var takeOver = await caller.CommandAsync(IdentityModule.TakeOverLinkRoute, new TakeOverLinkRequest { ConflictTicket = conflict.ConflictTicket });

        takeOver.Code.ShouldBe("OK");
        WireTakeOver.Parser.ParseFrom(takeOver.Result).AlreadyLinked.ShouldBeFalse();
        var login = await _host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = Pgs(pgsId) });
        (await login.ReadProtobufAsync<LoginResponse>()).PlayerId.ShouldBe(caller.PlayerId);
    }

    [Fact]
    public async Task A_new_account_starts_with_its_hero_name()
    {
        var (player, _) = await _host.NewPlayerAsync();

        var profile = WireProfile.Parser.ParseFrom((await player.SnapshotAsync()).Sections.Single(s => s.Id == IdentityAggregates.Profile).Payload);

        profile.DisplayName.ShouldBe(new SampleDefaultDisplayName().For(player.PlayerId));
        profile.DisplayName.ShouldMatch("^HERO_[0-9]{6}$");
    }

    private static ProviderCredential Pgs(string id) => new() { PlayGames = new GameServer.Modules.Identity.Protocol.V1.PlayGamesCredential { ServerAuthCode = FakeIdentityAdapter.Prefix + id } };
}
