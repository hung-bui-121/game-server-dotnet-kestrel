using System.Net;
using GameServer.Analytics;
using GameServer.Modules.Economy;
using GameServer.Modules.Economy.Protocol.V1;
using GameServer.Modules.Gm;
using GameServer.Modules.Iap;
using GameServer.Modules.Identity;
using GameServer.Platform;
using GameServer.Platform.Analytics;
using GameServer.Platform.Registry;
using GameServer.Platform.Testing;
using GameServer.Platform.Web.Hosting;
using GameServer.Platform.Web.OpenApi;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Sample.Counter.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 021 US1 (FG-039, SC-001): the sample host in Staging with <c>GameServer:Staging:AllowCheatModule</c> registers the cheat
/// module, warns once, and any player bearer grants; Production with the switch fails startup; every other development tool
/// (test authentication, GM staff seed and local login, GM OpenAPI page, fake IAP verifier, development pepper and master key,
/// InMemory/File stores) stays off in Staging with the switch (FR-004).
/// </summary>
public sealed class StagingCheatSwitchTests
{
    private const string Switch = "GameServer:Staging:AllowCheatModule";
    private const string Warning = "[security] Dev-profile commands are enabled in Staging by GameServer:Staging:AllowCheatModule";

    [Fact]
    public async Task Beta_with_the_switch_lets_a_player_bearer_grant_and_audits_it()
    {
        var analytics = new InMemoryAnalyticsSink();
        await using var factory = Factory("Beta", analytics);
        var client = factory.CreateClient();

        factory.Services.GetRequiredService<ModuleRegistry>().Modules.ShouldContain(m => m.Module is CheatModule);

        var login = await client.LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var player = factory.CreateClient();
        player.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", login.SessionToken);
        var response = await player.PostProtobufAsync(CheatModule.GrantRoute, new CheatGrantRequest { Resource = "gold", Quantity = 7 }, ProtobufHttp.NewRequestId());

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.ReadProtobufAsync<CommandResponse>()).Code.ShouldBe("OK");
        await factory.Services.GetRequiredService<AnalyticsPipeline>().FlushAsync(CancellationToken.None);
        var audit = analytics.OfEvent(DevCommandAnalytics.DevCommand.Name).ShouldHaveSingleItem();
        audit["userID"]!.GetValue<string>().ShouldBe(login.PlayerId);
        audit["environmentId"]!.GetValue<string>().ShouldBe("beta");
        audit["operation"]!.GetValue<string>().ShouldBe(CheatGrantHandler.Operation);
        audit["actorType"]!.GetValue<string>().ShouldBe("player");

