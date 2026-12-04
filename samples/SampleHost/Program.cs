using GameServer.Hosting;
using GameServer.Modules.Economy;
using GameServer.Modules.Gm;
using GameServer.Modules.Iap;
using GameServer.Modules.Identity;
using Sample.Counter.Adapters;
using SampleGame;
using SampleGame.Adapters;

// The flavor is the host environment name (Local, Dev, Beta, Uat, Live): appsettings.{Flavor}.json over the shared base. Store,
// observability, modes (--provision, --export-wire-contract, --check-config) and exit codes: GameServerHost (slice 021, FG-009).
return await GameServerHost.Create(args)
    .AddDevelopmentTools(dev => dev.AddModule<CheatModule>())
    .AddModules(gameServer => gameServer
        .AddModule<IdentityModule>()
        .AddModule<EconomyModule>()
        // iap.json products, plus the stage packs of stage_packs.json sold by game code (slice 024 FR-060).
        .AddModule(new IapModule(o => o.UseSelfGrantingResolver<StagePackResolver>(
            mayTouch: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
            mayRead: [SampleGameAggregates.Progression])))
        .AddModule<SampleGameModule>()
        .AddModule<CounterModule>()
        .AddModule<GmModule>())
    .RunAsync();

/// <summary>Entry point type, exposed for WebApplicationFactory.</summary>
public partial class Program;
