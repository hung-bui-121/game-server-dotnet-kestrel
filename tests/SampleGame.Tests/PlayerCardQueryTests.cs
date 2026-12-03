using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using SampleGame.Adapters;
using Shouldly;
using Wire = SampleGame.Protocol.V1;

namespace SampleGame.Tests;

/// <summary>
/// Slice 020 T030 (FG-048, US1): <c>sample.player_card</c> over HTTP — another player's display name and progression, the game's code for
/// an unknown or deleted player (never an account code), no receipt and no change to either player's sections.
/// </summary>
public sealed class PlayerCardQueryTests : IAsyncLifetime
{
    private TestHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await GameHttp.StartGameAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Another_players_card_is_answered_without_changing_any_section()
    {
        var (caller, _) = await _host.NewPlayerAsync();
        var (target, _) = await _host.NewPlayerAsync();
        (await target.CommandAsync(IdentityModule.DisplayNameRoute, new SetDisplayNameRequest { DisplayName = "Ann" })).Code.ShouldBe("OK");
        var progression = await target.ProgressionAsync();
        var targetRevs = await RevsAsync(target);
        var callerRevs = await RevsAsync(caller);

        var first = await CardAsync(caller, target.PlayerId);
        var second = await CardAsync(caller, target.PlayerId);

        first.Code.ShouldBe("OK");
        Wire.PlayerCardResult.Parser.ParseFrom(first.Result).ShouldBe(new Wire.PlayerCardResult
        {
            PlayerId = target.PlayerId,
            DisplayName = "Ann",
            Level = progression.Level,
            Stage = progression.Stage,
        });
        second.ShouldBe(first, "a query has no receipt to replay: the same read answers the same card");
        first.ServerTimeUtcMs.ShouldBe(_host.Clock.UtcNow.ToUnixTimeMilliseconds());
        (await RevsAsync(target)).ShouldBe(targetRevs);
        (await RevsAsync(caller)).ShouldBe(callerRevs);
    }

    [Fact]
    public async Task A_player_may_read_its_own_card()
    {
        var (caller, _) = await _host.NewPlayerAsync();

        var response = await CardAsync(caller, caller.PlayerId);

        response.Code.ShouldBe("OK");
        Wire.PlayerCardResult.Parser.ParseFrom(response.Result).PlayerId.ShouldBe(caller.PlayerId);
    }

    [Theory]
    [InlineData("p_nobody_here")]
    [InlineData("not a player id!")]
    public async Task An_unknown_or_malformed_player_is_the_games_code(string playerId)
    {
        var (caller, _) = await _host.NewPlayerAsync();

        var response = await CardAsync(caller, playerId);

        response.Code.ShouldBe(SampleGameErrors.PlayerUnavailable.Name);
        response.Result.IsEmpty.ShouldBeTrue();
    }

    [Fact]
    public async Task A_player_who_asked_for_deletion_is_unavailable_and_the_caller_keeps_its_session()
    {
        var (caller, _) = await _host.NewPlayerAsync();
        var (target, _) = await _host.NewPlayerAsync();
        (await target.CommandAsync(IdentityModule.DeleteAccountRoute, new RequestAccountDeletionRequest())).Code.ShouldBe("OK");

        var response = await CardAsync(caller, target.PlayerId);

        response.Code.ShouldBe(SampleGameErrors.PlayerUnavailable.Name, "never ACCOUNT_DELETED about a target: the SDK would end the caller's session (FR-024)");
        (await caller.SnapshotAsync()).Sections.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task An_empty_player_id_is_a_bad_request()
    {
        var (caller, _) = await _host.NewPlayerAsync();

        var response = await caller.PostAsync(SampleGameModule.PlayerCardRoute, new Wire.PlayerCardRequest());

        ((int)response.StatusCode).ShouldBe(400);
        (await response.ReadErrorAsync()).Code.ShouldBe("BAD_REQUEST");
    }

    internal static async Task<QueryResponse> CardAsync(GamePlayer caller, string playerId)
    {
        var response = await caller.PostAsync(SampleGameModule.PlayerCardRoute, new Wire.PlayerCardRequest { PlayerId = playerId });
        response.IsSuccessStatusCode.ShouldBeTrue();
        return await response.ReadProtobufAsync<QueryResponse>();
    }

    private static async Task<Dictionary<string, long>> RevsAsync(GamePlayer player) =>
        (await player.SnapshotAsync()).Sections.ToDictionary(s => s.Id, s => s.Rev);
}
