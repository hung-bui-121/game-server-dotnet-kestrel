using GameServer.Platform;
using GameServer.Platform.Observability;
using GameServer.Platform.Observability.Analytics;
using GameServer.Platform.Web.Hosting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;

namespace GameServer.Hosting;

/// <summary>
/// The whole <c>Program.cs</c> of a game host (slice 021 FR-020..FR-023, FG-009), optional: a host may still compose explicitly.
/// <see cref="RunAsync()"/> runs, in this order and inside one startup-error boundary: <see cref="GameServerCommandLine.Parse"/>
/// (modes <c>--provision</c>, <c>--export-wire-contract</c>, <c>--check-config</c>), <c>WebApplication.CreateBuilder</c>,
/// <c>AddGameServer</c>, <c>AddObservability</c>, <c>AddAnalyticsFiles</c>, <see cref="GameServerHostingExtensions.AddGameServerStore"/>,
/// test authentication (with <see cref="AddDevelopmentTools"/>, Development/Test only), the modules of <see cref="AddModules"/>, the
/// Dev modules (where the Dev profile is allowed), <c>Build</c>, the <see cref="ConfigureApp"/> and <see cref="MapEndpoints"/> hooks,
/// then <see cref="GameServerRunExtensions.RunGameServerAsync"/>. A <see cref="GameServerStartupException"/> before the run prints
/// the startup report on stderr and returns exit code 1; the run returns the codes of <see cref="HostExitCodes"/>.
/// Every hook runs in every mode and can receive the <see cref="HostMode"/> (review m5): the check-config and export modes promise
/// no store, secret or port, so a hook resolves or calls a store-backed service only when the mode is
/// <see cref="HostMode.Serve"/> or <see cref="HostMode.Provision"/>.
/// </summary>
public sealed class GameServerHost
{
    private readonly string[] _args;
    private readonly List<Action<GameServerBuilder, HostMode>> _modules = [];
    private readonly List<Action<WebApplication, HostMode>> _appHooks = [];
    private readonly List<Action<IEndpointRouteBuilder, HostMode>> _endpointHooks = [];
    private bool _developmentTools;
    private Action<GameServerBuilder>? _devModules;

    private GameServerHost(string[] args) => _args = args;

    /// <summary>A host for the process arguments; nothing runs before <see cref="RunAsync()"/>.</summary>
    public static GameServerHost Create(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        return new GameServerHost(args);
    }

    /// <summary>
    /// Registers the game's modules (and anything else on <see cref="GameServerBuilder.Services"/>, <see cref="GameServerBuilder.Host"/>);
    /// called in order, after the store and before the Dev modules.
    /// </summary>
    public GameServerHost AddModules(Action<GameServerBuilder> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        return AddModules((gameServer, _) => modules(gameServer));
    }

    /// <summary><see cref="AddModules(Action{GameServerBuilder})"/> for a step that depends on the host mode (for example a secret
    /// source that only serving needs).</summary>
    public GameServerHost AddModules(Action<GameServerBuilder, HostMode> modules)
    {
        ArgumentNullException.ThrowIfNull(modules);
        _modules.Add(modules);
        return this;
    }

    /// <summary>
    /// Turns the development tools on, fail-closed (<see cref="GameServerHostingExtensions.AddDevelopmentTools"/>): test authentication
    /// where development tools are allowed (registered before the modules, as in the sample host), and <paramref name="devModules"/>
    /// (cheat modules) after the modules where the Dev profile is allowed. Without this call the host has neither.
    /// </summary>
    public GameServerHost AddDevelopmentTools(Action<GameServerBuilder>? devModules = null)
    {
        _developmentTools = true;
        _devModules += devModules;
        return this;
    }

    /// <summary>
    /// Runs on the built app before the framework pipeline (FR-022): middleware added here is outermost, outside the framework
    /// pipeline (per-request behaviour on <c>context.RequestOutcome()</c>, FR-084).
    /// </summary>
    public GameServerHost ConfigureApp(Action<WebApplication> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        return ConfigureApp((app, _) => configure(app));
    }

    /// <summary><see cref="ConfigureApp(Action{WebApplication})"/> with the host mode: touch the store only in Serve/Provision.</summary>
    public GameServerHost ConfigureApp(Action<WebApplication, HostMode> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        _appHooks.Add(configure);
        return this;
    }

    /// <summary>
    /// Maps the host's own endpoints (FR-022), after <see cref="ConfigureApp"/>; each must be declared with
    /// <see cref="GameServerBuilder.DeclareRoutes"/> in <see cref="AddModules"/> and mapped with <c>MapDeclared</c> (FG-026).
    /// </summary>
    public GameServerHost MapEndpoints(Action<IEndpointRouteBuilder> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        return MapEndpoints((routes, _) => map(routes));
    }

    /// <summary><see cref="MapEndpoints(Action{IEndpointRouteBuilder})"/> with the host mode.</summary>
    public GameServerHost MapEndpoints(Action<IEndpointRouteBuilder, HostMode> map)
    {
        ArgumentNullException.ThrowIfNull(map);
        _endpointHooks.Add(map);
        return this;
    }

    /// <summary>Composes, builds and runs the host; returns the process exit code. Never calls <c>Environment.Exit</c>.</summary>
    public Task<int> RunAsync() => RunAsync(Console.Error);

    internal async Task<int> RunAsync(TextWriter error)
    {
        HostMode mode;
        WebApplication app;
        try
        {
            // Inside the boundary: a misspelled switch (--provision=x, /check-config) is refused with exit 1.
            var commandLine = GameServerCommandLine.Parse(_args);
            mode = commandLine.Mode;
            app = Build(commandLine);
        }
        catch (GameServerStartupException ex)
        {
            // The command line, configuration binding and composition refuse invalid settings before serving traffic (ARC-06).
            await error.WriteLineAsync(ex.Message);
            return HostExitCodes.InvalidConfiguration;
        }

        return await app.RunGameServerAsync(mode);
    }

    private WebApplication Build(GameServerCommandLine commandLine)
    {
        var builder = WebApplication.CreateBuilder(commandLine.HostArgs);
        var gameServer = builder.AddGameServer();
        gameServer.AddObservability();
        gameServer.AddAnalyticsFiles();
        gameServer.AddGameServerStore();
        if (_developmentTools)
        {
            gameServer.AddTestAuthenticationWhereAllowed();
        }

        foreach (var modules in _modules)
        {
            modules(gameServer, commandLine.Mode);
        }

        if (_developmentTools)
        {
            gameServer.AddDevModulesWhereAllowed(_devModules);
        }

        var app = builder.Build();
        foreach (var hook in _appHooks)
        {
            hook(app, commandLine.Mode);
        }

        foreach (var map in _endpointHooks)
        {
            map(app, commandLine.Mode);
        }

        return app;
    }
}
