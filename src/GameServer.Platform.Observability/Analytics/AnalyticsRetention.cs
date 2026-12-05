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
/// </summary>
internal sealed class AnalyticsRetention
{
    private const string DayFormat = "yyyy-MM-dd";

    private readonly string _directoryPath;
    private readonly AnalyticsFileNames _names;
    private readonly string _markerContent;
    private readonly int? _retainDays;
    private readonly ILogger _logger;

    public AnalyticsRetention(string directoryPath, AnalyticsFileNames names, string gameId, string environmentId, int? retainDays, ILogger logger)
    {
        _directoryPath = directoryPath;
        _names = names;
        _retainDays = retainDays;
        _logger = logger;
        MarkerFile = AnalyticsFileNames.DeploymentMarkerFile(gameId, environmentId);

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
    /// Creates this deployment's marker when it is missing. An existing marker is never rewritten: one with other content belongs to
    /// another deployment whose ids sanitize to the same name, and the pass then treats it as foreign. IO failures go to the caller.
    /// </summary>
    public void WriteMarker()
    {
        var path = Path.Combine(_directoryPath, MarkerFile);
        try
        {
            using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            stream.Write(Encoding.UTF8.GetBytes(_markerContent));
        }
        catch (IOException) when (File.Exists(path))
        {
            // Already written by an earlier start or another instance of this deployment: each pass compares its content.
        }
    }

    /// <summary>One retention pass for the UTC day <paramref name="today"/>; never throws for IO failures (they are logged).</summary>
    public void Run(DateOnly today)
    {
        if (_retainDays is not { } days)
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

        DeleteDeadLocks(oldest);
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
    /// held here fails its start once (the lock line) and is restarted by its orchestrator.
    /// </summary>
    private void DeleteDeadLocks(DateOnly oldest)
    {
        var deleted = 0;
        try
        {
            foreach (var path in Directory.EnumerateFiles(_directoryPath, _names.GameLockPrefix + "*.lock"))
            {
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

    private static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }
}
