using System.ComponentModel.DataAnnotations;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Platform.Analytics;
using GameServer.Platform.Outbox;
using GameServer.Platform.Web.Aggregates;
using GameServer.Platform.Web.Commands;
using GameServer.Platform.Web.Endpoints;
using GameServer.Platform.Web.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wire = GameServer.Modules.Economy.Protocol.V1;

namespace GameServer.Modules.Economy;

/// <summary>
/// Framework Economy module (ECO-01..08): <c>wallet</c> and <c>inventory</c> aggregates, Resource Catalog from
/// <c>resources.json</c>, the <c>ledger</c> analytics stream (slice 019: needs active analytics outside Development/Test),
/// external-grant claims. Other modules change resources with <see cref="EconomyOperations"/> inside their own commands.
/// GM API: resource adjustment (GM-03).
/// </summary>
public sealed class EconomyModule : IGameModule, IGmApiModule
{
    public const string AdjustRoute = EconomyRoutes.AdjustTemplate;

    public ModuleDescriptor Describe() => EconomyModuleDefinition.Describe();

    public void MapGmApi(IEndpointRouteBuilder routes)
    {
        routes.MapGmCommand<AdjustResourceBody, AdjustResourceCommand, AdjustResourceResult>(
            EconomyRoutes.Adjust,
            // [Required] on Resource is enforced before toDomain; the check stays as the guard of the command.
            body => string.IsNullOrWhiteSpace(body.Resource)
                ? throw new GameServerException(CoreErrorCodes.BadRequest, "resource is required.")
                : new AdjustResourceCommand(body.Resource, body.Delta, body.Reason!))
            .WithSummary("Adjust a resource balance of the player (GM-03).")
            .WithGmConfirm(GmConfirm.Typed);

        // The values AdjustResourceBody.Resource accepts ([GmOptions]); the command still checks the id against the catalog.
        routes.MapDeclared(EconomyRoutes.ResourceOptions, (HttpContext http) => GmHttp.Json(new GmOptionList(
                http.RequestServices.GetRequiredService<ResourceCatalog>().All
                    .OrderBy(r => r.Id, StringComparer.Ordinal)
                    .Select(r => new GmOption(r.Id, OptionLabel(r)))
                    .ToArray())))
            .Produces<GmOptionList>()
            .WithSummary("List the resources of the catalog a GM may adjust.")
            .AsGmEndpoint(EconomyPermissions.GmAccess);
    }

    /// <summary>
    /// The GM label of a resource (slice 027 FR-045): its display name, plus <c> (hidden)</c>, <c> (retired)</c> or
    /// <c> (hidden, retired)</c>.
    /// </summary>
    internal static string OptionLabel(ResourceDefinition resource) => (resource.ClientVisible, resource.Retired) switch
    {
        (true, false) => resource.DisplayName,
        (false, false) => $"{resource.DisplayName} (hidden)",
        (true, true) => $"{resource.DisplayName} (retired)",
        (false, true) => $"{resource.DisplayName} (hidden, retired)",
    };

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        // ResourceCatalog is a declared catalog (EconomyModuleDefinition): the platform builds and registers it (FG-018).
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IValidateOptions<AnalyticsOptions>, LedgerAnalyticsRequirement>());
        services.AddSingleton<IOutboxConsumer>(sp => new LegacyLedgerOutboxConsumer(
            new AnalyticsOutboxConsumer(
                new Lazy<AnalyticsPipeline>(sp.GetRequiredService<AnalyticsPipeline>),
                sp.GetRequiredService<AnalyticsMetrics>(),
                sp.GetRequiredService<ILogger<AnalyticsOutboxConsumer>>()),
            sp.GetRequiredService<ILogger<LegacyLedgerOutboxConsumer>>()));
        // Resources with ClientVisible = false live in the hidden members (slice 027 FR-014): kept off every section and stripped from
        // other players' state in queries (020); the mapping copies the visible member only. The client state filters drop the hidden
        // resources a clientVisible flip left in the visible member until the next economy write (027 review r1 M2): they run before
        // these mappers (or a game's ReplaceWireMapper override) and on another player's state in a query.
        services.AddClientStateFilter<WalletState>(EconomyAggregates.Wallet, sp =>
        {
            var catalog = sp.GetRequiredService<ResourceCatalog>();
            return wallet => EconomyClientViews.Wallet(wallet, catalog);
        });
        services.AddClientStateFilter<InventoryState>(EconomyAggregates.Inventory, sp =>
        {
            var catalog = sp.GetRequiredService<ResourceCatalog>();
            return inventory => EconomyClientViews.Inventory(inventory, catalog);
        });
        services.AddAggregateWireMapper<WalletState, Wire.WalletState>(
            EconomyAggregates.Wallet,
            state =>
            {
                var wire = new Wire.WalletState();
                wire.Balances.Add(state.Balances.ToDictionary());
                return wire;
            },
            o => o.Hidden(nameof(WalletState.HiddenBalances)));
        services.AddAggregateWireMapper<InventoryState, Wire.InventoryState>(
            EconomyAggregates.Inventory,
            state =>
            {
                var wire = new Wire.InventoryState();
                wire.Items.Add(state.Items.ToDictionary());
                return wire;
            },
            o => o.Hidden(nameof(InventoryState.HiddenItems)));
    }
}

/// <summary>
/// Body of <c>POST /gm/v1/players/{playerId}/resources/adjust</c>. <see cref="Resource"/> is required (null, empty and white space
/// refused) and <see cref="Delta"/> must be present: a missing delta is a 400, never a 0-adjustment (slice 017 review r1 m3).
/// </summary>
public sealed record AdjustResourceBody(
    [property: Required, GmOptions("economy.resource_options")] string? Resource,
    [property: Required] long Delta,
    string? Reason) : IGmCommandBody;

/// <summary>
/// Development cheat module (OPS-09): register only when <c>GameServerOptions.AllowsDevProfile</c> (Development/Test, Staging with
/// <c>GameServer:Staging:AllowCheatModule</c>); elsewhere the startup validator rejects its Dev endpoint and command, the pipeline
/// and the runner refuse them.
/// </summary>
public sealed class CheatModule : IGameModule, IPlayerApiModule
{
    public const string GrantRoute = CheatRoutes.GrantTemplate;

    public ModuleDescriptor Describe() => CheatModuleDefinition.Describe();

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
    }

    public void MapPlayerApi(IEndpointRouteBuilder routes) =>
        routes.MapDevCommand<Wire.CheatGrantRequest, CheatGrantCommand, CheatGrantResult>(
            CheatRoutes.Grant,
            request => string.IsNullOrWhiteSpace(request.Resource)
                ? throw new GameServerException(CoreErrorCodes.BadRequest, "resource is required.")
                : new CheatGrantCommand(request.Resource, request.Quantity),
            result => new Wire.CheatGrantResult { BalanceAfter = result.BalanceAfter });
}
