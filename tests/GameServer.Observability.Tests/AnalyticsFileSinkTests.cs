using System.Text;
using System.Text.Json;
using GameServer.Platform;
using GameServer.Platform.Analytics;
using GameServer.Platform.Observability.Analytics;
using GameServer.Platform.Testing;
using GameServer.Platform.Tests.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace GameServer.Observability.Tests;

/// <summary>File names, UTC day roll, append and repair, single writer, write failures and retention (T040, US4-1..US4-5, SC-005, SC-007).</summary>
public sealed class AnalyticsFileSinkTests : IDisposable
{
    private static readonly DateTimeOffset LastMs = new(2026, 10, 30, 23, 59, 59, 999, TimeSpan.Zero);

    private readonly TempLogDirectory _temp = new();
    private readonly FakeClock _clock = new(LastMs);

    public void Dispose() => _temp.Dispose();

    private string Dir => Path.Combine(_temp.Path, "analytics");

    private AnalyticsFileSink Sink(
        string instanceId = "inst-1",
        int? retainDays = null,
        bool active = true,
        string? directory = null,
        CapturingLoggerFactory? logs = null,
        string game = "g",
        string environment = "e") =>
        new(
            directory ?? Dir,
            game,
            environment,
            instanceId,
            active,
            retainDays,
            _clock,
            logs?.CreateLogger<AnalyticsFileSink>() ?? NullLogger<AnalyticsFileSink>.Instance);

    /// <summary>A started sink whose start retention pass (background, review r1 m1) has finished.</summary>
    private async Task<AnalyticsFileSink> StartedAsync(
        string instanceId = "inst-1", int? retainDays = null, CapturingLoggerFactory? logs = null, string game = "g", string environment = "e")
    {
        var sink = Sink(instanceId, retainDays, logs: logs, game: game, environment: environment);
        await sink.StartingAsync(CancellationToken.None);
        await sink.RetentionPass;
        return sink;
    }

    private static AnalyticsRecord Record(string eventName, int n) =>
        new(eventName, "id" + n, Encoding.UTF8.GetBytes($$"""{"event":"{{eventName}}","n":{{n}}}"""));

    private static ValueTask WriteAsync(AnalyticsFileSink sink, params AnalyticsRecord[] records) => sink.WriteAsync(records, CancellationToken.None);

    private string File(string eventName, string day, string instance = "inst-1") => Path.Combine(Dir, $"g-{instance}-{eventName}-{day}.jsonl");

    private static string[] Lines(string path) => ObservedHost.ReadShared(path).Split('\n');

    /// <summary>What a consumer following the contract reads: every valid JSON line, skipping any other (SD2).</summary>
    private static int[] Parsed(string path) =>
        Lines(path).Where(l => l.Length > 0).Select(l =>
        {
            try
            {
                return JsonDocument.Parse(l).RootElement.GetProperty("n").GetInt32();
            }
            catch (JsonException)
            {
                return -1;
            }
        }).Where(n => n >= 0).ToArray();

