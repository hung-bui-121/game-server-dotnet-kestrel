using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Modules;
using GameServer.Platform.Persistence;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Gm.Tests;

/// <summary>
/// Slice 019 review r1 m4: the GM player view shows the state of a compact aggregate in the standard format (every member, ISO
/// times), not the compact bytes it stores (defaults left out, Unix milliseconds).
/// </summary>
public sealed class GmCompactStateViewTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private string _playerId = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await GmTestHost.StartAsync(extra: b => b.AddModule(new CompactViewModule()));
        _playerId = (await _host.NewPlayerAsync()).PlayerId;
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task A_compact_aggregate_is_shown_in_the_standard_format()
    {
        _host.Store.Seed(
            new DocumentKey(CompactViewModule.Descriptor.Collection, _playerId),
            new JsonObject
            {
                ["schemaVersion"] = 1,
                ["rev"] = 1,
                ["updatedAtUtc"] = "2026-01-02T03:04:05.006Z",
                ["state"] = new JsonObject { ["startedAtUtc"] = 1767323045006 },
            });
        var gm = await _host.GmClientAsync("support");

        var view = await gm.GetAsync($"/gm/v1/players/{_playerId}").ShouldBeAsync(200);

        var aggregate = view["aggregates"]!.AsArray().Single(a => a!["id"]!.GetValue<string>() == CompactViewModule.Aggregate)!;
        var expected = JsonNode.Parse("""{"note":null,"count":0,"startedAtUtc":"2026-01-02T03:04:05.006+00:00"}""");
        JsonNode.DeepEquals(aggregate["state"], expected).ShouldBeTrue(aggregate["state"]!.ToJsonString());
    }

    private sealed record CompactViewState
    {
        public string? Note { get; init; }

        public int Count { get; init; }

        public DateTimeOffset StartedAtUtc { get; init; }
    }

    private sealed class CompactViewModule : IGameModule
    {
        public const string Aggregate = "gm_compact_view";

        public static PlayerAggregateDescriptor<CompactViewState> Descriptor { get; } =
            new(Aggregate, 1, clientVisible: false, () => new CompactViewState()) { StateFormat = StateFormat.Compact };

        public ModuleDescriptor Describe() => new() { Name = "gm-compact-view", Aggregates = [Descriptor] };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }
    }
}
