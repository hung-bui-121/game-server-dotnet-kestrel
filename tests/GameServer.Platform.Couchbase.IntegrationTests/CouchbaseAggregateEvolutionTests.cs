using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Platform.Testing;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Platform.Web.Auth;
using GameServer.Platform.Web.Hosting;
using GameServer.Tests.Shared;
using GameServer.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using static GameServer.Platform.Couchbase.IntegrationTests.CouchbaseSplitHost;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// Slice 026 gate rows V-CB14..V-CB17 on real Couchbase, with the split fixture (<see cref="SplitProbe"/>: <c>stats</c> v3 lost <c>badges</c>
/// and <c>streak</c> at its 2→3 upgrader): split reads, carry and prune (both read modes), upgrade write-back, and the census / bulk upgrade
/// host modes over the 025 KV range scan next to live commands (<see cref="CouchbaseAggregateMaintenanceTests"/>, its own scope: the census
/// counts every document of a collection). Run with <c>-- --parallel none</c>: the host modes print on the console.
/// </summary>
public sealed class CouchbaseAggregateEvolutionTests(CouchbaseFixture fixture) : IClassFixture<CouchbaseFixture>
{
    private readonly CouchbaseSplitHost _split = new(fixture);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_split_target_reads_its_source_and_the_source_carries_then_prunes(bool useGetMulti)
    {
        await _split.ProvisionSplitCollectionsAsync();
        await using var connection = useGetMulti ? _split.Connection(getMulti: true) : null;
        var store = connection is null ? fixture.Store : new CouchbaseDocumentStore(connection);
        using var h = _split.Harness(store);
        var player = NewPlayer();
        (await store.InsertIfAbsentAsync(Key(SplitProbe.Stats, player), Envelope(2, 6, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9)), default)).ShouldBeTrue();

        var snapshot = await h.Snapshots.ReadAsync(player, [SplitProbe.Stats, SplitProbe.Badges, SplitProbe.Streak], CancellationToken.None);
        var badges = snapshot.Single(a => a.Descriptor.AggregateId == SplitProbe.Badges);
        (badges.Rev, badges.FromSplit).ShouldBe((0L, true));
        ((SplitBadgesState)badges.State).Items.ShouldBe(["a", "b"]);
        ((SplitStreakState)snapshot.Single(a => a.Descriptor.AggregateId == SplitProbe.Streak).State).ShouldBe(new SplitStreakState { Current = 5, Best = 9 });

        (await h.RunAsync("split.stats", new SplitStatsRequest(1), player)).Code.ShouldBe(CoreErrorCodes.Ok);
        var carried = await StoredAsync(store, SplitProbe.Stats, player);
        (carried["schemaVersion"]!.GetValue<int>(), carried["rev"]!.GetValue<long>()).ShouldBe((3, 7L));
        carried["state"]!.ToJsonString().ShouldBe("""{"level":3,"xp":41}""");
        carried["splits"]!.AsObject().Select(e => e.Key).Order(StringComparer.Ordinal).ShouldBe([SplitProbe.Badges, SplitProbe.Streak]);

        (await h.RunAsync("split.badges", new SplitBadgeRequest("c"), player)).Code.ShouldBe(CoreErrorCodes.Ok);
        var stored = await StoredAsync(store, SplitProbe.Badges, player);
        stored["rev"]!.GetValue<long>().ShouldBe(1);
        stored["state"]!.ToJsonString().ShouldBe("""{"items":["a","b","c"]}""");

        (await h.RunAsync("split.stats", new SplitStatsRequest(1), player)).Code.ShouldBe(CoreErrorCodes.Ok);
        var pruned = await StoredAsync(store, SplitProbe.Stats, player);
        pruned["rev"]!.GetValue<long>().ShouldBe(8);
        pruned["splits"]!.AsObject().Select(e => e.Key).ShouldBe([SplitProbe.Streak], "badges is stored: its entry is pruned");
    }

    [Fact]
    public async Task A_touched_old_document_is_written_back_at_the_code_version()
    {
        await _split.ProvisionSplitCollectionsAsync();
        using var h = _split.Harness(fixture.Store);
        var player = NewPlayer();
        (await fixture.Store.InsertIfAbsentAsync(Key(SplitProbe.Stats, player), Envelope(1, 2, SplitProbe.StatsV1(2, 5, [], 4)), default)).ShouldBeTrue();

        (await h.RunAsync("split.stats_noop", new SplitEmpty(), player)).Code.ShouldBe(CoreErrorCodes.Ok);

        var stored = await StoredAsync(fixture.Store, SplitProbe.Stats, player);
        (stored["schemaVersion"]!.GetValue<int>(), stored["rev"]!.GetValue<long>()).ShouldBe((3, 3L));
        stored["state"]!.ToJsonString().ShouldBe("""{"level":2,"xp":5}""");
    }
}

