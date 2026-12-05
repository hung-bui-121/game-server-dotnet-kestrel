using System.ComponentModel.DataAnnotations;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Platform.Web.Aggregates;
using GameServer.Platform.Web.Commands;
using GameServer.Platform.Web.Queries;
using GameServer.Platform.Web.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Wire = SampleGame.Protocol.V1;

namespace SampleGame.Adapters;

/// <summary>
/// Game module of the sample (SMP-02, SMP-03, SMP-05): progression and battle aggregates, battle and shop commands.
/// Login (SMP-01) comes from the Identity module and IAPurchase (SMP-04) from the IAP module.
/// </summary>
public sealed class SampleGameModule : IGameModule, IPlayerApiModule, IGmApiModule
{
    public const string GmProgressionRoute = SampleGameRoutes.GmProgressionTemplate;

    public const string StartRoute = SampleGameRoutes.StartTemplate;
    public const string EndRoute = SampleGameRoutes.EndTemplate;
    public const string BuyRoute = SampleGameRoutes.BuyTemplate;
    public const string PlayerCardRoute = SampleGameRoutes.PlayerCardTemplate;

    public ModuleDescriptor Describe() => SampleGameModuleDefinition.Describe();

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        // BattleCatalog and ShopCatalog are declared catalogs (SampleGameModuleDefinition): the platform builds them (FG-018).
        services.TryAddSingleton<IBattleStartPolicy, ReplaceActiveBattlePolicy>();
        services.TryAddSingleton<IBattleResultPolicy, EligibilityOnlyResultPolicy>();

        // Identity hooks (slice 028): the starting name of new accounts and the holder summary of a link conflict.
        services.AddSingleton<IDefaultDisplayName, SampleDefaultDisplayName>();
        services.AddSingleton<ILinkConflictSummaryProvider, SampleLinkConflictSummary>();

        services.AddAggregateWireMapper<ProgressionState, Wire.ProgressionState>(
            SampleGameAggregates.Progression,
            s => new Wire.ProgressionState { Level = s.Level, Xp = s.Xp, Stage = s.Stage });
        // The rewards captured at battle start (PLY-05) and their config version stay on the server until the battle ends (FG-027).
        services.AddAggregateWireMapper<BattleState, Wire.BattleState>(
            SampleGameAggregates.Battle,
            ToWire,
            o => o.Hidden("ActiveBattle.ConfigVersion", "ActiveBattle.Xp", "ActiveBattle.Rewards", "ActiveBattle.Drops"));
    }

    public void MapGmApi(IEndpointRouteBuilder routes) =>
        routes.MapGmCommand<SetProgressionBody, SetProgressionCommand, SetProgressionResult>(
            SampleGameRoutes.ProgressionSet,
            body =>
            {
                // The ranges are annotations of the body (checked before toDomain, shown in the GM document); a cross-field
                // rule stays here: it is answered 400 without errors and the document cannot show it.
                if (body is { Level: null, Xp: null, Stage: null })
                {
                    throw new GameServerException(CoreErrorCodes.BadRequest, "Set at least one of level, xp, stage.");
                }

                return new SetProgressionCommand(body.Level, body.Xp, body.Stage, body.Reason!);
            })
            .WithSummary("Set the level, xp or stage of the player (sample GM command).");

    public void MapPlayerApi(IEndpointRouteBuilder routes)
    {
        routes.MapPlayerCommand<Wire.StartBattleRequest, StartBattleCommand, StartBattleResult>(
            SampleGameRoutes.BattleStart,
            request => new StartBattleCommand(request.Stage),
            result => new Wire.StartBattleResult
            {
                BattleId = result.BattleId,
                Seed = result.Seed,
                ExpiresAtUtcMs = result.ExpiresAtUtc.ToUnixTimeMilliseconds(),
            });

        routes.MapPlayerCommand<Wire.EndBattleRequest, EndBattleCommand, EndBattleResult>(
            SampleGameRoutes.BattleEnd,
            request => string.IsNullOrEmpty(request.BattleId) || request.BattleId.Length > 64
                ? throw new GameServerException(CoreErrorCodes.BadRequest, "battle_id is required (≤ 64 chars).")
                : new EndBattleCommand(request.BattleId, request.Won),
            result =>
            {
                var wire = new Wire.EndBattleResult { XpGained = result.XpGained, StageUnlocked = result.StageUnlocked };
                wire.Rewards.AddRange(result.Rewards.Select(r => new Wire.RewardLine { Resource = r.Resource, Quantity = r.Quantity }));
                return wire;
            });

        routes.MapPlayerCommand<Wire.BuyItemRequest, BuyItemCommand, BuyItemResult>(
            SampleGameRoutes.ShopBuy,
            request => string.IsNullOrEmpty(request.ShopItemId) || request.ShopItemId.Length > 64
                ? throw new GameServerException(CoreErrorCodes.BadRequest, "shop_item_id is required (≤ 64 chars).")
                : new BuyItemCommand(request.ShopItemId, request.Quantity),
            result => new Wire.BuyItemResult { PricePaid = result.PricePaid, Granted = result.Granted });

        // Slice 020: a read-only query; no X-Request-Id, no receipt, nothing written.
        routes.MapPlayerQuery<Wire.PlayerCardRequest, PlayerCardQuery, PlayerCardResult>(
            SampleGameRoutes.PlayerCard,
            request => string.IsNullOrEmpty(request.PlayerId)
                ? throw new GameServerException(CoreErrorCodes.BadRequest, "player_id is required.")
                : new PlayerCardQuery(request.PlayerId),
            result => new Wire.PlayerCardResult
            {
                PlayerId = result.PlayerId,
                DisplayName = result.DisplayName,
                Level = result.Level,
                Stage = result.Stage,
            });
    }

    private static Wire.BattleState ToWire(BattleState state)
    {
        var wire = new Wire.BattleState
        {
            Stats = new Wire.BattleStats
            {
                Started = state.Stats.Started,
                Won = state.Stats.Won,
                Lost = state.Stats.Lost,
                Abandoned = state.Stats.Abandoned,
                Expired = state.Stats.Expired,
            },
        };
        if (state.ActiveBattle is { } active)
        {
            wire.ActiveBattle = new Wire.ActiveBattle
            {
                BattleId = active.BattleId,
                Stage = active.Stage,
                StartedAtUtcMs = active.StartedAtUtc.ToUnixTimeMilliseconds(),
                ExpiresAtUtcMs = active.ExpiresAtUtc.ToUnixTimeMilliseconds(),
                Seed = active.Seed,
            };
        }

        return wire;
    }
}

/// <summary>
/// Body of <c>POST /gm/v1/players/{playerId}/progression</c>; null fields are unchanged. The reference example of GM body rules
/// (slice 017): each range is declared once, enforced by the server before toDomain and shown in the GM document.
/// </summary>
public sealed record SetProgressionBody(
    [property: Range(1, int.MaxValue)] int? Level,
    [property: Range(0, long.MaxValue)] long? Xp,
    [property: Range(1, int.MaxValue)] int? Stage,
    string? Reason) : IGmCommandBody;
