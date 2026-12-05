using System.Globalization;
using GameServer.Platform.Analytics;
using GameServer.Time;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Observability.Analytics;

/// <summary>
/// Default analytics sink (owner Q8, R9): one append-only JSONL file per instance, event type and UTC day of the server
/// clock (FR-022, FR-023), guarded by a per-instance lock file (FR-025). Lifecycle ([VERIFY] V3): the directory and lock
/// are taken in <see cref="StartingAsync"/>, before any hosted service starts and before the server listens; handles are
/// closed in <see cref="StoppedAsync"/>, after the pipeline drained. Inactive analytics: no directory, lock or file. With a retention,
/// start and each UTC day change delete the old files of every instance of the game (slice 025): one directory per deployment.
/// </summary>
public sealed class AnalyticsFileSink : IAnalyticsSink, IHostedLifecycleService, IDisposable
{
    private const byte NewLine = (byte)'\n';

    private readonly AnalyticsFileNames _names;
    private readonly string _instanceId;
    private readonly int? _retainDays;
    private readonly IClock _clock;
    private readonly ILogger<AnalyticsFileSink> _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, FileStream> _handles = new(StringComparer.Ordinal);
    private FileStream? _lock;
    private DateOnly _day;

    /// <param name="directoryPath">Absolute directory (<c>GameServer:Analytics:Directory</c> resolved against the content root).</param>
    /// <param name="gameId">Deployment game id.</param>
    /// <param name="instanceId">Resolved <c>Observability:InstanceId</c> (→ HOSTNAME → machine name).</param>
    /// <param name="isActive">False: the sink does nothing at all (US5-2).</param>
    /// <param name="retainDays">Optional retention, in UTC days, of the files of every instance of this game in the directory (slice 025).</param>
    public AnalyticsFileSink(string directoryPath, string gameId, string instanceId, bool isActive, int? retainDays, IClock clock, ILogger<AnalyticsFileSink> logger)
    {
        DirectoryPath = directoryPath;
        _names = new AnalyticsFileNames(gameId, instanceId);
        _instanceId = instanceId;
        IsActive = isActive;
        _retainDays = retainDays;
        _clock = clock;
        _logger = logger;
    }

    public string Name => "file";

    /// <summary>Absolute analytics directory.</summary>
    public string DirectoryPath { get; }

    public bool IsActive { get; }

    public AnalyticsFileNames Names => _names;

    /// <summary>Deletes one file of a retention pass. A seam so tests can make a deletion fail on any OS.</summary>
    internal Action<string> DeleteFile { get; set; } = File.Delete;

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
                ApplyRetention();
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

    public Task StoppedAsync(CancellationToken cancellationToken)
    {
        Close();
        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public void Dispose() => Close();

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
                _lock = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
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

            _day = DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime);
            ApplyRetention();
        }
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
    /// Deletes the data files of <b>every</b> instance of this game whose UTC day is more than <c>RetainLocalDays</c> before today
    /// (slice 025, FG-064 d: a replaced pod's files are cleaned by the pods that remain). Lock files and other names are kept. A file
    /// that cannot be deleted is skipped: the pass goes on, logs one Warning, and the next pass (next UTC day) tries again.
    /// </summary>
    private void ApplyRetention()
    {
        if (_retainDays is not { } days)
        {
            return;
        }

        var oldest = _day.AddDays(-days);
        var deleted = 0;
        var ofOthers = 0;
        var failed = 0;
        Exception? firstFailure = null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(DirectoryPath, _names.GamePrefix + "*" + AnalyticsFileNames.Extension))
            {
                var fileName = Path.GetFileName(path);
                if (!_names.IsGameDataFile(fileName, out var fileDay) || fileDay >= oldest)
                {
                    continue;
                }

                try
                {
                    DeleteFile(path);
                    deleted++;
                    if (!fileName.StartsWith(_names.Prefix, StringComparison.Ordinal))
                    {
                        ofOthers++;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    failed++;
                    firstFailure ??= ex;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The directory itself could not be listed: counted as one failure of this pass.
            failed++;
            firstFailure ??= ex;
        }

        if (deleted > 0)
        {
            _logger.LogInformation(
                "Analytics retention deleted {Deleted} file(s) older than {Oldest} in {Directory}, {OfOthers} of other instances.",
                deleted,
                oldest.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DirectoryPath,
                ofOthers);
        }

        if (failed > 0)
        {
            _logger.LogWarning(
                firstFailure,
                "Analytics retention could not delete {Failed} file(s) in {Directory}; the next pass (next UTC day) tries again.",
                failed,
                DirectoryPath);
        }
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
