using System.Net;
using System.Text.Json.Nodes;
using GameServer.Modules.Economy;
using GameServer.Modules.Identity;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Persistence;
using GameServer.Platform.Web.Hosting;
using GameServer.Protocol.Core.V1;
using GameServer.TestKit;
using GameServer.Tests.Shared;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 026 T061, T062 (FR-060..FR-065): the census and bulk upgrade host modes on the split fixture, run as a separate app on the store of
/// a running host (the in-memory store, or the File store's index with its commit writer). The census prints exact counts and writes
/// nothing; the upgrade materializes the targets with the payload the readers showed at rev 0, a census afterwards shows every document at
/// the code version without entries, the next pass writes nothing and says so; a damaged document exits 1; a target id prints where its
/// absent documents come from. Neither mode maps an endpoint or starts a hosted service. Review r1 m2: a pass that wrote documents exits 3, one
/// that wrote nothing but left documents unreadable exits 4, a store failure 5, an interruption 6.
/// </summary>
public sealed class AggregateMaintenanceHostTests
{
    private const string SnapshotRoute = "/api/v1/player/snapshot";

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task The_census_counts_versions_and_carried_entries_and_writes_nothing(TestStoreKind storeKind)
    {
        await using var host = await SplitHttpModule.StartAsync(storeKind);
        var entries = new JsonObject
        {
            [SplitProbe.Badges] = Entry(1, new JsonObject { ["items"] = new JsonArray("x") }),
            [SplitProbe.Streak] = Entry(2, new JsonObject { ["current"] = 1, ["best"] = 2 }),
        };
        Seed(host, "c1", Doc(1, 1, SplitProbe.StatsV1(1, 1, ["a"], 1)));
        Seed(host, "c2", Doc(2, 1, SplitProbe.StatsV2(1, 1, ["a"], 1, 1)));
        Seed(host, "c3", Doc(3, 1, Stats(1, 1)));
        Seed(host, "c4", Doc(3, 1, Stats(1, 1), entries));
        Seed(host, "c5", Doc(3, 1, Stats(1, 1), new JsonObject { [SplitProbe.Badges] = Entry(1, new JsonObject()) }));
        Seed(host, "c6", new JsonObject { ["schemaVersion"] = 3, ["rev"] = 1, ["state"] = "damaged" });
        var before = Documents(host);
        var attempts = host.Store.TransactionAttempts;
        var started = new StartFlag();
        await using var app = MaintenanceApp(host, SplitProbe.Stats, started);

        var (code, output, error) = await RunAsync(app, HostMode.AggregateCensus);

        code.ShouldBe(HostExitCodes.Ok, error);
        output[0].ShouldBe("census stats: 6 documents; schemaVersion 1=1, 2=1, 3=3; carrying badges=2, streak=1; unreadable 1");
        output[1].ShouldStartWith("census: counts of the store as the scan read it;");
        output.Length.ShouldBe(2);
        Documents(host).ShouldBe(before);
        host.Store.TransactionAttempts.ShouldBe(attempts, "read-only");
        started.Started.ShouldBeFalse();
        ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_census_without_ids_counts_every_registered_aggregate_in_ordinal_order()
    {
        await using var host = await SplitHttpModule.StartAsync();
        await using var app = MaintenanceApp(host, ids: null);

        var (code, output, error) = await RunAsync(app, HostMode.AggregateCensus);

        code.ShouldBe(HostExitCodes.Ok, error);
        var ids = output.Where(l => l.StartsWith("census ", StringComparison.Ordinal)).Select(l => l["census ".Length..l.IndexOf(':', StringComparison.Ordinal)]).ToArray();
        ids.ShouldContain(SplitProbe.Stats);
        ids.ShouldContain(IdentityAggregates.Profile);
        ids.ShouldBe(ids.Order(StringComparer.Ordinal).ToArray());
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task The_upgrade_materializes_the_split_state_the_readers_showed_and_a_second_pass_writes_nothing(TestStoreKind storeKind)
    {
        await using var host = await SplitHttpModule.StartAsync(storeKind);
        var (me, meBearer) = await PlayerAsync(host);
        var (old, _) = await PlayerAsync(host);
        Seed(host, me, Doc(2, 6, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9)));
        Seed(host, old, Doc(1, 2, SplitProbe.StatsV1(2, 5, [], 4)));
        var shown = await SnapshotAsync(meBearer);
        shown[SplitProbe.Badges].Rev.ShouldBe(0);
        shown[SplitProbe.Streak].Rev.ShouldBe(0);

        await using (var upgrade = MaintenanceApp(host, SplitProbe.Stats))
        {
            var (code, output, error) = await RunAsync(upgrade, HostMode.UpgradeAggregates);

            code.ShouldBe(HostExitCodes.UpgradeIncomplete, error);
            output.ShouldBe(
            [
                "upgrade stats: scanned 2; written 2; materialized badges=1, streak=2; rewritten none; current 0; unreadable 0; conflict 0; skipped 0",
                "upgrade: not complete: this pass wrote 5 documents; run it again until a pass writes nothing " +
                "(docs/guides/environments-and-local-run.md §6.2).",
            ]);
        }

        // The targets are stored with the payload the readers showed at rev 0 (T025), now at rev 1; stats lost the moved part.
        var stored = await SnapshotAsync(meBearer);
        stored[SplitProbe.Badges].ShouldBe((1L, shown[SplitProbe.Badges].Payload));
        stored[SplitProbe.Streak].ShouldBe((1L, shown[SplitProbe.Streak].Payload));
        stored[SplitProbe.Stats].ShouldBe((7L, shown[SplitProbe.Stats].Payload));
        Peek(host, SplitProbe.Badges, me)!["state"]!.ToJsonString().ShouldBe("""{"items":["a","b"]}""");
        Peek(host, SplitProbe.Badges, old).ShouldBeNull("no badges in the old document: the default is not stored");

        await using (var census = MaintenanceApp(host, $"{SplitProbe.Stats},{SplitProbe.Badges},{SplitProbe.Streak}"))
        {
            var (code, output, _) = await RunAsync(census, HostMode.AggregateCensus);

            code.ShouldBe(HostExitCodes.Ok);
            output[..3].ShouldBe(
            [
                "census stats: 2 documents; schemaVersion 3=2; carrying none; unreadable 0",
                "census badges: 1 documents; schemaVersion 1=1; carrying none; unreadable 0",
                "census streak: 2 documents; schemaVersion 2=2; carrying none; unreadable 0",
            ]);
        }

        await using (var again = MaintenanceApp(host, SplitProbe.Stats))
        {
            var (code, output, error) = await RunAsync(again, HostMode.UpgradeAggregates);

            code.ShouldBe(HostExitCodes.Ok, error);
            output[0].ShouldBe("upgrade stats: scanned 2; written 0; materialized none; rewritten none; current 2; unreadable 0; conflict 0; skipped 0");
            output[1].ShouldStartWith("upgrade: complete: this pass wrote nothing (valid when it started after every server ran the new code");
        }
    }

    [Fact]
    public async Task A_damaged_document_exits_4_once_a_pass_writes_nothing_and_a_target_id_says_where_its_absent_documents_come_from()
    {
        await using var host = await SplitHttpModule.StartAsync();
        Seed(host, "d1", new JsonObject { ["schemaVersion"] = 2, ["rev"] = 1, ["state"] = "damaged" });
        Seed(host, "d2", Doc(1, 3, new JsonObject { ["days"] = 2, ["best"] = 3 }), SplitProbe.Streak);
        await using var app = MaintenanceApp(host, $"{SplitProbe.Stats},{SplitProbe.Streak}");

        var (code, output, _) = await RunAsync(app, HostMode.UpgradeAggregates);

        code.ShouldBe(HostExitCodes.UpgradeIncomplete, "the pass wrote a document: the next pass decides");
        output.ShouldBe(
        [
            "upgrade stats: scanned 1; written 0; materialized none; rewritten none; current 0; unreadable 1; conflict 0; skipped 0",
            "upgrade streak: split from 'stats': only stored streak documents are upgraded here; absent ones come from the source: run " +
            "--upgrade-aggregates stats.",
            "upgrade streak: scanned 1; written 1; materialized none; rewritten none; current 0; unreadable 0; conflict 0; skipped 0",
            "upgrade: not complete: this pass wrote 1 documents; run it again until a pass writes nothing (docs/guides/environments-and-local-run.md §6.2).",
        ]);

        await using var again = MaintenanceApp(host, SplitProbe.Stats);
        var (againCode, againOutput, _) = await RunAsync(again, HostMode.UpgradeAggregates);

        againCode.ShouldBe(HostExitCodes.UpgradeDocumentsFailed);
        againOutput[^1].ShouldStartWith("upgrade: not complete: 1 documents unreadable, in conflict or skipped;");
    }

    [Theory]
    [InlineData(HostMode.AggregateCensus)]
    [InlineData(HostMode.UpgradeAggregates)]
    public async Task An_interruption_exits_6_and_a_store_failure_exits_5_each_with_its_line(HostMode mode)
    {
        await using var host = await SplitHttpModule.StartAsync();
        Seed(host, "s1", Doc(2, 1, SplitProbe.StatsV2(1, 1, ["a"], 1, 1)));
        var prefix = mode == HostMode.AggregateCensus ? "census" : "upgrade";

        await using (var interrupted = MaintenanceApp(host, SplitProbe.Stats))
        {
            var (code, _, error) = await RunAsync(interrupted, mode, new CancellationToken(canceled: true));

            code.ShouldBe(HostExitCodes.MaintenanceInterrupted);
            error.ShouldStartWith($"{prefix}: interrupted (Ctrl+C or SIGTERM); run again (idempotent,");
        }

        await using var failing = MaintenanceApp(host, SplitProbe.Stats);
        host.Store.Faults.Unavailable = true;
        try
        {
            var (code, _, error) = await RunAsync(failing, mode);

            code.ShouldBe(HostExitCodes.MaintenanceStoreFailed);
            error.ShouldStartWith($"{prefix}: stopped, the store failed:");
        }
        finally
        {
            host.Store.Faults.Unavailable = false;
        }
    }

    /// <summary>
    /// r3 close verify m2: the split refusal of r3 close review M2 outside serve mode. The bulk upgrade materializes split targets, so a split
    /// of the economy's filtered <c>wallet</c> fails the reduced validation of every store host mode before the store is opened.
    /// </summary>
    [Theory]
    [InlineData(HostMode.UpgradeAggregates)]
    [InlineData(HostMode.AggregateCensus)]
    [InlineData(HostMode.Provision)]
    public async Task A_split_from_a_filtered_source_exits_1_with_its_line_in_every_store_host_mode(HostMode mode)
    {
        await using var app = TestHost.BuildApp(
            modules: b => b.AddModule<IdentityModule>().AddModule<EconomyModule>().AddModule(new StartupValidationTests.WalletSplitModule()),
            settings: s => s[GameServerCommandLine.AggregateIdsKey] = EconomyAggregates.Wallet,
            testAuthentication: false);
        var output = new StringWriter();
        var error = new StringWriter();

        var code = mode == HostMode.Provision
            ? await ProvisioningRunner.RunAsync(app, output, error, CancellationToken.None)
            : await AggregateMaintenanceRunner.RunAsync(app, mode, output, error, CancellationToken.None);

        code.ShouldBe(HostExitCodes.InvalidConfiguration, error.ToString());
        error.ToString().ShouldContain(
            "[aggregate wallet_copy] is split from 'wallet', which has a client state filter: the split state would copy what that filter " +
            "keeps off the client into 'wallet_copy', which the filter does not cover (FG-062). Fix: keep that data in 'wallet', or split " +
            "an aggregate without a client state filter.");
        output.ToString().ShouldBeEmpty("nothing ran");
    }

    /// <summary>A maintenance app (not started) on <paramref name="host"/>'s store with the fixture's modules and the given ids.</summary>
    private static WebApplication MaintenanceApp(TestHost host, string? ids, StartFlag? started = null) =>
        TestHost.BuildApp(
            modules: b => b.AddModule<IdentityModule>().AddModule(new SplitHttpModule()),
            settings: s =>
            {
                s[GameServerCommandLine.AggregateIdsKey] = ids;
                s["GameServer:Aggregates:Maintenance:PageSize"] = "1";
                s["GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond"] = "10000";
            },
            testAuthentication: false,
            services: s =>
            {
                s.AddInMemoryDocumentStore(host.Store);
                if (started is not null)
                {
                    s.AddSingleton<IHostedService>(started);
                }
            });

    private static async Task<(int Code, string[] Output, string Error)> RunAsync(WebApplication app, HostMode mode, CancellationToken cancellationToken = default)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var code = await AggregateMaintenanceRunner.RunAsync(app, mode, output, error, cancellationToken);
        return (code, output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries), error.ToString());
    }

    private static async Task<(string PlayerId, HttpClient Bearer)> PlayerAsync(TestHost host)
    {
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        return (login.PlayerId, host.BearerClient(login.SessionToken));
    }

    private static async Task<Dictionary<string, (long Rev, ByteString Payload)>> SnapshotAsync(HttpClient player)
    {
        var response = await player.PostProtobufAsync(SnapshotRoute, new SnapshotRequest());
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        var snapshot = await response.ReadProtobufAsync<SnapshotResponse>();
        snapshot.UnavailableSections.ShouldBeEmpty();
        return snapshot.Sections.ToDictionary(s => s.Id, s => (s.Rev, s.Payload), StringComparer.Ordinal);
    }

    private static JsonObject Stats(int level, long xp) => new() { ["level"] = level, ["xp"] = xp };

    private static JsonObject Entry(int schemaVersion, JsonObject state) => new() { ["schemaVersion"] = schemaVersion, ["state"] = state };

    private static JsonObject Doc(int schemaVersion, long rev, JsonObject state, JsonObject? splits = null)
    {
        var document = new JsonObject { ["schemaVersion"] = schemaVersion, ["rev"] = rev, ["updatedAtUtc"] = "2026-01-01T00:00:00.000Z", ["state"] = state };
        if (splits is not null)
        {
            document["splits"] = splits;
        }

        return document;
    }

    private static void Seed(TestHost host, string playerId, JsonObject document, string aggregateId = SplitProbe.Stats) =>
        host.Store.Seed(new DocumentKey("pa_" + aggregateId, playerId), document);

    private static JsonObject? Peek(TestHost host, string aggregateId, string playerId) => host.Store.Peek(new DocumentKey("pa_" + aggregateId, playerId));

    private static string[] Documents(TestHost host) =>
        [.. host.Store.All("pa_" + SplitProbe.Stats).Select(d => d.Key.Key + "=" + d.Content.ToJsonString()).Order(StringComparer.Ordinal)];

    private sealed class StartFlag : IHostedService
    {
        public bool Started { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            Started = true;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
