using System.Globalization;
using System.Text;
using GameServer.Platform.Analytics;
using GameServer.Time;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Observability.Analytics;

/// <summary>
/// Default analytics sink (owner Q8, R9): one append-only JSONL file per instance, event type and UTC day of the server
/// clock (FR-022, FR-023), guarded by a per-instance lock file (FR-025). Lifecycle ([VERIFY] V3): the directory and lock
/// are taken in <see cref="StartingAsync"/>, before any hosted service starts and before the server listens; handles are
/// closed in <see cref="StoppedAsync"/>, after the pipeline drained. Inactive analytics: no directory, lock or file. At start the sink
/// also writes the deployment marker <c>.{gameId}.{environmentId}.deployment</c>. With a retention, start and each UTC day change run
/// a pass of <see cref="AnalyticsRetention"/> in the background, off the write lock (slice 025, review r1 M1, m1); the host's stop
/// ends a running pass at its next file (review r2 m1).
/// </summary>
public sealed class AnalyticsFileSink : IAnalyticsSink, IHostedLifecycleService, IDisposable
{
    private const byte NewLine = (byte)'\n';

    private readonly AnalyticsFileNames _names;
    private readonly string _instanceId;
    private readonly AnalyticsRetention _retention;
    private readonly IClock _clock;
    private readonly ILogger<AnalyticsFileSink> _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, FileStream> _handles = new(StringComparer.Ordinal);

    // Cancelled when the host starts stopping: a running retention pass stops at its next file (review r2 m1).
    private readonly CancellationTokenSource _stopping = new();
    private FileStream? _lock;
    private DateOnly _day;

    // 1 while a retention pass runs: a day change meanwhile starts none (the next day's pass covers it).
    private int _retentionRunning;
    private Task _retentionPass = Task.CompletedTask;

    /// <param name="directoryPath">Absolute directory (<c>GameServer:Analytics:Directory</c> resolved against the content root).</param>
    /// <param name="gameId">Deployment game id.</param>
    /// <param name="environmentId">Deployment environment id (names the deployment marker with <paramref name="gameId"/>).</param>
    /// <param name="instanceId">Resolved <c>Observability:InstanceId</c> (→ HOSTNAME → machine name).</param>
    /// <param name="isActive">False: the sink does nothing at all (US5-2).</param>
    /// <param name="retainDays">Optional retention, in UTC days, of the files of every instance of this game in the directory (slice 025).</param>
    public AnalyticsFileSink(
        string directoryPath, string gameId, string environmentId, string instanceId, bool isActive, int? retainDays, IClock clock, ILogger<AnalyticsFileSink> logger)
    {
        DirectoryPath = directoryPath;
        _names = new AnalyticsFileNames(gameId, instanceId);
        _instanceId = instanceId;
        IsActive = isActive;
        _clock = clock;
        _logger = logger;
        _retention = new AnalyticsRetention(directoryPath, _names, gameId, environmentId, instanceId, retainDays, logger);
    }

    public string Name => "file";

    /// <summary>Absolute analytics directory.</summary>
    public string DirectoryPath { get; }

    public bool IsActive { get; }

    public AnalyticsFileNames Names => _names;

    /// <summary><c>.{gameId}.{environmentId}.deployment</c> of this deployment.</summary>
    public string DeploymentMarkerFile => _retention.MarkerFile;

    /// <summary>Deletes one data file of a retention pass. A seam so tests can make a deletion fail or block on any OS.</summary>
    internal Action<string> DeleteFile
    {
        get => _retention.DeleteFile;
        set => _retention.DeleteFile = value;
    }

    /// <summary>The last retention pass started (completed when none ran); tests await it.</summary>
    internal Task RetentionPass => Volatile.Read(ref _retentionPass);

    /// <summary>Opens the lock file (<see cref="FileShare.None"/>). A seam so tests can stage the Linux unlink race of review r2 n1 on any OS.</summary>
    internal Func<string, FileStream> OpenLockFile { get; set; } =
        static path => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

