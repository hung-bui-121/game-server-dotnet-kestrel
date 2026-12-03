using Fixture.Game;
using Fixture.Host;
using GameServer.Hosting;
using GameServer.Modules.Gm;
using GameServer.Modules.Identity;
using GameServer.Platform.Web.Requests;

// The host as a game writes it with the framework's hosting helpers (slice 021, FG-009): the flavor is the host environment name,
// appsettings.{Flavor}.json over the shared base; --provision, --export-wire-contract and --check-config are modes of the same binary.
return await GameServerHost.Create(args)
    .AddDevelopmentTools()
    .AddModules(gameServer =>
    {
        gameServer.AddModule<IdentityModule>().AddModule<GmModule>().AddModule<FixtureModule>();
        gameServer.Services.AddSingleton<OutcomeCounts>();
    })
    .ConfigureApp(app =>
    {
        // As a game would: per-request behaviour on the framework's outcome, outside the framework pipeline (FR-084).
        var outcomes = app.Services.GetRequiredService<OutcomeCounts>();
        app.Use(async (HttpContext context, RequestDelegate next) =>
        {
            await next(context);
            outcomes.Add(context.RequestOutcome().ResultCode!);
        });
    })
    .RunAsync();

/// <summary>Entry point type, exposed for WebApplicationFactory.</summary>
public partial class Program;
