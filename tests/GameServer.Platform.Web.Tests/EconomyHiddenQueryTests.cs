using System.Globalization;
using System.Net;
using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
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

namespace GameServer.Platform.Web.Tests;

/// <summary><c>eprobe.wallet</c>: AnyPlayer, reads the target's <c>wallet</c>; answers <c>gold:{n}|hidden:{null or the hidden balances}</c>.</summary>
public sealed class ProbeWalletHandler : IQueryHandler<string, string>
{
    public static QueryDescriptor Descriptor { get; } = new("eprobe.wallet", [EconomyAggregates.Wallet], QueryTarget.AnyPlayer);

    public async ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, string request, CancellationToken cancellationToken)
    {
        var wallet = (await context.ReadAsync<WalletState>(request, EconomyAggregates.Wallet, cancellationToken)).State!;
        var hidden = wallet.HiddenBalances is null
            ? "null"
            : string.Join(",", wallet.HiddenBalances.Select(p => $"{p.Key}={p.Value.ToString(CultureInfo.InvariantCulture)}"));
        return QueryOutcome<string>.Ok($"gold:{wallet.Balances.GetValueOrDefault("gold").ToString(CultureInfo.InvariantCulture)}|hidden:{hidden}");
    }
}

/// <summary>Slice 027 T024: a module with one AnyPlayer query over the economy <c>wallet</c> (wire: note = target player id).</summary>
public sealed class EconomyQueryProbeModule : IGameModule, IPlayerApiModule
{
    public static RouteDeclaration Route { get; } = RouteDeclaration.Query(ProbeWalletHandler.Descriptor, "/api/v1/eprobe/wallet");

    public ModuleDescriptor Describe() => new()
    {
        Name = "test.economy_query_probe",
        DependsOn = [IdentityModule.ModuleName, EconomyModuleDefinition.ModuleName],
        Queries = [Query.Define<string, string>(ProbeWalletHandler.Descriptor).HandledBy<ProbeWalletHandler>()],
        Routes = [Route],
    };

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
    }

    public void MapPlayerApi(IEndpointRouteBuilder routes) =>
        routes.MapPlayerQuery<CounterWire.IncrementRequest, string, string>(
            Route, request => request.Note, result => new IdentityWire.SetDisplayNameResult { DisplayName = result });
}

/// <summary>
/// Slice 027 T024 (FR-015, US2-2, SC-002): another player's <c>wallet</c> reaches a query handler without its hidden member (the economy
/// mapper declares <c>HiddenBalances</c> hidden, 020 strips it); the player's own read keeps it. The startup hidden-member check accepts
/// the nullable member. Over HTTP on both local stores, and on the kit's <see cref="QueryContextDouble"/>.
/// </summary>
public sealed class EconomyHiddenQueryTests
{
    private static readonly WalletState Seeded = new()
    {
        Balances = new Dictionary<string, long>(StringComparer.Ordinal) { ["gold"] = 12 },
        HiddenBalances = new Dictionary<string, long>(StringComparer.Ordinal) { ["stat"] = 7 },
    };

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task Another_players_query_sees_no_hidden_balances_the_player_itself_does(TestStoreKind store)
    {
        await using var host = await SampleTestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule<EconomyModule>().AddModule<EconomyQueryProbeModule>(), storeKind: store);
        var a = await LoginAsync(host);
        var b = await LoginAsync(host);
        await host.Services.GetRequiredService<IPlayerAggregateWriter>()
            .UpdateAsync<WalletState>(a.PlayerId, EconomyAggregates.Wallet, _ => Seeded, CancellationToken.None);

        (await QueryAsync(b.Client, a.PlayerId)).ShouldBe("gold:12|hidden:null");
        (await QueryAsync(a.Client, a.PlayerId)).ShouldBe("gold:12|hidden:stat=7");
    }

    [Fact]
    public async Task The_query_double_strips_the_hidden_member_the_same_way()
    {
        var other = QueryContextDouble.Create(ProbeWalletHandler.Descriptor.Operation, new IdentityModule(), new EconomyModule(), new EconomyQueryProbeModule())
            .AsPlayer("p_b")
            .Seed("p_a", EconomyAggregates.Wallet, Seeded);
        var self = QueryContextDouble.Create(ProbeWalletHandler.Descriptor.Operation, new IdentityModule(), new EconomyModule(), new EconomyQueryProbeModule())
            .AsPlayer("p_a")
            .Seed("p_a", EconomyAggregates.Wallet, Seeded);

        (await new ProbeWalletHandler().HandleAsync(other, "p_a", CancellationToken.None)).Result.ShouldBe("gold:12|hidden:null");
        (await new ProbeWalletHandler().HandleAsync(self, "p_a", CancellationToken.None)).Result.ShouldBe("gold:12|hidden:stat=7");
    }

    private static async Task<(HttpClient Client, string PlayerId)> LoginAsync(TestHost host)
    {
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        return (host.BearerClient(login.SessionToken), login.PlayerId);
    }

    private static async Task<string> QueryAsync(HttpClient client, string targetId)
    {
        var http = await client.PostProtobufAsync(EconomyQueryProbeModule.Route.Template, new CounterWire.IncrementRequest { Note = targetId });
        http.StatusCode.ShouldBe(HttpStatusCode.OK, await http.Content.ReadAsStringAsync());
        var response = await http.ReadProtobufAsync<QueryResponse>();
        response.Code.ShouldBe("OK");
        return IdentityWire.SetDisplayNameResult.Parser.ParseFrom(response.Result).DisplayName;
    }
}