        // FR-004: the GM OpenAPI page, the static GM page and the local GM login (staff seed) are not mapped.
        var routes = factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().Select(e => e.RoutePattern.RawText).ToArray();
        routes.ShouldNotContain(GmOpenApi.Route);
        routes.ShouldNotContain(GmModule.UiRoute);
        routes.ShouldNotContain(GmModule.LoginRoute);
        factory.Services.GetRequiredService<GameServerOptions>().AllowsDevelopmentTools.ShouldBeFalse();
    }

    [Fact]
    public async Task Beta_without_the_switch_has_no_cheat_module()
    {
        await using var factory = Factory("Beta", switchOn: false);
        factory.CreateClient().Dispose();

        factory.Services.GetRequiredService<ModuleRegistry>().Modules.ShouldNotContain(m => m.Module is CheatModule);
    }

    /// <summary>FR-002: one startup warning under <c>GameServer.Startup</c> when the switch is on in Staging, none when it is off.</summary>
    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task Staging_logs_the_security_warning_once_only_with_the_switch(bool switchOn, int expected)
    {
        await using var host = await SampleTestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule<EconomyModule>(),
            settings: s =>
            {
                foreach (var (key, value) in StagingSecrets.Create())
                {
                    s[key] = value;
                }

                s["GameServer:DeploymentEnvironment"] = "Staging";
                s["GameServer:EnvironmentId"] = "beta";
                s[Switch] = switchOn ? "true" : "false";
            },
            testAuthentication: false,
            services: StagingInMemoryStore.Replace,
            storeKind: TestStoreKind.InMemory);

        host.LogEntries.Count(e => e.Category == GameServerApplicationExtensions.StartupLogCategory && e.Level == LogLevel.Warning
            && e.Message.StartsWith(Warning, StringComparison.Ordinal)).ShouldBe(expected);
    }

    /// <summary>
    /// Review M1: the <c>dev_command</c> record is the audit of a Staging cheat, so the switch needs active analytics — also in a
    /// host without the economy module (whose ledger requirement would otherwise be the only one): disabled analytics or no sink
    /// fails startup with one <c>[deployment]</c> line naming the switch.
    /// </summary>
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Staging_with_the_switch_and_inactive_analytics_fails_startup(bool analyticsEnabled, bool withSink)
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                modules: b => b.AddModule<IdentityModule>(),
                settings: s =>
                {
                    foreach (var (key, value) in StagingSecrets.Create())
                    {
                        s[key] = value;
                    }

                    s["GameServer:DeploymentEnvironment"] = "Staging";
                    s["GameServer:EnvironmentId"] = "beta";
                    s["GameServer:Analytics:Enabled"] = analyticsEnabled ? "true" : "false";
                    s[Switch] = "true";
                },
                testAuthentication: false,
                services: services =>
                {
                    StagingInMemoryStore.Replace(services);
                    if (!withSink)
                    {
                        services.RemoveAll<IAnalyticsSink>();
                    }
                },
                storeKind: TestStoreKind.InMemory);
        });

        ex.Violations.ShouldContain(
            $"[deployment] {Switch} is true in deployment environment 'Staging' (environment id 'beta') but analytics is not active " +
            "(GameServer:Analytics:Enabled is false or no analytics sink is registered), so Dev commands would run without their dev_command " +
            "audit record (FG-039). Fix: call AddAnalyticsFiles() on the game server builder (or register an IAnalyticsSink) and keep " +
            $"GameServer:Analytics:Enabled=true, or turn {Switch} off.");
    }

    [Fact]
    public async Task Live_with_the_switch_fails_startup_with_one_line()
    {
        await using var factory = Factory("Live");

        var ex = Should.Throw<GameServerStartupException>(() => factory.CreateClient());

        ex.Violations.Where(v => v.Contains(Switch, StringComparison.Ordinal)).ShouldHaveSingleItem().ShouldStartWith(
            $"[deployment] {Switch} is true in deployment environment 'Production' (environment id 'live').");
        ex.Violations.ShouldNotContain(v => v.Contains("profile Dev", StringComparison.Ordinal));
    }

    /// <summary>FR-004: with the switch on in Staging every development tool is still refused, each with its own startup line.</summary>
    [Fact]
    public async Task Staging_with_the_switch_still_refuses_every_development_tool()
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                modules: b => b.AddModule<IdentityModule>().AddModule<EconomyModule>().AddModule<IapModule>().AddModule<CounterModule>()
                    .AddModule<GmModule>().AddModule<CheatModule>(),
                settings: s =>
                {
                    s["GameServer:DeploymentEnvironment"] = "Staging";
                    s["GameServer:EnvironmentId"] = "beta";
                    s[Switch] = "true";
                    s["Gm:Bootstrap:Staff:0:StaffId"] = "admin";
                    s["Gm:Bootstrap:Staff:0:Password"] = "dev-password-for-the-test";
                    s["Gm:Bootstrap:Staff:0:Roles:0"] = "Administrator";
                    s["Iap:UseFakeVerifier"] = "true";
                },
                testAuthentication: true,
                storeKind: TestStoreKind.InMemory);
        });

        var report = ex.Message;
        report.ShouldContain("test authentication is enabled in 'Staging'");
        report.ShouldContain("the InMemory store is configured in 'Staging'");
        report.ShouldContain("Gm:Bootstrap:Staff is set in 'Staging'");
        report.ShouldContain("Iap:UseFakeVerifier is true in 'Staging'");
        report.ShouldContain("Identity:GuestPepper is not set");
        report.ShouldContain("DataProtection:MasterKey is not set in 'Staging'");

        // The Dev profile itself is allowed: neither the cheat endpoint nor the cheat command is reported.
        ex.Violations.ShouldNotContain(v => v.Contains("profile Dev", StringComparison.Ordinal));
        ex.Violations.ShouldNotContain(v => v.Contains(Switch, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Staging_with_the_switch_still_refuses_the_file_store()
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                settings: s =>
                {
                    s["GameServer:DeploymentEnvironment"] = "Staging";
                    s["GameServer:EnvironmentId"] = "beta";
                    s["GameServer:Store"] = "File";
                    s[Switch] = "true";
                },
                storeKind: TestStoreKind.File);
        });

        ex.Message.ShouldContain("the File store is configured in 'Staging'");
    }

    /// <summary>The sample host's own entry point in a Staging or Production flavor on <see cref="StagingInMemoryStore"/> with generated secrets.</summary>
    private static LocalFlavorFactory<Program> Factory(string flavor, InMemoryAnalyticsSink? analytics = null, bool switchOn = true)
    {
        var options = new LocalFlavorOptions { Environment = flavor };
        options.Settings["GameServer:Store"] = "InMemory";
        options.Settings["Observability:Logging:Console:Enabled"] = "false";
        options.Settings[Switch] = switchOn ? "true" : "false";
        foreach (var (key, value) in StagingSecrets.Create())
        {
            options.Settings[key] = value;
        }

        options.Services = services =>
        {
            StagingInMemoryStore.Replace(services);
            if (analytics is not null)
            {
                services.AddSingleton<IAnalyticsSink>(analytics);
            }
        };
        return new LocalFlavorFactory<Program>(options);
    }
}