    [Theory]
    [InlineData("g", "inst-1", "login", "g-inst-1-login-20261030.jsonl", ".g-inst-1.lock")]
    [InlineData("my game", "pod/7-a", "payment", "my_game-pod_7-a-payment-20261030.jsonl", ".my_game-pod_7-a.lock")]
    public void Names_are_sanitized_and_parse_back_from_the_right(string game, string instance, string eventName, string file, string lockFile)
    {
        var names = new AnalyticsFileNames(game, instance);

        names.DataFile(eventName, new DateOnly(2026, 10, 30)).ShouldBe(file);
        names.LockFile.ShouldBe(lockFile);
        AnalyticsFileNames.TryParse(file, out var owner, out var parsedEvent, out var day).ShouldBeTrue();
        (owner + "-").ShouldBe(names.Prefix);
        parsedEvent.ShouldBe(eventName);
        day.ShouldBe(new DateOnly(2026, 10, 30));
        names.IsOwnDataFile(file, out _).ShouldBeTrue();

        // Slice 025: the game prefix and any instance of the game.
        names.GamePrefix.ShouldBe(lockFile[1..lockFile.IndexOf('-', StringComparison.Ordinal)] + "-");
        names.IsGameDataFile(file, out var gameDay).ShouldBeTrue();
        gameDay.ShouldBe(new DateOnly(2026, 10, 30));
        new AnalyticsFileNames(game, "another-pod").IsGameDataFile(file, out _).ShouldBeTrue();
        new AnalyticsFileNames("other", instance).IsGameDataFile(file, out _).ShouldBeFalse();
        names.IsGameDataFile(lockFile, out _).ShouldBeFalse();
        names.IsGameDataFile(names.GamePrefix + "login-20261030.jsonl", out _).ShouldBeFalse();
        new AnalyticsFileNames(game, instance + "-x").IsOwnDataFile(file, out _).ShouldBeFalse();
        AnalyticsFileNames.TryParse("g-inst-login-2026103.jsonl", out _, out _, out _).ShouldBeFalse();
        AnalyticsFileNames.TryParse(".g-inst.lock", out _, out _, out _).ShouldBeFalse();
    }

    [Fact]
    public async Task One_file_per_event_type_rolled_at_utc_midnight_and_a_closed_day_is_never_reopened()
    {
        using var sink = await StartedAsync();

        await WriteAsync(sink, Record("login", 1), Record("payment", 2), Record("login", 3));
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await WriteAsync(sink, Record("login", 4));

        // NTP step back across midnight: still the new day.
        _clock.Set(LastMs.AddSeconds(-5));
        await WriteAsync(sink, Record("login", 5));
        sink.Dispose();

        Parsed(File("login", "20261030")).ShouldBe([1, 3]);
        Parsed(File("payment", "20261030")).ShouldBe([2]);
        Parsed(File("login", "20261031")).ShouldBe([4, 5]);
        System.IO.File.ReadAllBytes(File("login", "20261031"))[^1].ShouldBe((byte)'\n');
    }

    [Fact]
    public async Task A_restart_the_same_day_appends_and_repairs_a_torn_last_line()
    {
        using (var first = await StartedAsync())
        {
            await WriteAsync(first, Record("login", 1));
        }

        // A crash cut the last line (bytes without the newline).
        System.IO.File.AppendAllText(File("login", "20261030"), """{"event":"login","n":""");
        using (var second = await StartedAsync())
        {
            await WriteAsync(second, Record("login", 2), Record("login", 3));
        }

        Lines(File("login", "20261030")).Length.ShouldBe(5);
        Parsed(File("login", "20261030")).ShouldBe([1, 2, 3]);
    }

