using System.Net;
using System.Text.Json.Nodes;
using GameServer.Modules;
using GameServer.Modules.Gm;
using GameServer.Modules.Identity;
using GameServer.Platform.Persistence;
using GameServer.Platform.Web.Aggregates;
using GameServer.Platform.Web.Commands;
using GameServer.Platform.Web.Hosting;
using GameServer.Platform.Web.Queries;
using GameServer.Protocol.Core.V1;
using GameServer.Routing;
using GameServer.Tests.Shared;
using Google.Protobuf;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using IdentityWire = GameServer.Modules.Identity.Protocol.V1;
using Wire = Sample.Counter.Protocol.V1;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 026 T025 (US2, SC-002 first half; FR-030, FR-031): a player whose <c>stats</c> is stored at v2 (before its split) sees the split
/// targets <c>badges</c> and <c>streak</c> at rev 0 with the same payload bytes in every reader — snapshot (all and a list), login sections,
/// the probe query (own and another player), the GM player view, a command that only reads <c>badges</c> and its replay — and <c>stats</c>
/// without the moved part. Nothing is written by a read. An unsplit game keeps its bytes (T002 read keys, the existing snapshot tests).
/// </summary>
public sealed class AggregateSplitHttpTests
{
    private const string SnapshotRoute = "/api/v1/player/snapshot";

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task Every_reader_shows_the_split_targets_at_rev_0_with_the_same_payload(TestStoreKind storeKind)
    {
        await using var host = await SplitHttpModule.StartAsync(storeKind);
        var me = await PlayerAsync(host);
        var other = await PlayerAsync(host);
        Seed(host, me.PlayerId, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9));
        Seed(host, other.PlayerId, SplitProbe.StatsV2(1, 1, ["z"], 1, 1));
        var storedStats = Peek(host, SplitProbe.Stats, me.PlayerId)!.ToJsonString();
        var badges = new IdentityWire.SetDisplayNameResult { DisplayName = "a,b" }.ToByteString();
        var streak = new Wire.CounterState { Value = 5, Increments = 9 }.ToByteString();
        var stats = new Wire.CounterState { Value = 40, Increments = 3 }.ToByteString();

        // Snapshot, all sections: the targets at rev 0 with the split state, the source at its rev without the moved part.
        var all = await SnapshotAsync(me.Bearer, []);
        all.UnavailableSections.ShouldBeEmpty();
        Section(all.Sections, SplitProbe.Badges).ShouldBe((0L, badges));
        Section(all.Sections, SplitProbe.Streak).ShouldBe((0L, streak));
        Section(all.Sections, SplitProbe.Stats).ShouldBe((6L, stats));

        // Snapshot of the target alone: the hidden source read is never a section.
        var listed = await SnapshotAsync(me.Bearer, [SplitProbe.Badges]);
        listed.Sections.Select(s => s.Id).ShouldBe([SplitProbe.Badges]);
        Section(listed.Sections, SplitProbe.Badges).ShouldBe((0L, badges));

        // Login sections.
        var login = await host.Client().LoginAsync(me.LocalId, me.Secret);
        login.UnavailableSections.ShouldBeEmpty();
        Section(login.Sections, SplitProbe.Badges).ShouldBe((0L, badges));
        Section(login.Sections, SplitProbe.Streak).ShouldBe((0L, streak));
        Section(login.Sections, SplitProbe.Stats).ShouldBe((6L, stats));
        var bearer = host.BearerClient(login.SessionToken);

        // The query reading badges and streak: own player and another player.
        (await QueryAsync(bearer, me.PlayerId)).ShouldBe("2|9");
        (await QueryAsync(bearer, other.PlayerId)).ShouldBe("1|1");