/// <summary>
/// Slice 026 gate row V-CB16: <c>--aggregate-census</c> exact counts and <c>--upgrade-aggregates</c> over the 025 KV range scan on a scope of
/// its own (the census counts every document of a collection), with live commands on the same players during the passes.
/// </summary>
public sealed class CouchbaseAggregateMaintenanceTests(CouchbaseFixture fixture) : IClassFixture<CouchbaseFixture>
{
    private readonly CouchbaseSplitHost _split = new(fixture);

    [Fact]
    public async Task The_census_counts_exactly_and_the_bulk_upgrade_completes_the_split_next_to_live_commands()
    {
        await _split.ProvisionSplitCollectionsAsync();
        using var h = _split.Harness(fixture.Store);
        var players = Enumerable.Range(0, 6).Select(_ => NewPlayer()).ToArray();
        var (v2a, v2b, v1a, v1b, carrying, fresh) = (players[0], players[1], players[2], players[3], players[4], players[5]);
        foreach (var player in players)
        {
            (await fixture.Store.InsertIfAbsentAsync(Key("profile", player), Envelope(1, 1, new JsonObject { ["displayName"] = "P" }), default)).ShouldBeTrue();
        }

        await _split.PutAsync(v2a, Envelope(2, 6, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9)));
        await _split.PutAsync(v2b, Envelope(2, 6, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9)));
        await _split.PutAsync(v1a, Envelope(1, 2, SplitProbe.StatsV1(2, 5, [], 4)));
        await _split.PutAsync(v1b, Envelope(1, 2, SplitProbe.StatsV1(2, 5, [], 4)));
        var streakState = new JsonObject { ["days"] = 7, ["best"] = 8 };
        var streakEntry = new JsonObject { [SplitProbe.Streak] = new JsonObject { ["schemaVersion"] = 1, ["state"] = streakState } };
        await _split.PutAsync(carrying, Envelope(3, 4, new JsonObject { ["level"] = 1, ["xp"] = 1 }, streakEntry));
        await _split.PutAsync(fresh, Envelope(3, 9, new JsonObject { ["level"] = 9, ["xp"] = 9 }));
        await _split.WaitScanShowsAsync(SplitProbe.Stats, players);

        var census = await _split.RunHostModeAsync("--aggregate-census", SplitProbe.Stats);
        census.Code.ShouldBe(0, census.Error);
        census.Output[0].ShouldBe("census stats: 6 documents; schemaVersion 1=2, 2=2, 3=2; carrying streak=1; unreadable 0");

        // Live traffic during the passes: a target command on a v2 player, stats-only commands on the carrying player.
        var live = Task.Run(async () =>
        {
            (await h.RunAsync("split.badges", new SplitBadgeRequest("live"), v2a)).Code.ShouldBe(CoreErrorCodes.Ok);
            for (var i = 0; i < 10; i++)
            {
                (await h.RunAsync("split.stats", new SplitStatsRequest(1), carrying)).Code.ShouldBe(CoreErrorCodes.Ok);
            }
        });
        var passes = new List<string>();
        (int Code, string[] Output, string Error) pass;
        do
        {
            pass = await _split.RunHostModeAsync("--upgrade-aggregates", SplitProbe.Stats);
            passes.Add(string.Join(" | ", pass.Output));
            await live.WaitAsync(VisibleTimeout);
        }
        while (!(pass.Code == 0 && pass.Output[^1].StartsWith("upgrade: complete:", StringComparison.Ordinal)) && passes.Count < 5);

        pass.Code.ShouldBe(0, string.Join(Environment.NewLine, passes) + pass.Error);
        await live;
        StateShouldBe(await StoredAsync(fixture.Store, SplitProbe.Badges, v2a), """{"items":["a","b","live"]}""");
        StateShouldBe(await StoredAsync(fixture.Store, SplitProbe.Badges, v2b), """{"items":["a","b"]}""");
        StateShouldBe(await StoredAsync(fixture.Store, SplitProbe.Streak, v1a), """{"current":4,"best":4}""");
        StateShouldBe(await StoredAsync(fixture.Store, SplitProbe.Streak, carrying), """{"current":7,"best":8}""");
        var carryingStats = await StoredAsync(fixture.Store, SplitProbe.Stats, carrying);
        StateShouldBe(carryingStats, """{"level":1,"xp":11}""");
        carryingStats.ContainsKey("splits").ShouldBeFalse();
        (await fixture.Store.GetAsync(Key(SplitProbe.Badges, v1a), default)).ShouldBeNull("no badges in a v1 document: the default, nothing stored");
        (await fixture.Store.GetAsync(Key(SplitProbe.Streak, fresh), default)).ShouldBeNull("a v3 document without an entry: nothing to move");

        await _split.WaitScanShowsAsync(SplitProbe.Badges, [v2a, v2b]);
        await _split.WaitScanShowsAsync(SplitProbe.Streak, [v2a, v2b, v1a, v1b, carrying]);
        var after = await _split.RunHostModeAsync("--aggregate-census", $"{SplitProbe.Stats},{SplitProbe.Badges},{SplitProbe.Streak}");
        after.Output.Take(3).ShouldBe(
        [
            "census stats: 6 documents; schemaVersion 3=6; carrying none; unreadable 0",
            "census badges: 2 documents; schemaVersion 1=2; carrying none; unreadable 0",
            "census streak: 5 documents; schemaVersion 2=5; carrying none; unreadable 0",
        ]);
    }
}