    /// <summary>Flushes one file of a batch; <c>true</c> = to disk. A seam so tests can observe the per-file rule.</summary>
    internal Action<FileStream, bool> FlushFile { get; set; } = static (stream, flushToDisk) => stream.Flush(flushToDisk);

    /// <summary>Free bytes of the volume holding the directory; null when unknown.</summary>
    public long? FreeBytes() => DiskSpace.FreeBytes(DirectoryPath);

    public Task StartingAsync(CancellationToken cancellationToken)
    {
        if (IsActive)
        {
            Open();
        }

        return Task.CompletedTask;
    }

    public ValueTask WriteAsync(IReadOnlyList<AnalyticsRecord> batch, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(batch);
        lock (_gate)
        {
            if (_lock is null)
            {
                throw new InvalidOperationException("The analytics file sink is not started.");
            }

            // Monotonic UTC day per batch: an NTP step back across 00:00 UTC never reopens a closed day (FR-023).
            var today = DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime);
            if (today > _day)
            {
                CloseHandles();
                _day = today;
                StartRetention();
            }

            // File → whether it received an outbox (guaranteed) record in this batch.
            var touched = new Dictionary<FileStream, bool>();
            try
            {
                foreach (var record in batch)
                {
                    var stream = Handle(record.Event);
                    stream.Write(record.Json.Span);
                    stream.WriteByte(NewLine);
                    touched[stream] = touched.GetValueOrDefault(stream) | record.Guaranteed;
                }

                // Acks wait for this. A file holding an outbox delivery (payment, ledger, game events) goes to disk, so an
                // acknowledged record survives a node crash; a file holding only best-effort records (login) is only handed to
                // the OS (survives process death, not power loss), also when the batch holds outbox records for other files:
                // each disk flush costs a full fsync on the ack path (gate G9: 20-300 ms on a hard disk).
                foreach (var (stream, durable) in touched)
                {
                    FlushFile(stream, durable);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The next batch reopens the files and repairs a torn last line.
                CloseHandles();
                throw;
            }
        }

        return ValueTask.CompletedTask;
    }

    public async Task StoppedAsync(CancellationToken cancellationToken)
    {
        try
        {
            // A running retention pass ends with the host, not after it: StoppingAsync told it to stop at its next file. It never
            // faults (see StartRetention).
            await RetentionPass.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host's stop timed out while one deletion still blocks: the files close now, the pass ends after that deletion.
            _logger.LogWarning(
                "Analytics retention in {Directory} was still deleting a file when the host stop timed out; the analytics files are closed " +
                "without waiting, the pass ends after that deletion.",
                DirectoryPath);
        }
        finally
        {
            Close();
        }
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken)
    {
        _stopping.Cancel();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose()
    {
        Close();
        _stopping.Dispose();
    }

    private void Open()
    {
        lock (_gate)
        {
            if (_lock is not null)
            {
                return;
            }

            try
            {
                Directory.CreateDirectory(DirectoryPath);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                throw new GameServerStartupException(
                    $"[analytics] {AnalyticsOptions.DirectoryKey}: the directory '{DirectoryPath}' cannot be created ({ex.GetType().Name}: {ex.Message}). " +
                    "Fix: point it at a writable local or block volume.");
            }

            var lockPath = Path.Combine(DirectoryPath, _names.LockFile);
            try
            {
                // Single writer per (game, instance, directory): held for the process lifetime, released by the OS on a crash.
                _lock = OpenLock(lockPath);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new GameServerStartupException(
                    $"[analytics] {AnalyticsOptions.DirectoryKey}: the directory '{DirectoryPath}' is not writable ({ex.Message}). Fix: grant write access.");
            }
            catch (IOException ex)
            {
                throw new GameServerStartupException(
                    $"[analytics] the analytics directory '{DirectoryPath}' is already used by another process with instance id '{_instanceId}' " +
                    $"(lock {_names.LockFile}: {ex.Message}). Fix: give every process sharing the directory its own Observability:InstanceId.");
            }

            try
            {
                // The lock is rewritten at each start: its write time is the instance's last start, which tells retention a dead
                // instance's lock. The marker keeps another deployment's retention off this deployment's files.
                _lock.SetLength(0);
                _lock.Write(Encoding.UTF8.GetBytes(_instanceId + "\n"));
                _lock.Flush();
                _retention.WriteMarker();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _lock.Dispose();
                _lock = null;
                throw new GameServerStartupException(
                    $"[analytics] {AnalyticsOptions.DirectoryKey}: the lock {_names.LockFile} or the deployment marker {_retention.MarkerFile} cannot be " +
                    $"written in '{DirectoryPath}' ({ex.GetType().Name}: {ex.Message}). Fix: grant write access and free space on the volume.");
            }

            _day = DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime);
            StartRetention();
        }
    }

