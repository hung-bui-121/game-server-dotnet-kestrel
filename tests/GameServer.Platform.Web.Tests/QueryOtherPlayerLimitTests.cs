using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Queries;
using GameServer.Protocol.Core.V1;
using GameServer.Queries;
using GameServer.TestKit;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using IdentityWire = GameServer.Modules.Identity.Protocol.V1;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// The limit on other players per query request (<see cref="QueryDescriptor.MaxOtherPlayers"/>, default 20, at most 100): an
/// <see cref="QueryTarget.AnyPlayer"/> query that asks for one player more is answered <c>BAD_REQUEST</c> before that player is looked
/// up, with one Warning; the startup rule; the same rule in the test kit's double; rereads and parallel reads.
/// </summary>
public sealed class QueryOtherPlayerLimitTests
{
    private const int Limit = QueryDescriptor.DefaultMaxOtherPlayers;

    [Fact]
    public void The_limits_are_twenty_by_default_and_one_hundred_at_most()
    {
        QueryDescriptor.DefaultMaxOtherPlayers.ShouldBe(20);
        QueryDescriptor.MaxOtherPlayersLimit.ShouldBe(100);
        ProbeCardHandler.Descriptor.MaxOtherPlayers.ShouldBe(20);
        new QueryDescriptor("q.x", ["a"], QueryTarget.AnyPlayer, maxOtherPlayers: 7).MaxOtherPlayers.ShouldBe(7);
    }

    [Theory]
    [InlineData(ProbeMode.StatusOfEach)]
    [InlineData(ProbeMode.CardOfEach)]
    public async Task One_player_more_than_the_limit_is_bad_request_after_exactly_the_limit_of_lookups(ProbeMode mode)
    {
        CountingStore counts = null!;
        await using var host = await QueryProbeModule.StartAsync(services: s => counts = CountingStore.Install(s));
        var (client, callerId) = await LoginAsync(host);
        (await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(callerId, ProbeMode.Status))).StatusCode.ShouldBe(HttpStatusCode.OK);

