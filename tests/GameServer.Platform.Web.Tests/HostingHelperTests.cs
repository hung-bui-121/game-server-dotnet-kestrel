using GameServer.Hosting;
using GameServer.Modules.Economy;
using GameServer.Modules.Identity;
using GameServer.Platform.Couchbase;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Web.Hosting;
using GameServer.Platform.Web.Routing;
using GameServer.Routing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 021 US3 (FG-009, FR-020..FR-023): the optional hosting helpers. <c>AddGameServerStore</c> follows <c>GameServer:Store</c>;
/// <c>AddDevelopmentTools</c> is fail-closed (test authentication on development tools only, Dev modules on the Dev profile only);
/// <c>GameServerHost</c> composes in the sample host's order, runs the hooks and maps startup errors and modes to exit codes.
/// </summary>
public sealed class HostingHelperTests
{
    private static string SampleConfigPath => Path.Combine(AppContext.BaseDirectory, "config");

    private static GameServerBuilder Builder(string deploymentEnvironment, string environmentId, bool allowCheatModule = false, string store = "InMemory")
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["GameServer:GameId"] = "test",
            ["GameServer:EnvironmentId"] = environmentId,
            ["GameServer:DeploymentEnvironment"] = deploymentEnvironment,
            ["GameServer:Store"] = store,
            ["GameServer:Staging:AllowCheatModule"] = allowCheatModule ? "true" : "false",
            ["FileStore:Folder"] = Path.Combine(Path.GetTempPath(), "gs-hosting-" + Guid.NewGuid().ToString("N")),
        });
        return builder.AddGameServer();
    }

    private static bool HasTestAuthentication(GameServerBuilder gameServer) => gameServer.Services.Any(d => d.ServiceType == typeof(TestAuthenticationMarker));

    [Theory]
    [InlineData("InMemory", typeof(InMemoryDocumentStore))]
    [InlineData("File", typeof(FileDocumentStore))]
    [InlineData("Couchbase", typeof(CouchbaseDocumentStore))]
    public void The_store_follows_the_store_setting(string store, Type expected)
    {
        var gameServer = Builder("Development", "local", store: store).AddGameServerStore();

        gameServer.Services.ShouldContain(d => d.ServiceType == expected);
        gameServer.Services.Count(d => d.ServiceType == typeof(Persistence.ITransactionalDocumentStore)).ShouldBe(1);
    }

    [Fact]
    public void A_couchbase_setting_of_the_wrong_type_is_a_startup_error()
    {
        var gameServer = Builder("Development", "dev", store: "Couchbase");
        gameServer.Host.Configuration["Couchbase:KvTimeoutMs"] = "abc";

        Should.Throw<GameServerStartupException>(() => gameServer.AddGameServerStore()).Message.ShouldContain("Couchbase:KvTimeoutMs");
    }

    [Theory]
    [InlineData("Development", "local", false, true, true)]
    [InlineData("Test", "test", false, true, true)]
    [InlineData("Staging", "beta", false, false, false)]
    [InlineData("Staging", "beta", true, false, true)]
    [InlineData("Production", "live", true, false, false)]
    [InlineData("Production", "live", false, false, false)]
    public void Development_tools_are_fail_closed(string environment, string environmentId, bool allowCheatModule, bool testAuthentication, bool devModules)
    {
        var called = false;

        var gameServer = Builder(environment, environmentId, allowCheatModule).AddDevelopmentTools(dev =>
        {
            called = true;
            dev.AddModule<CheatModule>();
        });

        HasTestAuthentication(gameServer).ShouldBe(testAuthentication);
        called.ShouldBe(devModules);
        gameServer.Registry.Modules.Any(m => m.Module is CheatModule).ShouldBe(devModules);
    }

    [Fact]
    public async Task The_host_composes_in_the_sample_host_order_and_runs_the_hooks()
    {
        var order = new List<string>();
        var host = GameServerHost.Create(CheckConfigArgs())
            .AddDevelopmentTools(dev =>
            {
                order.Add("dev modules");
                dev.Registry.Modules.ShouldContain(m => m.Module is EconomyModule, "the game's modules come first");
                dev.AddModule<CheatModule>();
            })
            .AddModules(gameServer =>
            {
                order.Add("modules");
                HasTestAuthentication(gameServer).ShouldBeTrue("test authentication is registered before the modules");
                gameServer.Services.ShouldContain(d => d.ServiceType == typeof(InMemoryDocumentStore), "the store is registered before the modules");
                gameServer.AddModule<IdentityModule>().AddModule<EconomyModule>();
                gameServer.DeclareRoutes(SampleRoutes.Ping);
            })
            .ConfigureApp(app =>
            {
                order.Add("app");
                app.Use((HttpContext context, RequestDelegate next) => next(context));
            })
            .MapEndpoints(routes =>
            {
                order.Add("endpoints");
                routes.MapDeclared(SampleRoutes.Ping, () => "pong").AsPublicEndpoint(protobuf: false);
            });
        var error = new StringWriter();

        var code = await host.RunAsync(error);

        code.ShouldBe(HostExitCodes.Ok, error.ToString());
        order.ShouldBe(["modules", "dev modules", "app", "endpoints"]);
    }

    /// <summary>Review m5: every hook can read the host mode, so a hook touches the store only when serving or provisioning.</summary>
    [Fact]
    public async Task The_hooks_receive_the_host_mode()
    {
        var modes = new List<(string Hook, HostMode Mode)>();

        var code = await GameServerHost.Create(CheckConfigArgs())
            .AddModules((gameServer, mode) =>
            {
                modes.Add(("modules", mode));
                gameServer.AddModule<IdentityModule>();
            })
            .ConfigureApp((_, mode) => modes.Add(("app", mode)))
            .MapEndpoints((_, mode) => modes.Add(("endpoints", mode)))
            .RunAsync(new StringWriter());

        code.ShouldBe(HostExitCodes.Ok);
        modes.ShouldBe([("modules", HostMode.CheckConfig), ("app", HostMode.CheckConfig), ("endpoints", HostMode.CheckConfig)]);
    }

    [Theory]
    [InlineData("--provision=yes", "[provision] '--provision=…' is not the provisioning switch.")]
    [InlineData("/check-config", "[check-config] '/check-config' is not the config check switch.")]
    public async Task A_misspelled_switch_exits_1_with_the_report_and_composes_nothing(string spelled, string expected)
    {
        var composed = false;
        var error = new StringWriter();

        var code = await GameServerHost.Create([spelled]).AddModules(_ => composed = true).RunAsync(error);

        code.ShouldBe(HostExitCodes.InvalidConfiguration);
        error.ToString().ShouldStartWith("Game server startup validation failed:");
        error.ToString().ShouldContain(expected);
        composed.ShouldBeFalse();
    }

    [Fact]
    public async Task A_startup_exception_of_the_composition_exits_1_with_its_report()
    {
        var error = new StringWriter();

        var code = await GameServerHost.Create(CheckConfigArgs())
            .AddModules(_ => throw new GameServerStartupException("[test] composition refused"))
            .RunAsync(error);

        code.ShouldBe(HostExitCodes.InvalidConfiguration);
        error.ToString().ShouldContain(" - [test] composition refused");
    }

    [Fact]
    public async Task Without_development_tools_the_host_has_no_test_authentication()
    {
        var seen = (bool?)null;

        var code = await GameServerHost.Create(CheckConfigArgs())
            .AddModules(gameServer =>
            {
                seen = HasTestAuthentication(gameServer);
                gameServer.AddModule<IdentityModule>();
            })
            .RunAsync(new StringWriter());

        code.ShouldBe(HostExitCodes.Ok);
        seen.ShouldBe(false);
    }

    /// <summary>A Development host on the in-memory store with the sample config, run in check-config mode (no port, no store).</summary>
    private static string[] CheckConfigArgs() =>
    [
        "--check-config",
        "--environment", "Development",
        "--contentRoot", AppContext.BaseDirectory,
        "--GameServer:GameId=test",
        "--GameServer:EnvironmentId=local",
        "--GameServer:DeploymentEnvironment=Development",
        "--GameServer:Store=InMemory",
        "--GameServer:ConfigPath=" + SampleConfigPath,
        "--Observability:Logging:Console:Enabled=false",
        "--Observability:Logging:Directory=" + Path.Combine(Path.GetTempPath(), "gs-hosting-logs"),
        "--GameServer:Analytics:Enabled=false",
    ];

    private static class SampleRoutes
    {
        public static RouteDeclaration Ping { get; } =
            RouteDeclaration.Get("host.ping", "/v1/host/ping", GameServer.Actors.SecurityProfile.Public, RouteSurface.PlayerApi);
    }
}