    /// <summary>[VERIFY] V4 (2026-10-31, Windows 11, .NET 10.0.403): FileShare.None refuses a second open in the same process too.</summary>
    [Fact]
    public async Task A_second_writer_on_the_same_directory_and_instance_fails_startup_until_the_holder_is_gone()
    {
        var holder = await StartedAsync();

        var ex = await Should.ThrowAsync<GameServerStartupException>(() => Sink().StartingAsync(CancellationToken.None));
        ex.Message.ShouldContain("Observability:InstanceId");
        ex.Message.ShouldContain("'inst-1'");
        ex.Message.ShouldContain(Dir);
        Should.Throw<IOException>(() => new FileStream(Path.Combine(Dir, ".g-inst-1.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose());

        // Another instance id shares the directory without trouble.
        using (await StartedAsync("inst-2"))
        {
        }

        holder.Dispose();
        using var next = await StartedAsync();
        await WriteAsync(next, Record("login", 1));
    }

    [Fact]
    public async Task An_uncreatable_directory_fails_startup_naming_the_key()
    {
        Directory.CreateDirectory(_temp.Path);
        var file = Path.Combine(_temp.Path, "a-file");
        await System.IO.File.WriteAllTextAsync(file, "x");

        var ex = await Should.ThrowAsync<GameServerStartupException>(() => Sink(directory: Path.Combine(file, "analytics")).StartingAsync(CancellationToken.None));

        ex.Message.ShouldContain("GameServer:Analytics:Directory");
        ex.Message.ShouldContain(Path.Combine(file, "analytics"));
    }

    [Fact]
    public async Task A_write_failure_throws_closes_the_handles_and_the_next_batch_after_the_fix_repairs()
    {
        using var sink = await StartedAsync();
        await WriteAsync(sink, Record("login", 1));

        // The payment file path is taken by a directory: the batch fails.
        Directory.CreateDirectory(File("payment", "20261030"));
        await Should.ThrowAsync<UnauthorizedAccessException>(async () => await WriteAsync(sink, Record("login", 2), Record("payment", 3)));

        Directory.Delete(File("payment", "20261030"));
        await WriteAsync(sink, Record("login", 4), Record("payment", 5));
        sink.Dispose();

        // Login 2 was written before the failure but never acknowledged: a duplicate after a retry is allowed, never a loss.
        Parsed(File("login", "20261030")).ShouldBe([1, 2, 4]);
        Parsed(File("payment", "20261030")).ShouldBe([5]);
    }

    /// <summary>Slice 025 T051 (FR-050, FR-051, FR-053): the old files of every instance of the game go; the rest stays.</summary>
    [Fact]
    public async Task Retention_deletes_old_files_of_every_instance_of_the_game()
    {
        Directory.CreateDirectory(Dir);

        // Today is 2026-10-30; with 3 days, 2026-10-27 is the oldest day kept.
        string[] old = [File("login", "20261020"), File("payment", "20261026"), File("login", "20261026", "inst-2")];
        string[] kept =
        [
            File("login", "20261027"),
            File("login", "20261027", "inst-2"),
            Path.Combine(Dir, "other-inst-1-login-20261020.jsonl"),
            Path.Combine(Dir, ".g-inst-2.lock"),
            Path.Combine(Dir, "notes.txt"),
        ];
        foreach (var path in old.Concat(kept))
        {
            await System.IO.File.WriteAllTextAsync(path, "{}\n");
        }

        using (await StartedAsync(retainDays: null))
        {
        }

        old.Concat(kept).ShouldAllBe(p => System.IO.File.Exists(p));

        var logs = new CapturingLoggerFactory();
        using var sink = await StartedAsync(retainDays: 3, logs: logs);
        old.ShouldAllBe(p => !System.IO.File.Exists(p));
        kept.ShouldAllBe(p => System.IO.File.Exists(p));
        logs.Lines.Where(l => l.Level == LogLevel.Information).ShouldHaveSingleItem().Message
            .ShouldBe($"Analytics retention deleted 3 file(s) older than 2026-10-27 in {Dir}, 1 of other instances.");
        logs.Lines.ShouldNotContain(l => l.Level >= LogLevel.Warning);

        // Day change: the pass runs again, over both instances.
        _clock.Set(new DateTimeOffset(2026, 11, 3, 0, 0, 0, TimeSpan.Zero));
        await WriteAsync(sink, Record("login", 1));
        await sink.RetentionPass;
        System.IO.File.Exists(File("login", "20261027")).ShouldBeFalse();
        System.IO.File.Exists(File("login", "20261027", "inst-2")).ShouldBeFalse();
        System.IO.File.Exists(Path.Combine(Dir, "other-inst-1-login-20261020.jsonl")).ShouldBeTrue();
        System.IO.File.Exists(Path.Combine(Dir, ".g-inst-2.lock")).ShouldBeTrue();
    }

    /// <summary>Slice 025 T051 (FR-052): a file that cannot be deleted is skipped; the others go and one Warning is logged.</summary>
    [Fact]
    public async Task An_undeletable_file_does_not_stop_the_retention_pass()
    {
        Directory.CreateDirectory(Dir);
        string[] old = [File("login", "20261020"), File("login", "20261021", "inst-2"), File("payment", "20261022", "inst-3")];
        foreach (var path in old)
        {
            await System.IO.File.WriteAllTextAsync(path, "{}\n");
        }

        var undeletable = File("login", "20261021", "inst-2");
        var logs = new CapturingLoggerFactory();
        var sink = Sink(retainDays: 3, logs: logs);
        sink.DeleteFile = path =>
        {
            if (path == undeletable)
            {
                throw new IOException("The process cannot access the file because it is being used by another process.");
            }

            System.IO.File.Delete(path);
        };

        await sink.StartingAsync(CancellationToken.None);
        await sink.RetentionPass;
        sink.Dispose();

        System.IO.File.Exists(undeletable).ShouldBeTrue();
        old.Where(p => p != undeletable).ShouldAllBe(p => !System.IO.File.Exists(p));
        var warning = logs.Lines.Where(l => l.Level == LogLevel.Warning).ShouldHaveSingleItem();
        warning.Message.ShouldBe($"Analytics retention could not delete 1 file(s) in {Dir}; the next pass (next UTC day) tries again.");
        warning.Exception.ShouldBeOfType<IOException>();
        logs.Lines.Where(l => l.Level == LogLevel.Information).ShouldHaveSingleItem().Message.ShouldContain("deleted 2 file(s)");
    }

    [Fact]
    public async Task Inactive_analytics_creates_no_directory_and_no_lock()
    {
        var sink = Sink(active: false);

        await sink.StartingAsync(CancellationToken.None);
        await sink.StoppedAsync(CancellationToken.None);

        Directory.Exists(Dir).ShouldBeFalse();
    }

    [Fact]
    public async Task A_batch_with_a_guaranteed_record_is_flushed_to_disk_before_the_write_returns()
    {
        using var sink = await StartedAsync();

        // Flush to disk itself is not observable here; the guaranteed path must write every record of the mixed batch and
        // leave them readable by a shipper while the file is still open.
        await WriteAsync(sink, Record("login", 1), Record("payment", 2) with { Guaranteed = true }, Record("login", 3));

        Parsed(File("login", "20261030")).ShouldBe([1, 3]);
        Parsed(File("payment", "20261030")).ShouldBe([2]);
    }

    /// <summary>
    /// Gate G9 (review m4): only a file that received a guaranteed record in the batch goes to disk, once; a file holding only
    /// best-effort records in the same batch is flushed to the OS.
    /// </summary>
    [Fact]
    public async Task Only_the_files_holding_a_guaranteed_record_are_flushed_to_disk_once_per_batch()
    {
        using var sink = await StartedAsync();
        var flushes = new List<(string File, bool ToDisk)>();
        sink.FlushFile = (stream, toDisk) =>
        {
            flushes.Add((Path.GetFileName(stream.Name), toDisk));
            stream.Flush(toDisk);
        };

        await WriteAsync(sink, Record("login", 1), Record("ledger", 2) with { Guaranteed = true }, Record("login", 3));

        flushes.OrderBy(f => f.File, StringComparer.Ordinal).ShouldBe(
            [("g-inst-1-ledger-20261030.jsonl", true), ("g-inst-1-login-20261030.jsonl", false)]);
        Parsed(File("ledger", "20261030")).ShouldBe([2]);
        Parsed(File("login", "20261030")).ShouldBe([1, 3]);
    }

    /// <summary>
    /// 025 review r1 M1: beta and uat of one game share a directory. The marker of the other deployment stops the pass (one Error
    /// naming the rule); once that marker is gone for good, the next pass deletes.
    /// </summary>
    [Fact]
    public async Task Retention_is_skipped_while_the_directory_holds_the_marker_of_another_deployment()
    {
        Directory.CreateDirectory(Dir);
        var old = File("ledger", "20261020", "inst-2");
        await System.IO.File.WriteAllTextAsync(old, "{}\n");
        var foreign = Path.Combine(Dir, ".g.uat.deployment");
        await System.IO.File.WriteAllTextAsync(foreign, "gameId=g\nenvironmentId=uat\n");

        var logs = new CapturingLoggerFactory();
        using var sink = await StartedAsync(retainDays: 3, logs: logs);

        sink.DeploymentMarkerFile.ShouldBe(".g.e.deployment");
        ObservedHost.ReadShared(Path.Combine(Dir, ".g.e.deployment")).ShouldBe("gameId=g\nenvironmentId=e\n");
        System.IO.File.Exists(old).ShouldBeTrue();
        var error = logs.Lines.Where(l => l.Level == LogLevel.Error).ShouldHaveSingleItem();
        error.Message.ShouldContain(".g.uat.deployment");
        error.Message.ShouldContain("Fix: one analytics directory per deployment");
        logs.Lines.ShouldNotContain(l => l.Level == LogLevel.Information);

        System.IO.File.Delete(foreign);
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await WriteAsync(sink, Record("login", 1));
        await sink.RetentionPass;

        System.IO.File.Exists(old).ShouldBeFalse();
    }

    /// <summary>
    /// 025 review r1 M1: games <c>zh</c> and <c>zh-pvp</c> on one volume. The file names cannot tell <c>zh-pvp</c>'s files from those of
    /// a <c>zh</c> instance named <c>pvp-pod1</c> (pinned below), so the guard is what keeps <c>zh</c>'s retention off them.
    /// </summary>
    [Fact]
    public async Task Two_games_sharing_a_directory_delete_nothing_of_each_other()
    {
        Directory.CreateDirectory(Dir);
        var zhPvpLedger = Path.Combine(Dir, "zh-pvp-pod1-ledger-20261020.jsonl");
        var zhLedger = Path.Combine(Dir, "zh-pod1-ledger-20261020.jsonl");
        new AnalyticsFileNames("zh", "pod1").IsGameDataFile(Path.GetFileName(zhPvpLedger), out _).ShouldBeTrue();
        new AnalyticsFileNames("zh-pvp", "pod1").IsGameDataFile(Path.GetFileName(zhLedger), out _).ShouldBeFalse();

        var pvpLogs = new CapturingLoggerFactory();
        using var pvp = await StartedAsync("pod1", retainDays: 3, logs: pvpLogs, game: "zh-pvp", environment: "live");
        foreach (var path in new[] { zhPvpLedger, zhLedger })
        {
            await System.IO.File.WriteAllTextAsync(path, "{}\n");
        }

        var zhLogs = new CapturingLoggerFactory();
        using var zh = await StartedAsync("pod1", retainDays: 3, logs: zhLogs, game: "zh", environment: "live");
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await WriteAsync(pvp, Record("ledger", 1));
        await pvp.RetentionPass;

        System.IO.File.Exists(zhPvpLedger).ShouldBeTrue();
        System.IO.File.Exists(zhLedger).ShouldBeTrue();
        System.IO.File.Exists(Path.Combine(Dir, ".zh-pvp-pod1.lock")).ShouldBeTrue();
        zhLogs.Lines.Where(l => l.Level == LogLevel.Error).ShouldHaveSingleItem().Message.ShouldContain(".zh-pvp.live.deployment");
        pvpLogs.Lines.Where(l => l.Level == LogLevel.Error).ShouldHaveSingleItem().Message.ShouldContain(".zh.live.deployment");
    }

    /// <summary>025 review r1 M1: two deployments whose ids sanitize to one marker name still tell each other apart (marker content).</summary>
    [Fact]
    public async Task A_marker_name_shared_by_another_deployment_after_sanitizing_stops_retention()
    {
        using var first = await StartedAsync("pod", game: "my game");
        var old = Path.Combine(Dir, "my_game-pod-login-20261020.jsonl");
        await System.IO.File.WriteAllTextAsync(old, "{}\n");
        first.Dispose();

        var logs = new CapturingLoggerFactory();
        using var second = await StartedAsync("pod", retainDays: 3, logs: logs, game: "my_game");

        second.DeploymentMarkerFile.ShouldBe(first.DeploymentMarkerFile);
        System.IO.File.Exists(old).ShouldBeTrue();
        ObservedHost.ReadShared(Path.Combine(Dir, ".my_game.e.deployment")).ShouldBe("gameId=my game\nenvironmentId=e\n");
        logs.Lines.Where(l => l.Level == LogLevel.Error).ShouldHaveSingleItem().Message.ShouldContain(".my_game.e.deployment");
    }

    /// <summary>025 review r1 M1: a marker that cannot be written fails startup and releases the lock (a retry can take it).</summary>
    [Fact]
    public async Task A_deployment_marker_that_cannot_be_written_fails_startup_and_releases_the_lock()
    {
        // A directory where the marker goes: creating the file fails on every OS.
        Directory.CreateDirectory(Path.Combine(Dir, ".g.e.deployment"));

        var ex = await Should.ThrowAsync<GameServerStartupException>(() => Sink().StartingAsync(CancellationToken.None));

        ex.Message.ShouldContain(".g.e.deployment");
        ex.Message.ShouldContain("GameServer:Analytics:Directory");
        new FileStream(Path.Combine(Dir, ".g-inst-1.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();
    }

    /// <summary>025 review r1 m1: the pass runs off the write lock: a write goes through while a deletion of the pass is blocked.</summary>
    [Fact]
    public async Task A_write_is_not_blocked_by_a_slow_retention_delete()
    {
        using var sink = await StartedAsync(retainDays: 3);
        var old = File("login", "20261021", "inst-2");
        await System.IO.File.WriteAllTextAsync(old, "{}\n");
        using var deleting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        sink.DeleteFile = path =>
        {
            deleting.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            System.IO.File.Delete(path);
        };

        // The UTC day change starts the pass; the write that started it returns at once.
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await Task.Run(() => WriteAsync(sink, Record("login", 1)).AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
        deleting.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();

        await Task.Run(() => WriteAsync(sink, Record("login", 2)).AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
        sink.RetentionPass.IsCompleted.ShouldBeFalse();

        release.Set();
        await sink.RetentionPass;
        System.IO.File.Exists(old).ShouldBeFalse();
        sink.Dispose();
        Parsed(File("login", "20261031")).ShouldBe([1, 2]);
    }

    /// <summary>025 review r1 nit: the lock file of a dead instance last started before the horizon goes; a held or recent one stays.</summary>
    [Fact]
    public async Task Retention_deletes_the_unheld_lock_files_of_instances_last_started_before_the_horizon()
    {
        Directory.CreateDirectory(Dir);
        var longAgo = new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc);
        var dead = Path.Combine(Dir, ".g-inst-dead.lock");
        var held = Path.Combine(Dir, ".g-inst-held.lock");
        var recent = Path.Combine(Dir, ".g-inst-recent.lock");
        var otherGame = Path.Combine(Dir, ".other-inst-x.lock");
        foreach (var path in new[] { dead, held, recent, otherGame })
        {
            await System.IO.File.WriteAllTextAsync(path, "x\n");
            System.IO.File.SetLastWriteTimeUtc(path, longAgo);
        }

        System.IO.File.SetLastWriteTimeUtc(recent, new DateTime(2026, 10, 29, 0, 0, 0, DateTimeKind.Utc));
        using var holder = new FileStream(held, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var logs = new CapturingLoggerFactory();
        using var sink = await StartedAsync(retainDays: 3, logs: logs);

        System.IO.File.Exists(dead).ShouldBeFalse();
        new[] { held, recent, otherGame, Path.Combine(Dir, ".g-inst-1.lock") }.ShouldAllBe(p => System.IO.File.Exists(p));
        logs.Lines.Where(l => l.Level == LogLevel.Information).ShouldHaveSingleItem().Message
            .ShouldBe($"Analytics retention deleted 1 lock file(s) of instances last started before 2026-10-27 in {Dir}.");
        logs.Lines.ShouldNotContain(l => l.Level >= LogLevel.Warning);
    }

    /// <summary>
    /// 025 review r2 m1: the host stops while a deletion of the pass blocks. The stop timeout ends <see cref="AnalyticsFileSink.StoppedAsync"/>
    /// without an exception (one Warning; the lock is released), and the pass deletes no further file once that deletion returns.
    /// </summary>
    [Fact]
    public async Task Stopping_during_a_slow_retention_pass_completes_without_throwing_and_stops_deleting()
    {
        var logs = new CapturingLoggerFactory();
        using var sink = await StartedAsync(retainDays: 3, logs: logs);
        var old = new[] { File("login", "20261020", "inst-2"), File("login", "20261021", "inst-2"), File("ledger", "20261021", "inst-3") };
        foreach (var path in old)
        {
            await System.IO.File.WriteAllTextAsync(path, "{}\n");
        }

        var deletes = 0;
        using var deleting = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        sink.DeleteFile = path =>
        {
            Interlocked.Increment(ref deletes);
            deleting.Set();
            release.Wait(TimeSpan.FromSeconds(30));
            System.IO.File.Delete(path);
        };
        _clock.Advance(TimeSpan.FromMilliseconds(1));
        await WriteAsync(sink, Record("login", 1));
        deleting.Wait(TimeSpan.FromSeconds(10)).ShouldBeTrue();

        await sink.StoppingAsync(CancellationToken.None);
        using (var stopTimeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(100)))
        {
            await sink.StoppedAsync(stopTimeout.Token).WaitAsync(TimeSpan.FromSeconds(10));
        }

        logs.Lines.Where(l => l.Level == LogLevel.Warning).ShouldHaveSingleItem().Message.ShouldContain("host stop timed out");
        new FileStream(Path.Combine(Dir, ".g-inst-1.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None).Dispose();

        release.Set();
        await sink.RetentionPass.WaitAsync(TimeSpan.FromSeconds(10));
        deletes.ShouldBe(1);
        old.Count(System.IO.File.Exists).ShouldBe(2);
        logs.Lines.ShouldContain(l => l.Level == LogLevel.Information && l.Message.Contains("stopped early", StringComparison.Ordinal));
    }

    /// <summary>
    /// 025 review r2 m2: the marker is moved into place whole; this instance's temporary file is gone after the start. A pass deletes
    /// the temporary markers of this deployment last written before the horizon, keeps a recent one, and never takes one for a marker.
    /// </summary>
    [Fact]
    public async Task The_marker_is_written_through_a_temporary_file_and_stale_temporary_markers_are_deleted()
    {
        Directory.CreateDirectory(Dir);
        var stale = Path.Combine(Dir, ".g.e.deployment.inst-old.tmp");
        var recent = Path.Combine(Dir, ".g.e.deployment.inst-new.tmp");
        var otherDeployment = Path.Combine(Dir, ".g.uat.deployment.inst-old.tmp");
        foreach (var path in new[] { stale, recent, otherDeployment })
        {
            await System.IO.File.WriteAllTextAsync(path, string.Empty);
            System.IO.File.SetLastWriteTimeUtc(path, new DateTime(2026, 10, 1, 0, 0, 0, DateTimeKind.Utc));
        }

        System.IO.File.SetLastWriteTimeUtc(recent, new DateTime(2026, 10, 29, 0, 0, 0, DateTimeKind.Utc));
        var old = File("login", "20261020", "inst-2");
        await System.IO.File.WriteAllTextAsync(old, "{}\n");

        var logs = new CapturingLoggerFactory();
        using var sink = await StartedAsync(retainDays: 3, logs: logs);

        ObservedHost.ReadShared(Path.Combine(Dir, ".g.e.deployment")).ShouldBe("gameId=g\nenvironmentId=e\n");
        System.IO.File.Exists(Path.Combine(Dir, ".g.e.deployment.inst-1.tmp")).ShouldBeFalse();
        System.IO.File.Exists(stale).ShouldBeFalse();
        System.IO.File.Exists(recent).ShouldBeTrue();
        System.IO.File.Exists(otherDeployment).ShouldBeTrue();
        System.IO.File.Exists(old).ShouldBeFalse();
        logs.Lines.ShouldNotContain(l => l.Level >= LogLevel.Warning);
    }

    /// <summary>
    /// 025 review r2 m2: an empty marker of this deployment's own name (an older build failed between creating and writing it) is
    /// repaired at start instead of stopping retention forever; a marker with content is never rewritten (see the sanitize test).
    /// </summary>
    [Fact]
    public async Task An_empty_own_marker_left_by_an_older_build_is_repaired_and_retention_runs()
    {
        Directory.CreateDirectory(Dir);
        var marker = Path.Combine(Dir, ".g.e.deployment");
        await System.IO.File.WriteAllTextAsync(marker, string.Empty);
        var old = File("login", "20261020", "inst-2");
        await System.IO.File.WriteAllTextAsync(old, "{}\n");

        var logs = new CapturingLoggerFactory();
        using var sink = await StartedAsync(retainDays: 3, logs: logs);

        ObservedHost.ReadShared(marker).ShouldBe("gameId=g\nenvironmentId=e\n");
        System.IO.File.Exists(old).ShouldBeFalse();
        System.IO.File.Exists(Path.Combine(Dir, ".g.e.deployment.inst-1.tmp")).ShouldBeFalse();
        logs.Lines.ShouldNotContain(l => l.Level >= LogLevel.Warning);
    }

    /// <summary>
    /// 025 review r2 n1: on Linux another instance's retention may unlink the lock file between our open and our lock. Staged through
    /// the open seam (the first open's file is deleted under it): the sink sees the path gone and takes the lock on a new file.
    /// </summary>
    [Fact]
    public async Task A_lock_file_deleted_while_being_taken_is_taken_again()
    {
        var sink = Sink();
        var opens = 0;
        sink.OpenLockFile = path =>
        {
            if (++opens == 1)
            {
                var unlinked = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Delete);
                System.IO.File.Delete(path);
                return unlinked;
            }

            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        };

        await sink.StartingAsync(CancellationToken.None);

        opens.ShouldBe(2);
        var lockPath = Path.Combine(Dir, ".g-inst-1.lock");
        Should.Throw<IOException>(() => new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite).Dispose());
        await WriteAsync(sink, Record("login", 1));
        sink.Dispose();
        ObservedHost.ReadShared(lockPath).ShouldBe("inst-1\n");
        Parsed(File("login", "20261030")).ShouldBe([1]);
    }

    /// <summary>025 review r2 n1: a lock file deleted again under the second open fails startup with its own line, holding nothing.</summary>
    [Fact]
    public async Task A_lock_file_deleted_twice_while_being_taken_fails_startup()
    {
        var sink = Sink();
        sink.OpenLockFile = path =>
        {
            var unlinked = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Delete);
            System.IO.File.Delete(path);
            return unlinked;
        };

        var ex = await Should.ThrowAsync<GameServerStartupException>(() => sink.StartingAsync(CancellationToken.None));

        ex.Message.ShouldContain(".g-inst-1.lock");
        ex.Message.ShouldContain("deleted twice");
        System.IO.File.Exists(Path.Combine(Dir, ".g-inst-1.lock")).ShouldBeFalse();
    }
}
