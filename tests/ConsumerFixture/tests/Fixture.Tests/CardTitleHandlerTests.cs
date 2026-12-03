using Fixture.Game;
using GameServer.Modules.Identity;
using GameServer.Queries;
using GameServer.TestKit;
using Shouldly;

namespace Fixture.Tests;

/// <summary>A game query handler unit test on the kit's query-context double: no host, store or DI (slice 020).</summary>
public sealed class CardTitleHandlerTests
{
    private static QueryContextDouble Context() =>
        QueryContextDouble.Create(CardTitleHandler.Operation, new IdentityModule(), new FixtureModule()).AsPlayer("p_1");

    [Fact]
    public async Task Another_players_card_title_is_answered()
    {
        var context = Context().Seed("p_2", FixtureModuleDefinition.CardAggregate, new CardState { Title = "Knight" });

        var report = await QueryCheck.RunAsync(new CardTitleHandler(), context, new CardTitleQuery("p_2"));

        report.IsOk.ShouldBeTrue();
        report.Outcome!.Value.Result.ShouldBe(new CardTitleResult("Knight"));
        report.Reads.ShouldBe([new RecordedRead("p_2", FixtureModuleDefinition.CardAggregate)]);
    }

    [Fact]
    public async Task An_unknown_or_deleted_player_is_the_games_code()
    {
        var context = Context().WithStatus("p_gone", PlayerStatus.Unavailable);

        var unknown = await QueryCheck.RunAsync(new CardTitleHandler(), context, new CardTitleQuery("p_nobody"));
        var deleted = await QueryCheck.RunAsync(new CardTitleHandler(), context, new CardTitleQuery("p_gone"));

        unknown.Code.ShouldBe(FixtureErrors.PlayerUnavailable.Name);
        deleted.Code.ShouldBe(FixtureErrors.PlayerUnavailable.Name);
        deleted.Violations.ShouldBeEmpty();
    }
}