    /// <summary>
    /// Opens and holds the lock file. On Linux, retention of another instance may unlink this lock file (a dead instance's, last started
    /// before the horizon) between our open and our lock: we would then hold a lock on a file no longer in the directory, and the next
    /// process with this instance id would take a new one beside us. So when the path is gone after the open, the lock is taken once
    /// more: the file it creates has a fresh write time, which retention never deletes (review r2 n1). Windows refuses the open instead.
    /// </summary>
    private FileStream OpenLock(string lockPath)
    {
        var stream = OpenLockFile(lockPath);
        if (File.Exists(lockPath))
        {
            return stream;
        }

        stream.Dispose();
        stream = OpenLockFile(lockPath);
        if (File.Exists(lockPath))
        {
            return stream;
        }

        stream.Dispose();
        throw new GameServerStartupException(
            $"[analytics] the lock {_names.LockFile} in '{DirectoryPath}' was deleted twice while being taken. Fix: make sure only the " +
            "analytics retention of this deployment deletes files in the directory, then restart.");
    }

    private FileStream Handle(string eventName)
    {
        if (_handles.TryGetValue(eventName, out var stream))
        {
            return stream;
        }

        var path = Path.Combine(DirectoryPath, _names.DataFile(eventName, _day));
        stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Read);
        try
        {
            if (stream.Length > 0)
            {
                // A line cut by a crash stays one unparseable line: the next record starts on its own line (FR-024, SD2).
                stream.Seek(-1, SeekOrigin.End);
                if (stream.ReadByte() != NewLine)
                {
                    stream.WriteByte(NewLine);
                }
            }

            stream.Seek(0, SeekOrigin.End);
        }
        catch
        {
            stream.Dispose();
            throw;
        }

        _handles[eventName] = stream;
        return stream;
    }

    /// <summary>
    /// Runs a retention pass for <see cref="_day"/> in the background (review r1 m1: never under <see cref="_gate"/>). Safe beside the
    /// writes: a pass deletes only days before today − <c>RetainLocalDays</c> (≥ 1), never a file this sink holds open. Called under the gate.
    /// </summary>
    private void StartRetention()
    {
        if (!_retention.IsEnabled)
        {
            return;
        }

        var today = _day;
        var stopping = _stopping.Token;
        if (Interlocked.CompareExchange(ref _retentionRunning, 1, 0) != 0)
        {
            _logger.LogInformation(
                "Analytics retention for {Day} not started in {Directory}: the previous pass is still running; the next UTC day change runs one.",
                today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DirectoryPath);
            return;
        }

        Volatile.Write(ref _retentionPass, Task.Run(() =>
        {
            try
            {
                _retention.Run(today, stopping);
            }
            catch (Exception ex)
            {
                // Background boundary: Run logs IO failures itself; anything else is logged here and the next pass runs normally.
                _logger.LogError(ex, "Analytics retention failed in {Directory}; the next pass (next UTC day) tries again.", DirectoryPath);
            }
            finally
            {
                Volatile.Write(ref _retentionRunning, 0);
            }
        }));
    }

    private void CloseHandles()
    {
        foreach (var stream in _handles.Values)
        {
            try
            {
                stream.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Closing an analytics file failed in {Directory}.", DirectoryPath);
            }
        }

        _handles.Clear();
    }

    private void Close()
    {
        lock (_gate)
        {
            CloseHandles();
            _lock?.Dispose();
            _lock = null;
        }
    }
}
