using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Modules.Identity;
using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Persistence;
using GameServer.Platform.Testing;
using GameServer.Platform.Web.Queries;
using GameServer.Platform.Web.Routing;
using GameServer.Protocol.Core.V1;
using GameServer.Queries;
using GameServer.Routing;
using GameServer.Tests.Shared;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using CounterWire = Sample.Counter.Protocol.V1;
using IdentityWire = GameServer.Modules.Identity.Protocol.V1;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// Slice 027 T053 (FR-052, VERIFY V-CB20, V-CB21) on a real Couchbase: a hidden balance is stored in the compact <c>hiddenBalances</c>
/// member and read back by the economy; an account without hidden resources stores the state pinned by T002
/// (<c>tests/SampleGame.Tests/Fixtures/economy-state-v080.wallet.json</c>; JSON-equal with the same length, as Couchbase hands object keys
/// back in its own order); another player's query gets the wallet without its hidden member (020 strip), the player's own query keeps it.
/// </summary>
public sealed class CouchbaseEconomyTests(CouchbaseGameFixture fixture) : IClassFixture<CouchbaseGameFixture>
{
    private const string Resources = """
        {"resources": [
          {"id": "gold", "kind": "currency", "maxQuantity": 1000000000, "displayName": "Gold"},
          {"id": "gem", "kind": "currency", "maxQuantity": 1000000, "displayName": "Gem"},
          {"id": "stat", "kind": "currency", "maxQuantity": 1000000000000000, "displayName": "Stat", "clientVisible": false, "ledger": false},
          {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"},
          {"id": "sword", "kind": "item", "maxQuantity": 10, "displayName": "Sword"}
        ]}
        """;

    /// <summary>The stored state pinned by T002 (<c>tests/SampleGame.Tests/Fixtures/economy-state-v080.wallet.json</c>).</summary>
    private const string V080Wallet = """{"balances":{"gold":5,"gem":2}}""";

    private static readonly FakeClock Clock = new();

    [Fact]
    public async Task A_hidden_balance_round_trips_in_the_hidden_member_and_another_players_query_does_not_see_it()
    {
        using var config = new SeededConfig().With(ResourceCatalog.ConfigFile, Resources);
        await using var host = await StartHostAsync(config);
        var a = await LoginAsync(host);
        var b = await LoginAsync(host);
        (await a.CheatAsync("gold", 12)).Code.ShouldBe("OK");

        var granted = await a.CheatAsync("stat", 7);
        var again = await a.CheatAsync("stat", 3);

        granted.Code.ShouldBe("OK");
        CheatResult(again).ShouldBe(10, "the economy reads the stored hidden balance back");
        (await StoredStateAsync(host, a.PlayerId)).ShouldBe("""{"balances":{"gold":12},"hiddenBalances":{"stat":10}}""");
        (await QueryAsync(b, a.PlayerId)).ShouldBe("gold:12|hidden:null");
        (await QueryAsync(a, a.PlayerId)).ShouldBe("gold:12|hidden:stat=10");
    }

    [Fact]
    public async Task An_account_without_hidden_resources_stores_the_v080_bytes()
    {
        using var config = new SeededConfig().With(ResourceCatalog.ConfigFile, Resources);
        await using var host = await StartHostAsync(config);
        var player = await LoginAsync(host);

        (await player.CheatAsync("gold", 5)).Code.ShouldBe("OK");
        (await player.CheatAsync("gem", 2)).Code.ShouldBe("OK");

        // The serializer writes the T002 bytes (in-memory and File store them as written); Couchbase hands the object back with its
        // keys in its own order (gem before gold), so the comparison here is JSON-equal with the same length and no hidden member.
        var stored = await StoredStateAsync(host, player.PlayerId);
        JsonNode.DeepEquals(JsonNode.Parse(stored), JsonNode.Parse(V080Wallet)).ShouldBeTrue(stored);
        stored.Length.ShouldBe(V080Wallet.Length);
    }

