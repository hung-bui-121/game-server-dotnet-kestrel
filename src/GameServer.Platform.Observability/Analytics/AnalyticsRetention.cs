using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Observability.Analytics;

/// <summary>
/// The deployment marker and the retention pass of <see cref="AnalyticsFileSink"/> (slice 025, FG-064 d; review r1 M1, m1).
/// <para>
/// A pass deletes the data files of <b>every</b> instance of the game whose UTC day is more than <c>RetainLocalDays</c> before
/// today, and the lock files of dead instances last started before that day. It runs only while the directory holds no deployment
/// marker of another deployment: the file names cannot tell game <c>x</c> from game <c>x-y</c>, nor beta from uat of one game, so a
/// shared directory stops retention (one Error per pass) instead of deleting another deployment's ledger or payment files.
/// </para>
/// <para>
/// The marker is written whole or not at all: to <c>{marker}.{instanceId}.tmp</c>, then moved onto its name (review r2 m2). A pass
/// stops at the next file once the host stops (review r2 m1).
/// </para>
/// </summary>
internal sealed class AnalyticsRetention
{
    private const string DayFormat = "yyyy-MM-dd";
    private const string TempExtension = ".tmp";

    private readonly string _directoryPath;
    private readonly AnalyticsFileNames _names;
    private readonly string _markerContent;
    private readonly string _markerTempFile;
    private readonly int? _retainDays;
    private readonly ILogger _logger;

    public AnalyticsRetention(
        string directoryPath, AnalyticsFileNames names, string gameId, string environmentId, string instanceId, int? retainDays, ILogger logger)
    {
        _directoryPath = directoryPath;
        _names = names;
        _retainDays = retainDays;
        _logger = logger;
        MarkerFile = AnalyticsFileNames.DeploymentMarkerFile(gameId, environmentId);

        // Per instance: the lock makes this sink the only writer of it. Ends in .tmp, so the *.deployment listing never sees it.
        _markerTempFile = MarkerFile + "." + ObservabilityExtensions.Sanitize(instanceId) + TempExtension;

        // The raw ids: two deployments whose ids sanitize to the same marker name still differ here.
        _markerContent = "gameId=" + gameId + "\nenvironmentId=" + environmentId + "\n";
    }

    /// <summary><c>.{gameId}.{environmentId}.deployment</c> of this deployment.</summary>
    public string MarkerFile { get; }

    /// <summary>True when a retention is configured.</summary>
    public bool IsEnabled => _retainDays is not null;

    /// <summary>Deletes one data file of a pass. A seam so tests can make a deletion fail or block on any OS.</summary>
    internal Action<string> DeleteFile { get; set; } = File.Delete;

