using System.Net;
using GameServer.Modules.Economy;
using GameServer.Platform;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>US4/US5 of 003: GetConfig (CFG-02, CFG-03, ACC-35) and Development cheats (OPS-09, ACC-32).</summary>
public sealed class ConfigAndCheatTests
{
    private const string ConfigRoute = "/api/v1/config/get";

    [Fact]
    public async Task GetConfig_returns_only_client_visible_files_and_not_modified_for_current_version()
    {
        await using var host = await GameHttp.StartGameAsync();
        var (player, _) = await host.NewPlayerAsync();

        var full = await (await player.Client.PostProtobufAsync(ConfigRoute, new GetConfigRequest())).ReadProtobufAsync<GetConfigResponse>();

        full.NotModified.ShouldBeFalse();
        full.ConfigVersion.ShouldStartWith("test-1+");
        full.Files.Select(f => f.Name).ShouldBe(["battle.json", "counter.json", "resources.json", "shop.json"]);
        full.Files.Single(f => f.Name == "shop.json").Content.ToStringUtf8().ShouldContain("potion_pack");

        var cached = await (await player.Client.PostProtobufAsync(ConfigRoute, new GetConfigRequest { ConfigVersion = full.ConfigVersion }))
            .ReadProtobufAsync<GetConfigResponse>();
        cached.NotModified.ShouldBeTrue();
        cached.Files.ShouldBeEmpty();
    }

    [Fact]
    public async Task GetConfig_requires_a_player_and_enforces_the_bundle_limit()
    {
        await using var host = await GameHttp.StartGameAsync();
        var (player, _) = await host.NewPlayerAsync();

        // A bundle over the limit stops the start (slice 015 BC-7); the request-time 413 stays for a limit lowered after the start.
        host.Services.GetRequiredService<GameServerOptions>().Limits.ConfigBundleBytes = 200;

        (await host.Client().PostProtobufAsync(ConfigRoute, new GetConfigRequest())).StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        var tooLarge = await player.Client.PostProtobufAsync(ConfigRoute, new GetConfigRequest());
        tooLarge.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        (await tooLarge.ReadErrorAsync()).Code.ShouldBe("PAYLOAD_TOO_LARGE");
    }

    [Fact]
    public async Task Receipts_record_the_config_version_of_the_instance()
    {
        await using var host = await GameHttp.StartGameAsync();
        var (player, _) = await host.NewPlayerAsync();
        var response = await player.CheatAsync("gold", 10);

        var receipt = host.Store.Peek(GameServer.Platform.Commands.ReceiptDocument.KeyFor(response.ReceiptId))!;

        receipt["configVersion"]!.GetValue<string>().ShouldBe(response.ConfigVersion);
    }

    [Fact]
    public async Task Cheat_grant_is_ledgered_as_cheat()
    {
        await using var host = await GameHttp.StartGameAsync();
        var (player, _) = await host.NewPlayerAsync();

        var response = await player.CheatAsync("gold", 100);

        response.Code.ShouldBe("OK");
        (await player.WalletAsync()).Balances["gold"].ShouldBe(100);
        host.Ledger(player.PlayerId).ShouldHaveSingleItem()["sourceType"]!.GetValue<string>().ShouldBe(CheatGrantHandler.SourceType);
    }

    [Theory]
    [InlineData("Staging")]
    [InlineData("Production")]
    public async Task Cheat_module_outside_development_fails_startup(string environment)
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                modules: b =>
                {
                    GameHttp.FullGame(b);
                    b.AddModule<CheatModule>();
                },
                settings: s =>
                {
                    s["GameServer:DeploymentEnvironment"] = environment;
                    s["Identity:GuestPepper"] = "prod-pepper";
                },
                testAuthentication: false);
        });

        ex.Violations.ShouldContain(
            $"[endpoint POST /api/v1/cheat/grant] uses profile Dev in deployment environment '{environment}' (environment id 'test'). " +
            "Fix: register Dev (cheat) modules only when the Dev profile is allowed " +
            "(GameServerOptions.AllowsDevProfile: Development/Test, flavors local and dev; Staging with " +
            "GameServer:Staging:AllowCheatModule=true) (OPS-09, SEC-08).");
        ex.Violations.ShouldContain(
            $"[module economy.cheat] command 'cheat.grant' has profile Dev in deployment environment '{environment}' (environment id 'test'). " +
            "Fix: register Dev (cheat) modules only when the Dev profile is allowed " +
            "(GameServerOptions.AllowsDevProfile: Development/Test, flavors local and dev; Staging with " +
            "GameServer:Staging:AllowCheatModule=true) (OPS-09).");
    }

    [Theory]
    [InlineData("Staging")]
    [InlineData("Production")]
    public async Task Full_game_composition_leaves_the_cheat_module_out_outside_development(string environment)
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                modules: GameHttp.FullGame,
                settings: s =>
                {
                    s["GameServer:DeploymentEnvironment"] = environment;
                    s["Identity:GuestPepper"] = "prod-pepper";
                },
                testAuthentication: false);
        });

        ex.Violations.ShouldNotContain(v => v.Contains("profile Dev", StringComparison.Ordinal));
    }
}