/// <summary>
/// Slice 026 gate row V-CB24 (review r1 M1): a Couchbase transaction's commit becomes visible document by document, so a read outside a
/// transaction could see a source rewritten without its carried entry while the target the same commit inserted is still absent, and show the
/// target's default. The bulk upgrade commits exactly that (insert the targets, rewrite the source at v3 without entries) while reader loops
/// (snapshot / login and GM reads) cycle over the same players: no read may show the default of a target that has data. Its own scope: the
/// upgrade scans every document of <c>pa_stats</c>.
/// </summary>
public sealed class CouchbaseSplitConsistentReadTests(CouchbaseFixture fixture) : IClassFixture<CouchbaseFixture>
{
    private const int Players = 60;
    private const int Readers = 8;

    private readonly CouchbaseSplitHost _split = new(fixture);

    [Fact]
    public async Task No_read_shows_the_default_of_a_split_target_while_the_bulk_upgrade_commits()
    {
        await _split.ProvisionSplitCollectionsAsync();
        using var h = _split.Harness(fixture.Store);
        var recording = new RecordingStore(fixture.Store);
        // The wall clock, as in production: the upgrade host mode stamps updatedAtUtc with its own wall clock (torn window, review r2 M1).
        var reader = new PlayerSnapshotReader(h.Registry, recording, h.Serializer, new SystemClock());
        var players = Enumerable.Range(0, Players).Select(_ => NewPlayer()).ToArray();
        foreach (var player in players)
        {
            (await fixture.Store.InsertIfAbsentAsync(Key("profile", player), Envelope(1, 1, new JsonObject { ["displayName"] = "P" }), default)).ShouldBeTrue();
            await _split.PutAsync(player, Envelope(2, 6, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9)));
        }

        await _split.WaitScanShowsAsync(SplitProbe.Stats, players);
        using var stop = new CancellationTokenSource();
        var reads = 0;
        var loops = Enumerable.Range(0, Readers).Select(r => Task.Run(async () =>
        {
            for (var i = r; !stop.IsCancellationRequested; i++)
            {
                var player = players[i % players.Length];
                var sections = i % 2 == 0
                    ? (await reader.ReadAvailableAsync(player, [SplitProbe.Badges, SplitProbe.Streak], CancellationToken.None)).Sections
                    : (await reader.ReadAllAvailableAsync(player, CancellationToken.None)).Sections;
                ((SplitBadgesState)sections.Single(s => s.Descriptor.AggregateId == SplitProbe.Badges).State).Items.ShouldBe(["a", "b"], $"badges of {player}");
                ((SplitStreakState)sections.Single(s => s.Descriptor.AggregateId == SplitProbe.Streak).State).Best.ShouldBe(9, $"streak of {player}");
                Interlocked.Increment(ref reads);
            }
        })).ToArray();

