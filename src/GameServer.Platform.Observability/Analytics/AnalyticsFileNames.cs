using System.Globalization;

namespace GameServer.Platform.Observability.Analytics;

/// <summary>
/// File names of the analytics sink (R9, data-model §6): <c>{gameId}-{instanceId}-{event}-{yyyyMMdd}.jsonl</c> and the lock
/// <c>.{gameId}-{instanceId}.lock</c>, game and instance sanitized like the log file name. Names are parsed from the right:
/// event names never contain <c>-</c>, instance ids may.
/// </summary>
public sealed class AnalyticsFileNames
{
    public const string Extension = ".jsonl";

    /// <summary>Extension of the deployment marker <c>.{gameId}.{environmentId}.deployment</c> (025 review r1 M1).</summary>
    public const string DeploymentMarkerExtension = ".deployment";

    private const string DateFormat = "yyyyMMdd";

    public AnalyticsFileNames(string gameId, string instanceId)
    {
        GamePrefix = ObservabilityExtensions.Sanitize(gameId) + "-";
        Prefix = GamePrefix + ObservabilityExtensions.Sanitize(instanceId) + "-";
        LockFile = "." + Prefix[..^1] + ".lock";
    }

    /// <summary>
    /// <c>{gameId}-</c> (sanitized): every data file of this game, whatever its instance, starts with it (slice 025, FG-064 d). So do
    /// the files of a game whose id extends this one after a <c>-</c> (<c>x</c> and <c>x-y</c>): the name cannot tell game <c>x</c>
    /// with instance <c>y-pod1</c> from game <c>x-y</c> with instance <c>pod1</c>, nor beta from uat of one game. Retention therefore
    /// runs only while the directory holds no <see cref="DeploymentMarkerFile"/> of another deployment (025 review r1 M1).
    /// </summary>
    public string GamePrefix { get; }

    /// <summary><c>{gameId}-{instanceId}-</c> (sanitized): every own data file starts with it.</summary>
    public string Prefix { get; }

    /// <summary><c>.{gameId}-{instanceId}.lock</c>.</summary>
    public string LockFile { get; }

    /// <summary><c>.{gameId}-</c> (sanitized): every lock file of this game, whatever its instance, starts with it.</summary>
    public string GameLockPrefix => "." + GamePrefix;

    /// <summary>
    /// <c>.{gameId}.{environmentId}.deployment</c>, sanitized like the data file names: written by every sink of the deployment at
    /// start; a marker of another deployment in the directory stops retention (025 review r1 M1, one analytics directory per deployment).
    /// </summary>
    public static string DeploymentMarkerFile(string gameId, string environmentId) =>
        "." + ObservabilityExtensions.Sanitize(gameId) + "." + ObservabilityExtensions.Sanitize(environmentId) + DeploymentMarkerExtension;

    public string DataFile(string eventName, DateOnly utcDay) =>
        Prefix + eventName + "-" + utcDay.ToString(DateFormat, CultureInfo.InvariantCulture) + Extension;

    /// <summary>
    /// Parses a data file name from the right into its parts (any instance); false for anything else.
    /// <paramref name="owner"/> is <c>{gameId}-{instanceId}</c>.
    /// </summary>
    public static bool TryParse(string fileName, out string owner, out string eventName, out DateOnly utcDay)
    {
        owner = eventName = string.Empty;
        utcDay = default;
        if (!fileName.EndsWith(Extension, StringComparison.Ordinal))
        {
            return false;
        }

        var stem = fileName[..^Extension.Length];
        var dateDash = stem.LastIndexOf('-');
        if (dateDash <= 0 || !DateOnly.TryParseExact(stem[(dateDash + 1)..], DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out utcDay))
        {
            return false;
        }

        var eventDash = stem.LastIndexOf('-', dateDash - 1);
        if (eventDash <= 0)
        {
            return false;
        }

        eventName = stem[(eventDash + 1)..dateDash];
        owner = stem[..eventDash];
        return GameServer.Analytics.AnalyticsEventType.IsValidName(eventName) && owner.Contains('-', StringComparison.Ordinal);
    }

    /// <summary>
    /// True when <paramref name="fileName"/> is a data file of this game, of any instance (its owner starts with
    /// <see cref="GamePrefix"/>); gives its UTC day. Lock files and other names are never data files.
    /// </summary>
    public bool IsGameDataFile(string fileName, out DateOnly utcDay) =>
        TryParse(fileName, out var owner, out _, out utcDay) && owner.Length > GamePrefix.Length && owner.StartsWith(GamePrefix, StringComparison.Ordinal);

    /// <summary>True when <paramref name="fileName"/> is a data file of this game and instance; gives its UTC day.</summary>
    public bool IsOwnDataFile(string fileName, out DateOnly utcDay) =>
        TryParse(fileName, out var owner, out _, out utcDay) && owner + "-" == Prefix;
}
