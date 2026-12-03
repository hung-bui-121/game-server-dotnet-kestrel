using System.Net;
using GameServer.Actors;
using GameServer.Modules.Economy;
using GameServer.Modules.Economy.Protocol.V1;
using GameServer.Modules.Identity;
using GameServer.Platform.Web.Middleware;
using GameServer.Platform.Web.Routing;
using GameServer.Tests.Shared;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 021 review M2: with the Staging cheat switch every player may call a Dev endpoint, so Dev endpoints get the Player envelope
/// in every environment — the maintenance/version gate, the Player request timeout and the command limiter (the runner's per-player
/// limiter stays on top).
/// </summary>
public sealed class DevEndpointEnvelopeTests
{
    private static Task<TestHost> StartAsync(Action<IServiceCollection>? services = null) =>
        SampleTestHost.StartAsync(modules: b => b.AddModule<IdentityModule>().AddModule<EconomyModule>().AddModule<CheatModule>(), services: services);

    [Fact]
    public async Task Every_dev_endpoint_has_the_gate_the_player_timeout_and_the_command_limiter()
    {
        await using var host = await StartAsync();

        var dev = host.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .Where(e => e.Metadata.GetMetadata<SecurityProfileMetadata>()?.Profile == SecurityProfile.Dev)
            .ToArray();

        dev.ShouldNotBeEmpty("the cheat module maps a Dev command");
        foreach (var endpoint in dev)
        {
            endpoint.Metadata.GetMetadata<GateMetadata>().ShouldNotBeNull(endpoint.DisplayName);
            endpoint.Metadata.GetMetadata<RequestTimeoutAttribute>()?.PolicyName.ShouldBe(ApiRouteExtensions.PlayerTimeoutPolicy, endpoint.DisplayName);
            endpoint.Metadata.GetMetadata<RequestTimeoutAttribute>().ShouldNotBeNull(endpoint.DisplayName);
            endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>()?.PolicyName.ShouldBe(ApiRouteExtensions.CommandLimiterPolicy, endpoint.DisplayName);
            endpoint.Metadata.GetMetadata<EnableRateLimitingAttribute>().ShouldNotBeNull(endpoint.DisplayName);
        }
    }

    [Fact]
    public async Task A_dev_command_during_maintenance_answers_maintenance_before_authentication()
    {
        await using var host = await StartAsync(s => s.AddSingleton<IGateEvaluator, MaintenanceGate>());

        // No credential at all: the gate answers before authentication, as for a Player endpoint.
        var response = await host.Client().PostProtobufAsync(CheatModule.GrantRoute, new CheatGrantRequest { Resource = "gold", Quantity = 1 }, ProtobufHttp.NewRequestId());

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await response.ReadErrorAsync()).Code.ShouldBe("MAINTENANCE");
    }

    private sealed class MaintenanceGate : IGateEvaluator
    {
        public ValueTask<GateResult> EvaluateAsync(HttpContext context) => ValueTask.FromResult(new GateResult(GateDecision.Maintenance));
    }
}