        // Every id is a well-formed player id nobody owns: each lookup is one profile read, nothing is cached between the requests.
        counts.Reset();
        var one = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(Ids(1000, 1), mode));
        var readsOfOne = counts.Reads;
        counts.Reset();
        var allowed = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(Ids(2000, Limit), mode));
        var readsOfLimit = counts.Reads;
        counts.Reset();
        var refused = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(Ids(3000, Limit + 1), mode));
        var readsOfRefused = counts.Reads;

        one.StatusCode.ShouldBe(HttpStatusCode.OK);
        Result(await allowed.ReadProtobufAsync<QueryResponse>()).ShouldBe("20");
        refused.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        var error = await refused.ReadErrorAsync();
        error.Code.ShouldBe("BAD_REQUEST");
        error.Retryable.ShouldBeFalse();
        (readsOfLimit - readsOfOne).ShouldBe(Limit - 1, "one store read per looked-up player");
        readsOfRefused.ShouldBe(readsOfLimit, "the 21st player is refused before its lookup");
        counts.Writes.ShouldBe(0);
        counts.Transactions.ShouldBe(0);

        var line = host.LogEntries.Where(e => e.Category == QueryRunner.LogCategory).ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Warning);
        line.Message.ShouldBe(
            $"Query qprobe.card of actor {callerId} refused: Query 'qprobe.card' asked for more than 20 other players in one request. " +
            "Fix: raise maxOtherPlayers on the QueryDescriptor (at most 100) or send fewer player ids.");
        host.LogEntries.ShouldNotContain(e => e.Category.EndsWith("ExceptionMiddleware", StringComparison.Ordinal), "the refusal is reported once");
    }

    [Fact]
    public async Task Rereading_a_player_the_caller_and_malformed_ids_do_not_count()
    {
        await using var host = await QueryProbeModule.StartAsync();
        var (client, callerId) = await LoginAsync(host);
        var others = Ids(1, Limit);
        var target = string.Join(',', others, others, callerId, "not a player id", "bad!", others);

        var statuses = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(target, ProbeMode.StatusOfEach));
        var cards = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(target, ProbeMode.CardOfEach));

        statuses.StatusCode.ShouldBe(HttpStatusCode.OK);
        cards.StatusCode.ShouldBe(HttpStatusCode.OK);
        Result(await statuses.ReadProtobufAsync<QueryResponse>()).ShouldBe((Limit * 3 + 3).ToString(CultureInfo.InvariantCulture));
        host.LogEntries.ShouldNotContain(e => e.Category == QueryRunner.LogCategory);
    }

    [Fact]
    public async Task A_limit_outside_one_to_one_hundred_fails_startup_with_one_line_for_an_any_player_query_only()
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(modules: b =>
            {
                SampleTestHost.DefaultModules(b);
                b.AddModule(new QueryProbeModule()).AddModule(new QueryLimits(
                    new QueryDescriptor("qlimit.high", [QueryProbeModule.Card], QueryTarget.AnyPlayer, maxOtherPlayers: 101),
                    new QueryDescriptor("qlimit.zero", [QueryProbeModule.Card], QueryTarget.AnyPlayer, maxOtherPlayers: 0),
                    new QueryDescriptor("qlimit.one", [QueryProbeModule.Card], QueryTarget.AnyPlayer, maxOtherPlayers: 1),
                    new QueryDescriptor("qlimit.most", [QueryProbeModule.Card], QueryTarget.AnyPlayer, maxOtherPlayers: 100),
                    new QueryDescriptor("qlimit.self", [QueryProbeModule.Card], maxOtherPlayers: 0)));
            });
        });

        ex.Violations.Where(v => v.Contains("qlimit.", StringComparison.Ordinal)).ShouldBe(
            [
                "[module test.query_limits] query 'qlimit.high' may read 101 other players per request. Fix: set maxOtherPlayers on the QueryDescriptor to 1..100.",
                "[module test.query_limits] query 'qlimit.zero' may read 0 other players per request. Fix: set maxOtherPlayers on the QueryDescriptor to 1..100.",
            ]);
    }

    [Fact]
    public async Task The_double_refuses_the_player_over_the_limit_like_the_runner()
    {
        var context = QueryContextDouble.Create(ProbeCardHandler.Descriptor.Operation, new IdentityModule(), new QueryProbeModule());

        var allowed = await QueryCheck.RunAsync(new ProbeCardHandler(), context, new ProbeQuery($"{Ids(1, Limit)},{Ids(1, Limit)},p_test", ProbeMode.StatusOfEach));
        var refused = await QueryCheck.RunAsync(new ProbeCardHandler(), context, new ProbeQuery(Ids(Limit + 1, 1), ProbeMode.StatusOfEach));

        allowed.Code.ShouldBe("OK");
        refused.Code.ShouldBe("BAD_REQUEST");
        refused.Exception.ShouldBeOfType<GameServerException>().Detail.ShouldBe(
            "Query 'qprobe.card' asked for more than 20 other players in one request. " +
            "Fix: raise maxOtherPlayers on the QueryDescriptor (at most 100) or send fewer player ids.");
        refused.Violations.ShouldBeEmpty("too many ids is the request's fault, not a module bug");
    }

    [Fact]
    public void The_double_refuses_a_query_whose_limit_would_fail_host_startup()
    {
        var module = new QueryLimits(new QueryDescriptor("qlimit.high", [QueryProbeModule.Card], QueryTarget.AnyPlayer, maxOtherPlayers: 101));

        var ex = Should.Throw<ArgumentException>(() => QueryContextDouble.Create("qlimit.high", new IdentityModule(), new QueryProbeModule(), module));

        ex.Message.ShouldContain(
            "[module test.query_limits] query 'qlimit.high' may read 101 other players per request. Fix: set maxOtherPlayers on the QueryDescriptor to 1..100.");
    }

    [Fact]
    public async Task Parallel_reads_never_look_up_more_players_than_the_limit()
    {
        const int Asked = 60;
        const int Declared = 5;
        var lookedUp = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        using var release = new SemaphoreSlim(0);
        var context = new QueryContext(
            new ActorContext("p_me", ActorType.Player, "p_me", "test", "test", new HashSet<string>(StringComparer.Ordinal), "00000000-0000-4000-8000-000000000001"),
            DateTimeOffset.UnixEpoch,
            TestGameConfig.Empty,
            new QueryDescriptor("qlimit.parallel", [QueryProbeModule.Card], QueryTarget.AnyPlayer, maxOtherPlayers: Declared),
            new Dictionary<string, PlayerAggregateDescriptor>(StringComparer.Ordinal) { [QueryProbeModule.Card] = QueryProbeModule.CardDescriptor },
            async (playerId, cancellationToken) =>
            {
                // Every admitted lookup is in flight at once: none completes before all the calls were made.
                lookedUp.AddOrUpdate(playerId, 1, (_, calls) => calls + 1);
                await release.WaitAsync(cancellationToken);
                return PlayerStatus.Active;
            },
            (_, _, _, _) => throw new InvalidOperationException("no aggregate is read"),
            new NoHiddenMembers(),
            ClientStateFilters.None);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Each player is asked twice, from two thread-pool continuations released together.
        var calls = Enumerable.Range(0, Asked * 2).Select(async i =>
        {
            await start.Task;
            return await context.GetPlayerStatusAsync($"p_{i % Asked}", CancellationToken.None);
        }).ToArray();
        start.SetResult();
        while (calls.Count(c => c.IsFaulted) < (Asked - Declared) * 2)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        release.Release(Asked * 2);
        var refused = 0;
        foreach (var call in calls)
        {
            try
            {
                (await call).ShouldBe(PlayerStatus.Active);
            }
            catch (GameServerException ex)
            {
                ex.Code.ShouldBe(CoreErrorCodes.BadRequest);
                QueryContext.IsOtherPlayerLimit(ex).ShouldBeTrue();
                refused++;
            }
        }

        refused.ShouldBe((Asked - Declared) * 2, "both calls of a refused player are refused");
        lookedUp.Count.ShouldBe(Declared, "only the admitted players are looked up");
    }

    private static string Ids(int first, int count) =>
        string.Join(',', Enumerable.Range(first, count).Select(i => "p_" + i.ToString("D26", CultureInfo.InvariantCulture)));

    private static string Result(QueryResponse response) => IdentityWire.SetDisplayNameResult.Parser.ParseFrom(response.Result).DisplayName;

    private static async Task<(HttpClient Client, string PlayerId)> LoginAsync(TestHost host)
    {
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        return (host.BearerClient(login.SessionToken), login.PlayerId);
    }

    private sealed class NoHiddenMembers : IHiddenStateMembers
    {
        public IReadOnlyList<string> For(string aggregateId) => [];
    }

    /// <summary>A module registering the given query descriptors (handler: the probe's), with no route.</summary>
    private sealed class QueryLimits(params QueryDescriptor[] descriptors) : IGameModule
    {
        public ModuleDescriptor Describe() => new()
        {
            Name = "test.query_limits",
            Queries = descriptors.Select(d => (QueryRegistration)Query.Define<ProbeQuery, string>(d).HandledBy<ProbeCardHandler>()).ToArray(),
        };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }
    }
}