        var passes = new List<string>();
        (int Code, string[] Output, string Error) pass;
        do
        {
            pass = await _split.RunHostModeAsync("--upgrade-aggregates", SplitProbe.Stats);
            passes.Add($"exit {pass.Code}: {string.Join(" | ", pass.Output)}");
        }
        while (pass.Code == HostExitCodes.UpgradeIncomplete && passes.Count < 5);

        await stop.CancelAsync();
        await Task.WhenAll(loops);
        pass.Code.ShouldBe(HostExitCodes.Ok, string.Join(Environment.NewLine, passes) + pass.Error);
        foreach (var player in players)
        {
            StateShouldBe(await StoredAsync(fixture.Store, SplitProbe.Badges, player), """{"items":["a","b"]}""");
        }

        TestContext.Current.SendDiagnosticMessage(
            $"V-CB24: {reads} reads during {passes.Count} passes ({string.Join("; ", passes)}); {recording.BodyRuns} read-only transaction attempts");
        reads.ShouldBeGreaterThan(Players, "the readers ran during the upgrade");
    }
}

/// <summary>The split fixture on the fixture's Couchbase scope: provisioning, a runner harness, raw documents, scan waits and the host modes.</summary>
internal sealed class CouchbaseSplitHost(CouchbaseFixture fixture)
{
    public static readonly TimeSpan VisibleTimeout = TimeSpan.FromMinutes(2);

    public static string NewPlayer() => "p" + Guid.NewGuid().ToString("N")[..12];

    public static DocumentKey Key(string aggregateId, string player) => new("pa_" + aggregateId, player);

    public RunnerHarness Harness(ITransactionalDocumentStore store) =>
        new(o => o.GameId = fixture.GameServer.GameId, store, new DescriptorModule(SplitProbe.Describe()));

    public CouchbaseConnection Connection(bool getMulti) => new(
        new CouchbaseOptions
        {
            ConnectionString = fixture.Options.ConnectionString,
            Username = fixture.Options.Username,
            Password = fixture.Options.Password,
            BucketName = fixture.Options.BucketName,
            UseGetMulti = getMulti,
        },
        fixture.GameServer,
        NullLoggerFactory.Instance);

    /// <summary>The fixture provisions Identity, Counter and the probe; the split fixture's collections are added here (idempotent).</summary>
    public async Task ProvisionSplitCollectionsAsync()
    {
        fixture.RequireCouchbase();
        var registry = new ModuleRegistry();
        registry.Add(TestModules.Identity(), serviceOnly: false);
        registry.Add(new DescriptorModule(SplitProbe.Describe()), serviceOnly: false);
        var provisioner = new CouchbaseProvisioner(fixture.Connection, registry, fixture.GameServer, NullLogger<CouchbaseProvisioner>.Instance);
        await provisioner.ProvisionAsync(CancellationToken.None);
    }

    public async Task PutAsync(string player, JsonObject document) =>
        (await fixture.Store.InsertIfAbsentAsync(Key(SplitProbe.Stats, player), document, default)).ShouldBeTrue();

    public static async Task<JsonObject> StoredAsync(ITransactionalDocumentStore store, string aggregateId, string player) =>
        (await store.GetAsync(Key(aggregateId, player), default)).ShouldNotBeNull($"{aggregateId} of {player}").Content;

    /// <summary>Compares states as JSON values: the member order of a stored body is not part of the contract.</summary>
    public static void StateShouldBe(JsonObject document, string expected) =>
        JsonNode.DeepEquals(document["state"], JsonNode.Parse(expected)).ShouldBeTrue($"state {document["state"]?.ToJsonString()}, expected {expected}");

    public static JsonObject Envelope(int schemaVersion, long rev, JsonObject state, JsonObject? splits = null)
    {
        var document = new JsonObject { ["schemaVersion"] = schemaVersion, ["rev"] = rev, ["updatedAtUtc"] = "2026-01-01T00:00:00.000Z", ["state"] = state };
        if (splits is not null)
        {
            document["splits"] = splits;
        }

        return document;
    }