        // GM player view: an absent aggregate at rev 0 with the split state; stats without the moved members.
        var gm = await host.GmClient("admin", GmPermissions.PlayerRead).GetAsync($"/gm/v1/players/{me.PlayerId}");
        gm.StatusCode.ShouldBe(HttpStatusCode.OK, await gm.Content.ReadAsStringAsync());
        var view = JsonNode.Parse(await gm.Content.ReadAsStringAsync())!;
        view["unreadable"]!.AsArray().ShouldBeEmpty();
        var gmBadges = Aggregate(view, SplitProbe.Badges);
        gmBadges["exists"]!.GetValue<bool>().ShouldBeFalse();
        gmBadges["rev"]!.GetValue<long>().ShouldBe(0);
        gmBadges["state"]!.ToJsonString().ShouldBe("""{"items":["a","b"]}""");
        Aggregate(view, SplitProbe.Streak)["state"]!.ToJsonString().ShouldBe("""{"current":5,"best":9}""");
        var gmStats = Aggregate(view, SplitProbe.Stats);
        gmStats["storedSchemaVersion"]!.GetValue<int>().ShouldBe(2);
        gmStats["state"]!.ToJsonString().ShouldBe("""{"level":3,"xp":40}""");

        // A command that only reads badges, and its replay: the split state; nothing written by the read.
        var requestId = ProtobufHttp.NewRequestId();
        var read = await CommandAsync(bearer, SplitHttpModule.BadgesReadRoute, new Wire.IncrementRequest(), requestId);
        Result(read).ShouldBe("2|0");
        read.Updates.ShouldBeEmpty();
        var replay = await CommandAsync(bearer, SplitHttpModule.BadgesReadRoute, new Wire.IncrementRequest(), requestId);
        replay.Replayed.ShouldBeTrue();
        Result(replay).ShouldBe("2|0");
        Peek(host, SplitProbe.Badges, me.PlayerId).ShouldBeNull();
        Peek(host, SplitProbe.Streak, me.PlayerId).ShouldBeNull();
        Peek(host, SplitProbe.Stats, me.PlayerId)!.ToJsonString().ShouldBe(storedStats);

        // The first write of the target starts from the split state: base rev 0, new rev 1; stats is not touched.
        var write = await CommandAsync(bearer, SplitHttpModule.BadgesRoute, new Wire.IncrementRequest { Note = "w" }, ProtobufHttp.NewRequestId());
        var update = write.Updates.ShouldHaveSingleItem();
        (update.Id, update.BaseRev, update.NewRev).ShouldBe((SplitProbe.Badges, 0L, 1L));
        update.Payload.ShouldBe(new IdentityWire.SetDisplayNameResult { DisplayName = "a,b,w" }.ToByteString());
        Peek(host, SplitProbe.Badges, me.PlayerId)!["state"]!.ToJsonString().ShouldBe("""{"items":["a","b","w"]}""");
        Peek(host, SplitProbe.Stats, me.PlayerId)!.ToJsonString().ShouldBe(storedStats);
        Section((await SnapshotAsync(bearer, [SplitProbe.Badges])).Sections, SplitProbe.Badges).ShouldBe((1L, update.Payload));

        host.LogEntries.ShouldNotContain(e => e.Message == "Unhandled exception.");
    }

    private static async Task<(string PlayerId, string LocalId, byte[] Secret, HttpClient Bearer)> PlayerAsync(TestHost host)
    {
        var (localId, secret) = (IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var login = await host.Client().LoginAsync(localId, secret);
        return (login.PlayerId, localId, secret, host.BearerClient(login.SessionToken));
    }

    /// <summary>Writes a <c>stats</c> envelope at schema version 2, rev 6, past the framework (a document from before the split).</summary>
    private static void Seed(TestHost host, string playerId, JsonObject statsV2) =>
        host.Store.Seed(
            new DocumentKey("pa_" + SplitProbe.Stats, playerId),
            new JsonObject { ["schemaVersion"] = 2, ["rev"] = 6, ["updatedAtUtc"] = "2026-01-01T00:00:00.000Z", ["state"] = statsV2 });

    private static JsonObject? Peek(TestHost host, string aggregateId, string playerId) => host.Store.Peek(new DocumentKey("pa_" + aggregateId, playerId));

    private static (long Rev, ByteString Payload) Section(IEnumerable<Section> sections, string id)
    {
        var section = sections.Single(s => s.Id == id);
        return (section.Rev, section.Payload);
    }

    private static JsonNode Aggregate(JsonNode view, string id) => view["aggregates"]!.AsArray().Single(a => a!["id"]!.GetValue<string>() == id)!;

    private static async Task<SnapshotResponse> SnapshotAsync(HttpClient player, string[] sections)
    {
        var request = new SnapshotRequest();
        request.Sections.Add(sections);
        var response = await player.PostProtobufAsync(SnapshotRoute, request);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        return await response.ReadProtobufAsync<SnapshotResponse>();
    }

    private static async Task<string> QueryAsync(HttpClient player, string targetId)
    {
        var response = await player.PostProtobufAsync(SplitHttpModule.BadgesOfRoute.Template, new Wire.IncrementRequest { Note = targetId });
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.ReadProtobufAsync<QueryResponse>();
        body.Code.ShouldBe("OK");
        return IdentityWire.SetDisplayNameResult.Parser.ParseFrom(body.Result).DisplayName;
    }

    private static async Task<CommandResponse> CommandAsync(HttpClient player, RouteDeclaration route, Wire.IncrementRequest request, string requestId)
    {
        var response = await player.PostProtobufAsync(route.Template, request, requestId);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var body = await response.ReadProtobufAsync<CommandResponse>();
        body.Code.ShouldBe("OK");
        return body;
    }

    private static string Result(CommandResponse response) => IdentityWire.SetDisplayNameResult.Parser.ParseFrom(response.Result).DisplayName;
}

