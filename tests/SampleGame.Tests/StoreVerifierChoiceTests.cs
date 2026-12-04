using System.Net;
using GameServer.Commands;
using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform;
using GameServer.Platform.Web.Commands;
using GameServer.Platform.Web.Routing;
using GameServer.Routing;
using GameServer.Tests.Shared;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using IapWire = GameServer.Modules.Iap.Protocol.V1;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 phase 2 (US3, FG-044, FR-020..FR-025): the module's verifier choice is public (<see cref="IStoreReceiptVerifiers"/>, one
/// rule <see cref="IapOptions.UsesFakeVerifier(GameServerOptions)"/>), Staging never gets the fake verifiers even with the cheat switch, and a game route
/// that verifies with <see cref="IapVerification.VerifyAsync"/> answers exactly like the purchase route.
/// </summary>
public sealed class StoreVerifierChoiceTests
{
    private const string CheatSwitch = "GameServer:Staging:AllowCheatModule";

    [Fact]
    public async Task A_development_host_resolves_the_fake_verifiers()
    {
        await using var host = await GameHttp.StartGameAsync();

        var verifiers = host.Services.GetRequiredService<IStoreReceiptVerifiers>();

        verifiers.UsesFakeVerifiers.ShouldBeTrue();
        verifiers.Stores.ShouldBe(["apple", "google"]);
        verifiers.Find("google").ShouldBeOfType<FakeStoreReceiptVerifier>().Store.ShouldBe("google");
        verifiers.Find("apple").ShouldBeOfType<FakeStoreReceiptVerifier>().Store.ShouldBe("apple");
        verifiers.Find("amazon").ShouldBeNull();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_staging_host_resolves_the_real_verifiers_with_or_without_the_cheat_switch(bool cheatSwitch)
    {
        await using var host = await StagingAsync(s => s[CheatSwitch] = cheatSwitch ? "true" : "false");

        var verifiers = host.Services.GetRequiredService<IStoreReceiptVerifiers>();

        verifiers.UsesFakeVerifiers.ShouldBeFalse();
        verifiers.Stores.ShouldBe(["apple", "google"]);
        verifiers.Find("google").ShouldBeOfType<GooglePlayReceiptVerifier>();
        verifiers.Find("apple").ShouldBeOfType<AppleJwsReceiptVerifier>();
        host.Services.GetRequiredService<GameServerOptions>().AllowsDevProfile.ShouldBe(cheatSwitch, "the switch widens the Dev profile only");
    }

    /// <summary>FR-022 (021 rule kept): the cheat switch never allows <c>Iap:UseFakeVerifier=true</c> in Staging.</summary>
    [Fact]
    public async Task Staging_with_the_cheat_switch_still_refuses_the_fake_verifier()
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await StagingAsync(s =>
            {
                s[CheatSwitch] = "true";
                s["Iap:UseFakeVerifier"] = "true";
            });
        });

        ex.Violations.Where(v => v.StartsWith("[module iap] ", StringComparison.Ordinal)).ShouldBe(
        [
            "[module iap] Iap:UseFakeVerifier is true in 'Staging'. Fix: remove it and configure the Apple/Google verifiers (IAP-01); the fake " +
            "verifier is for Development/Test only.",
        ]);
    }

    [Theory]
    [InlineData("Development", null, true)]
    [InlineData("Test", null, true)]
    [InlineData("Development", false, false)]
    [InlineData("Staging", null, false)]
    [InlineData("Production", null, false)]
    [InlineData("Staging", true, true)]
    public void The_fake_rule_is_use_fake_verifier_else_development_tools(string environment, bool? useFake, bool expected)
    {
        var gameServer = new GameServerOptions { DeploymentEnvironment = environment };

        new IapOptions { UseFakeVerifier = useFake }.UsesFakeVerifier(gameServer).ShouldBe(expected);
        IapOptions.UsesFakeVerifier(useFake, gameServer).ShouldBe(expected, "the static rule of host code before binding (slice 024)");
        IapOptions.AllowsFakeVerifier(gameServer).ShouldBe(environment is "Development" or "Test");
    }

    [Fact]
    public async Task A_game_route_verifying_with_the_helper_answers_like_the_purchase_route()
    {
        await using var host = await GameHttp.StartGameAsync(extra: b => b.AddModule<VerifyProbeModule>());
        var (player, _) = await host.NewPlayerAsync();

        var outage = await player.PostAsync(VerifyProbeModule.Template, Request("google", "gems_100", FakeStoreReceiptVerifier.UnavailablePayload));
        outage.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        var error = await outage.ReadErrorAsync();
        error.Code.ShouldBe("STORE_UNAVAILABLE");
        error.Retryable.ShouldBeTrue();
        error.RetryAfterMs.ShouldBe(IapVerification.StoreRetryAfterMs);

        var purchaseOutage = await (await player.PostAsync(IapModule.PurchaseRoute, Request("google", "gems_100", FakeStoreReceiptVerifier.UnavailablePayload))).ReadErrorAsync();
        purchaseOutage.RetryAfterMs.ShouldBe(error.RetryAfterMs);

        (await player.PostAsync(VerifyProbeModule.Template, Request("amazon", "gems_100", "valid:z"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await player.PostAsync(VerifyProbeModule.Template, Request("google", "", "valid:z"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await player.PostAsync(VerifyProbeModule.Template, Request("google", new string('p', 129), "valid:z"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);

        var ok = await player.CommandAsync(VerifyProbeModule.Template, Request("google", "gems_100", "valid:probe-1"));
        ok.Code.ShouldBe("OK");
        IapWire.IapPurchaseResult.Parser.ParseFrom(ok.Result).ParkedId.ShouldBe("google:gems_100:probe-1");
    }

    private static IapWire.IapPurchaseRequest Request(string store, string productId, string payload) =>
        new() { Store = store, ProductId = productId, ReceiptPayload = payload };

    /// <summary>The full sample game in Staging with generated secrets on the Staging-allowed in-memory store.</summary>
    private static Task<TestHost> StagingAsync(Action<Dictionary<string, string?>> settings) =>
        SampleTestHost.StartAsync(
            modules: GameHttp.FullGame,
            settings: s =>
            {
                foreach (var (key, value) in StagingSecrets.Create())
                {
                    s[key] = value;
                }

                s["GameServer:DeploymentEnvironment"] = "Staging";
                s["GameServer:EnvironmentId"] = "beta";
                settings(s);
            },
            testAuthentication: false,
            services: StagingInMemoryStore.Replace,
            storeKind: TestStoreKind.InMemory);

    /// <summary>A game route that verifies a purchase before the runner with the framework's helper (FR-024 recipe).</summary>
    public sealed class VerifyProbeModule : IGameModule, IPlayerApiModule
    {
        public const string Template = "/api/v1/probe/verify";

        public static CommandDescriptor Descriptor { get; } = new("probe.verify", touches: [EconomyAggregates.Wallet]);

        public static RouteDeclaration Route { get; } = RouteDeclaration.Command(Descriptor, Template);

        public ModuleDescriptor Describe() => new()
        {
            Name = "probe",
            DependsOn = [EconomyModuleDefinition.ModuleName, IapModuleDefinition.ModuleName],
            Commands = [Command.Define<ProbeCommand, ProbeResult>(Descriptor).HandledBy<ProbeHandler>()],
            Routes = [Route],
        };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }

        public void MapPlayerApi(IEndpointRouteBuilder routes) =>
            routes.MapPlayerCommand<IapWire.IapPurchaseRequest, ProbeCommand, ProbeResult>(
                Route,
                async (request, http) => new ProbeCommand(await IapVerification.VerifyAsync(
                    http.RequestServices.GetRequiredService<IStoreReceiptVerifiers>(),
                    request.Store,
                    request.ProductId,
                    request.ReceiptPayload,
                    http.RequestAborted)),
                result => new IapWire.IapPurchaseResult { ParkedId = result.Reference });
    }

    public sealed record ProbeCommand(VerifiedPurchase Purchase);

    public sealed record ProbeResult(string Reference);

    public sealed class ProbeHandler : ICommandHandler<ProbeCommand, ProbeResult>
    {
        public ValueTask<CommandOutcome<ProbeResult>> HandleAsync(ProbeCommand request, ICommandContext context) =>
            ValueTask.FromResult(CommandOutcome<ProbeResult>.Ok(new ProbeResult($"{request.Purchase.Store}:{request.Purchase.ProductId}:{request.Purchase.ExternalReference}")));
    }
}