    /// <summary>A KV range scan reads the on-disk snapshot (slice 025): polls the key scan until it shows <paramref name="players"/>.</summary>
    public async Task WaitScanShowsAsync(string aggregateId, IReadOnlyCollection<string> players)
    {
        var scans = (IMaintenanceScanStore)fixture.Store;
        var deadline = DateTime.UtcNow + VisibleTimeout;
        while (true)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            await foreach (var key in scans.ScanKeysAsync(new KeyScanQuery("pa_" + aggregateId), CancellationToken.None))
            {
                seen.Add(key);
            }

            if (players.All(seen.Contains))
            {
                return;
            }

            DateTime.UtcNow.ShouldBeLessThan(deadline, $"the key scan of pa_{aggregateId} did not show the written documents");
            await Task.Delay(TimeSpan.FromMilliseconds(500));
        }
    }

    /// <summary>The host mode as a deployment runs it: the parsed switch, a host with Identity and the split fixture on the fixture's scope.</summary>
    public async Task<(int Code, string[] Output, string Error)> RunHostModeAsync(string modeSwitch, string ids)
    {
        var commandLine = GameServerCommandLine.Parse([modeSwitch, ids]);
        var values = SampleTestHost.DefaultSettings();
        values["GameServer:GameId"] = fixture.GameServer.GameId;
        values["GameServer:EnvironmentId"] = fixture.GameServer.EnvironmentId;
        values["GameServer:Store"] = nameof(StoreKind.Couchbase);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development", ContentRootPath = AppContext.BaseDirectory });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(values);
        builder.Configuration.AddCommandLine([.. commandLine.HostArgs]);
        builder.Logging.ClearProviders();
        var gameServer = builder.AddGameServer();
        builder.Services.AddCouchbaseDocumentStore(fixture.Options);
        builder.Services.RemoveAll<CouchbaseConnection>();
        builder.Services.AddSingleton(fixture.Connection);
        gameServer.UseTestAuthentication();
        gameServer.AddModule<IdentityModule>().AddModule(new DescriptorModule(SplitProbe.Describe()));

        await using var app = builder.Build();
        var (output, error) = (new StringWriter(), new StringWriter());
        var (stdout, stderr) = (Console.Out, Console.Error);
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            var code = await app.RunGameServerAsync(commandLine.Mode);
            return (code, output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries), error.ToString());
        }
        finally
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
        }
    }
}

/// <summary>
/// Slice 026 gate row V-CB19 (opt-in, <c>GAMESERVER_PERF=1</c>): the bulk upgrade pauses the 025 key scan while it writes a page
/// (<c>PageSize / MaxDocumentsPerSecond</c> seconds at most). Measures what a paused KV range scan does on the server: a pass over
/// 120 000 keys (~117 per vbucket, more than one SDK batch) paused after its first 1 000 keys, then read to the end.
/// </summary>
public sealed class CouchbaseScanPauseTests(CouchbaseFixture fixture) : IClassFixture<CouchbaseFixture>
{
    private const string Collection = "tst04";
    private const int Count = 120_000;
    private const int KeysBeforePause = 1_000;

    [Fact]
    public async Task A_key_scan_paused_mid_pass_is_measured()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("GAMESERVER_PERF") == "1", "Opt-in: set GAMESERVER_PERF=1 to measure a paused key scan (V-CB19).");
        fixture.RequireCouchbase();
        var prefix = "cbpause-" + Guid.NewGuid().ToString("N") + "::";
        await CouchbaseScanWrites.InsertVisibleAsync(fixture, Collection, Enumerable.Range(0, Count).Select(i => prefix + i), inFlight: 500);

        var scans = (IMaintenanceScanStore)fixture.Store;
        var lines = new List<string>();
        foreach (var pause in new[] { TimeSpan.FromSeconds(90), TimeSpan.FromSeconds(330) })
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            string outcome;
            try
            {
                await foreach (var key in scans.ScanKeysAsync(new KeyScanQuery(Collection, prefix), CancellationToken.None))
                {
                    seen.Add(key);
                    if (seen.Count == KeysBeforePause)
                    {
                        await Task.Delay(pause);
                    }
                }

                outcome = "completed";
            }
            catch (Exception ex)
            {
                outcome = $"threw {ex.GetType().Name}: {ex.Message.ReplaceLineEndings(" ")}";
            }

            var at = DateTime.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture);
            lines.Add($"V-CB19 {at}: pause {(int)pause.TotalSeconds} s after {KeysBeforePause} keys: " +
                $"{seen.Count} of {Count} keys in {(int)watch.Elapsed.TotalSeconds} s, {outcome}");
        }

        await File.WriteAllLinesAsync(Path.Combine(AppContext.BaseDirectory, "scan-pause.txt"), lines);
        TestContext.Current.SendDiagnosticMessage(string.Join(Environment.NewLine, lines));
    }
}