/// <summary>
/// The split fixture (<see cref="SplitProbe"/>) on HTTP: wire mappers for the client-visible aggregates and routes for the target command,
/// the read-only command and the query. Wire: <c>IncrementRequest</c> (note = badge or target player id) → <c>SetDisplayNameResult</c>
/// (<c>{badges}|{streak best}</c>).
/// </summary>
internal sealed class SplitHttpModule : IGameModule
{
    public static readonly RouteDeclaration BadgesRoute = RouteDeclaration.Command(SplitBadgesHandler.Descriptor, "/api/v1/test/split/badges");
    public static readonly RouteDeclaration BadgesReadRoute = RouteDeclaration.Command(SplitBadgesReadHandler.Descriptor, "/api/v1/test/split/badges_read");
    public static readonly RouteDeclaration BadgesOfRoute = RouteDeclaration.Query(SplitBadgesQueryHandler.Descriptor, "/api/v1/test/split/badges_of");

    /// <summary>A host with Identity, GM and this module on <paramref name="storeKind"/>; <paramref name="settings"/> run after the login limit.</summary>
    public static Task<TestHost> StartAsync(TestStoreKind? storeKind = null, Action<Dictionary<string, string?>>? settings = null) =>
        SampleTestHost.StartAsync(
            modules: b =>
            {
                b.AddModule<IdentityModule>().AddModule<GmModule>().AddModule(new SplitHttpModule());
                b.DeclareRoutes([BadgesRoute, BadgesReadRoute, BadgesOfRoute]);
            },
            settings: s =>
            {
                s["Identity:LoginPerLocalIdPerMinute"] = "100";
                settings?.Invoke(s);
            },
            afterUseGameServer: app =>
            {
                app.MapPlayerCommand<Wire.IncrementRequest, SplitBadgeRequest, SplitCountResult>(BadgesRoute, r => new SplitBadgeRequest(r.Note), ToWire);
                app.MapPlayerCommand<Wire.IncrementRequest, SplitEmpty, SplitCountResult>(BadgesReadRoute, _ => new SplitEmpty(), ToWire);
                app.MapPlayerQuery<Wire.IncrementRequest, SplitTargetQuery, SplitCountResult>(BadgesOfRoute, r => new SplitTargetQuery(r.Note), ToWire);
            },
            storeKind: storeKind);

    public ModuleDescriptor Describe() => SplitProbe.Describe();

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        services.AddAggregateWireMapper<SplitStatsState, Wire.CounterState>(SplitProbe.Stats, s => new Wire.CounterState { Value = s.Xp, Increments = s.Level });
        services.AddAggregateWireMapper<SplitStreakState, Wire.CounterState>(SplitProbe.Streak, s => new Wire.CounterState { Value = s.Current, Increments = s.Best });
        services.AddAggregateWireMapper<SplitBadgesState, IdentityWire.SetDisplayNameResult>(
            SplitProbe.Badges,
            s => new IdentityWire.SetDisplayNameResult { DisplayName = string.Join(',', s.Items) });
    }

    private static IdentityWire.SetDisplayNameResult ToWire(SplitCountResult result) => new() { DisplayName = $"{result.Badges}|{result.StreakBest}" };
}
