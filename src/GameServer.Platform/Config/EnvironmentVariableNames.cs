using System.Text.RegularExpressions;

namespace GameServer.Platform.Config;

/// <summary>
/// The one naming rule of the environment variables the framework reads: the configuration key with every <c>:</c> written as
/// <c>_</c>, in upper case (<c>Couchbase:KvTimeoutMs</c> → <c>COUCHBASE_KVTIMEOUTMS</c>). Words inside one key segment are not
/// split, and a segment that itself contains <c>_</c> has no variable name. The .NET form with a double underscore between the
/// segments (any letter case) is the old name: it still binds, and the host warns about each one at startup.
/// </summary>
public static partial class EnvironmentVariableNames
{
    private const char KeyDelimiter = ':';
    private const char Separator = '_';
    private const string OldSeparator = "__";

    /// <summary>The environment variable of configuration key <paramref name="key"/>.</summary>
    public static string ForKey(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return key.Replace(KeyDelimiter, Separator).ToUpperInvariant();
    }

    /// <summary>
    /// The configuration key of <paramref name="variable"/> when the name follows the rule (upper-case letters and digits, segments
    /// joined by single underscores, at least two segments): every <c>_</c> becomes <c>:</c>. Keys are matched without letter case,
    /// so the result binds the mixed-case option property.
    /// </summary>
    public static bool TryGetKey(string variable, out string key)
    {
        ArgumentNullException.ThrowIfNull(variable);
        if (!UppercaseName().IsMatch(variable))
        {
            key = string.Empty;
            return false;
        }

        key = variable.Replace(Separator, KeyDelimiter);
        return true;
    }

    /// <summary>
    /// The name that replaces <paramref name="variable"/> when it has the old form (letters and digits, segments joined by double
    /// underscores); false for every other name, and for an old name whose replacement would not follow the rule.
    /// </summary>
    public static bool TryGetReplacement(string variable, out string replacement)
    {
        ArgumentNullException.ThrowIfNull(variable);
        if (OldName().IsMatch(variable))
        {
            replacement = variable.Replace(OldSeparator, Separator.ToString(), StringComparison.Ordinal).ToUpperInvariant();
            if (UppercaseName().IsMatch(replacement))
            {
                return true;
            }
        }

        replacement = string.Empty;
        return false;
    }

    /// <summary>
    /// One startup warning per variable of <paramref name="variables"/> that has the old form, in name order. A warning carries
    /// names only: many of these variables hold secrets. When the replacement name is set too, the warning says the old variable is
    /// ignored.
    /// </summary>
    public static IReadOnlyList<string> OldNameWarnings(IEnumerable<string> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        return OldNameWarnings(variables.Select(variable => KeyValuePair.Create(variable, (string?)null)), compareValues: false);
    }

    /// <summary>
    /// <see cref="OldNameWarnings(IEnumerable{string})"/> for variables with their values: when an old name and its replacement are
    /// both set and hold different values, the warning says so. The values are compared, never printed.
    /// </summary>
    public static IReadOnlyList<string> OldNameWarnings(IEnumerable<KeyValuePair<string, string?>> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        return OldNameWarnings(variables, compareValues: true);
    }

    private static List<string> OldNameWarnings(IEnumerable<KeyValuePair<string, string?>> variables, bool compareValues)
    {
        var values = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (var (name, value) in variables)
        {
            values.TryAdd(name, value);
        }

        var warnings = new List<string>();
        foreach (var variable in values.Keys.Order(StringComparer.Ordinal))
        {
            if (!TryGetReplacement(variable, out var replacement))
            {
                continue;
            }

            if (!values.TryGetValue(replacement, out var winner))
            {
                warnings.Add(
                    $"[configuration] environment variable {variable} uses the old name form (double underscore). Fix: rename it to " +
                    $"{replacement}; the old name still works, and {replacement} wins when both are set.");
                continue;
            }

            var differ = compareValues && !string.Equals(values[variable], winner, StringComparison.Ordinal);
            warnings.Add(
                $"[configuration] environment variable {variable} uses the old name form (double underscore) and is IGNORED: " +
                $"{replacement} is set too and wins" +
                (differ ? ", and the two variables hold different values" : string.Empty) +
                $". Fix: remove {variable}" +
                (differ ? $" after checking that {replacement} holds the value this deployment needs." : "."));
        }

        return warnings;
    }

    [GeneratedRegex(@"^[A-Z][A-Z0-9]*(_[A-Z0-9]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex UppercaseName();

    [GeneratedRegex(@"^[A-Za-z0-9]+(__[A-Za-z0-9]+)+\z", RegexOptions.CultureInvariant)]
    private static partial Regex OldName();
}