    private Task<CouchbaseGameHost> StartHostAsync(SeededConfig config)
    {
        fixture.RequireCouchbase();
        return CouchbaseGameHost.StartAsync(fixture, Clock, config.Apply, b => b.AddModule<CouchbaseWalletQueryModule>());
    }

    private static async Task<GamePlayer> LoginAsync(CouchbaseGameHost host)
    {
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        return new GamePlayer(host.BearerClient(login.SessionToken), login.PlayerId);
    }

    private static long CheatResult(CommandResponse response) =>
        GameServer.Modules.Economy.Protocol.V1.CheatGrantResult.Parser.ParseFrom(response.Result).BalanceAfter;

    /// <summary>The stored <c>state</c> member of the player's wallet document, as compact JSON text.</summary>
    private static async Task<string> StoredStateAsync(CouchbaseGameHost host, string playerId)
    {
        var store = host.Services.GetRequiredService<ITransactionalDocumentStore>();
        var document = await store.GetAsync(new DocumentKey(EconomyAggregates.WalletDescriptor.Collection, playerId), CancellationToken.None);
        return document.ShouldNotBeNull().Content["state"]!.ToJsonString();
    }

    private static async Task<string> QueryAsync(GamePlayer reader, string targetId)
    {
        var http = await reader.Client.PostProtobufAsync(CouchbaseWalletQueryModule.Route.Template, new CounterWire.IncrementRequest { Note = targetId });
        http.StatusCode.ShouldBe(HttpStatusCode.OK, await http.Content.ReadAsStringAsync());
        var response = await http.ReadProtobufAsync<QueryResponse>();
        response.Code.ShouldBe("OK");
        return IdentityWire.SetDisplayNameResult.Parser.ParseFrom(response.Result).DisplayName;
    }

    /// <summary><c>cbprobe.wallet</c>: AnyPlayer, reads the target's <c>wallet</c>; answers <c>gold:{n}|hidden:{null or the hidden balances}</c>.</summary>
    public sealed class CouchbaseWalletQueryHandler : IQueryHandler<string, string>
    {
        public static QueryDescriptor Descriptor { get; } = new("cbprobe.wallet", [EconomyAggregates.Wallet], QueryTarget.AnyPlayer);

        public async ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, string request, CancellationToken cancellationToken)
        {
            var wallet = (await context.ReadAsync<WalletState>(request, EconomyAggregates.Wallet, cancellationToken)).State!;
            var hidden = wallet.HiddenBalances is null
                ? "null"
                : string.Join(",", wallet.HiddenBalances.Select(p => $"{p.Key}={p.Value.ToString(CultureInfo.InvariantCulture)}"));
            return QueryOutcome<string>.Ok($"gold:{wallet.Balances.GetValueOrDefault("gold").ToString(CultureInfo.InvariantCulture)}|hidden:{hidden}");
        }
    }

    /// <summary>The query of the Platform.Web T024 test, on its own route (wire: note = target player id).</summary>
    public sealed class CouchbaseWalletQueryModule : IGameModule, IPlayerApiModule
    {
        public static RouteDeclaration Route { get; } = RouteDeclaration.Query(CouchbaseWalletQueryHandler.Descriptor, "/api/v1/cbprobe/wallet");

        public ModuleDescriptor Describe() => new()
        {
            Name = "test.couchbase_wallet_query",
            DependsOn = [IdentityModule.ModuleName, EconomyModuleDefinition.ModuleName],
            Queries = [Query.Define<string, string>(CouchbaseWalletQueryHandler.Descriptor).HandledBy<CouchbaseWalletQueryHandler>()],
            Routes = [Route],
        };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }

        public void MapPlayerApi(IEndpointRouteBuilder routes) =>
            routes.MapPlayerQuery<CounterWire.IncrementRequest, string, string>(
                Route, request => request.Note, result => new IdentityWire.SetDisplayNameResult { DisplayName = result });
    }
}