    /// <summary>
    /// Creates this deployment's marker when it is missing, atomically: the content goes to <c>{marker}.{instanceId}.tmp</c>, which is
    /// then moved onto the marker name without overwriting, so no instance ever reads a half-written marker (review r2 m2). An existing
    /// marker is never rewritten: one with other content belongs to another deployment whose ids sanitize to the same name, and the
    /// pass then treats it as foreign. Only an empty one is replaced: no deployment writes that any more; an older build left it after
    /// a failed write. IO failures go to the caller; a leftover temporary file is deleted by a later pass.
    /// </summary>
    public void WriteMarker()
    {
        var path = Path.Combine(_directoryPath, MarkerFile);
        var temp = Path.Combine(_directoryPath, _markerTempFile);
        try
        {
            using (var stream = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.UTF8.GetBytes(_markerContent));
                stream.Flush(flushToDisk: true);
            }

            if (!TryMoveNew(temp, path) && new FileInfo(path).Length == 0)
            {
                File.Move(temp, path, overwrite: true);
            }
        }
        finally
        {
            DeleteQuietly(temp);
        }
    }

    /// <summary>
    /// One retention pass for the UTC day <paramref name="today"/>; never throws for IO failures (they are logged).
    /// <paramref name="stopping"/> (the host stops) ends it before the next file; what was deleted so far is still logged.
    /// </summary>
    public void Run(DateOnly today, CancellationToken stopping)
    {
        if (_retainDays is not { } days || stopping.IsCancellationRequested)
        {
            return;
        }

        var oldest = today.AddDays(-days);
        if (!MayDelete())
        {
            return;
        }

        var deleted = 0;
        var ofOthers = 0;
        var failed = 0;
        Exception? firstFailure = null;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_directoryPath, _names.GamePrefix + "*" + AnalyticsFileNames.Extension))
            {
                if (stopping.IsCancellationRequested)
                {
                    break;
                }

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
                oldest.ToString(DayFormat, CultureInfo.InvariantCulture),
                _directoryPath,
                ofOthers);
        }

        if (failed > 0)
        {
            _logger.LogWarning(
                firstFailure,
                "Analytics retention could not delete {Failed} file(s) in {Directory}; the next pass (next UTC day) tries again.",
                failed,
                _directoryPath);
        }

        DeleteDeadLocks(oldest, stopping);
        DeleteStaleMarkerTemps(oldest, stopping);
        if (stopping.IsCancellationRequested)
        {
            _logger.LogInformation("Analytics retention in {Directory} stopped early: the host is stopping; the next start runs a pass.", _directoryPath);
        }
    }

    /// <summary>
    /// False (one Error) when the directory holds a deployment marker of another deployment, or the markers cannot be read: the
    /// file names alone cannot tell this deployment's files from theirs.
    /// </summary>
    private bool MayDelete()
    {
        var foreign = new List<string>();
        try
        {
            foreach (var path in Directory.EnumerateFiles(_directoryPath, "*" + AnalyticsFileNames.DeploymentMarkerExtension))
            {
                var fileName = Path.GetFileName(path);
                if (!fileName.EndsWith(AnalyticsFileNames.DeploymentMarkerExtension, StringComparison.Ordinal))
                {
                    // Defensive: a pattern match through a Windows 8.3 short name; a temporary marker is never a marker.
                    continue;
                }

                if (!string.Equals(fileName, MarkerFile, StringComparison.Ordinal) || !string.Equals(ReadShared(path), _markerContent, StringComparison.Ordinal))
                {
                    foreign.Add(fileName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogError(
                ex,
                "Analytics retention skipped in {Directory}: the deployment markers (*{Extension}) cannot be read, so the files of this deployment " +
                "cannot be told from another's. The next pass (next UTC day) tries again.",
                _directoryPath,
                AnalyticsFileNames.DeploymentMarkerExtension);
            return false;
        }

        if (foreign.Count == 0)
        {
            return true;
        }

        foreign.Sort(StringComparer.Ordinal);
        _logger.LogError(
            "Analytics retention skipped in {Directory}: it holds the marker(s) {Markers} of another deployment besides {Marker}, and file " +
            "names cannot tell their files from this deployment's (game 'x' vs 'x-y', beta vs uat). Nothing is deleted while they share it. " +
            "Fix: one analytics directory per deployment — give each deployment (game and environment) its own GameServer:Analytics:Directory; " +
            "delete a marker only after its deployment is removed for good.",
            _directoryPath,
            string.Join(", ", foreign),
            MarkerFile);
        return false;
    }

    /// <summary>
    /// Deletes the lock file of every other instance of the game that was last started before <paramref name="oldest"/> and is not
    /// held: opened with <see cref="FileShare.None"/> and deleted on close, so a live holder keeps it. The sink rewrites its lock file at
    /// start, so the write time is the instance's last start; an instance that restarts with that id in the very instant the lock is
    /// held here fails its start once (the lock line) and is restarted by its orchestrator. On Linux the restarting instance may open
    /// the file just before it is unlinked here and lock it just after: the sink then sees its lock path gone and takes it again
    /// (review r2 n1, <c>AnalyticsFileSink.OpenLock</c>).
    /// </summary>
    private void DeleteDeadLocks(DateOnly oldest, CancellationToken stopping)
    {
        var deleted = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_directoryPath, _names.GameLockPrefix + "*.lock"))
            {
                if (stopping.IsCancellationRequested)
                {
                    break;
                }

                if (string.Equals(Path.GetFileName(path), _names.LockFile, StringComparison.Ordinal)
                    || DateOnly.FromDateTime(File.GetLastWriteTimeUtc(path)) >= oldest)
                {
                    continue;
                }

                try
                {
                    using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None, bufferSize: 0, FileOptions.DeleteOnClose))
                    {
                    }

                    deleted++;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Held by a live instance (or already gone): kept.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Analytics retention could not list the lock files in {Directory}; the next pass (next UTC day) tries again.", _directoryPath);
        }

        if (deleted > 0)
        {
            _logger.LogInformation(
                "Analytics retention deleted {Deleted} lock file(s) of instances last started before {Oldest} in {Directory}.",
                deleted,
                oldest.ToString(DayFormat, CultureInfo.InvariantCulture),
                _directoryPath);
        }
    }

    /// <summary>
    /// Deletes this deployment's temporary markers (<c>{marker}.*.tmp</c>) last written before <paramref name="oldest"/>: left by a
    /// start that failed between writing and moving one. A start in progress writes its own just before the move, so it is never that old.
    /// </summary>
    private void DeleteStaleMarkerTemps(DateOnly oldest, CancellationToken stopping)
    {
        try
        {
            foreach (var path in Directory.EnumerateFiles(_directoryPath, MarkerFile + ".*" + TempExtension))
            {
                if (stopping.IsCancellationRequested)
                {
                    break;
                }

                if (Path.GetFileName(path).EndsWith(TempExtension, StringComparison.Ordinal)
                    && DateOnly.FromDateTime(File.GetLastWriteTimeUtc(path)) < oldest)
                {
                    DeleteQuietly(path);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Analytics retention could not list the temporary markers in {Directory}; the next pass (next UTC day) tries again.", _directoryPath);
        }
    }

    /// <summary>Moves <paramref name="source"/> to <paramref name="destination"/>; false when the destination file already exists.</summary>
    private static bool TryMoveNew(string source, string destination)
    {
        try
        {
            File.Move(source, destination, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(destination))
        {
            return false;
        }
    }

    /// <summary>Deletes a temporary file; a failure only leaves it for a later pass.</summary>
    private static void DeleteQuietly(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept: DeleteStaleMarkerTemps removes it once it is older than the horizon.
        }
    }

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
