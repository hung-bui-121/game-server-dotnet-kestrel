using System.Collections;
using GameServer.Platform.Config;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Configuration.EnvironmentVariables;

namespace GameServer.Platform.Web.Hosting;

/// <summary>
/// Configuration source of the environment variables named by the framework's rule (<see cref="EnvironmentVariableNames"/>):
/// <c>COUCHBASE_KVTIMEOUTMS</c> gives the key <c>COUCHBASE:KVTIMEOUTMS</c>, which binds <c>Couchbase:KvTimeoutMs</c> because
/// configuration keys ignore letter case. Every variable that follows the rule is mapped, as the .NET provider maps every
/// variable; a key nothing binds is ignored. The variables are read once, when the source is created. A variable a host reads as a
/// root key of its own name (<c>configuration["MY_SECRET_JSON"]</c>) is excluded from the mapping with <see cref="Exclude"/>, so it
/// never also sets <c>My:Secret:Json</c>; the .NET provider still supplies the root key.
/// </summary>
public sealed class UppercaseEnvironmentVariablesSource : IConfigurationSource
{
    private readonly KeyValuePair<string, string?>[] _variables;
    private readonly Lock _gate = new();

    /// <summary>Names not mapped; root keys ignore letter case, so the names do too. Guarded by <see cref="_gate"/>.</summary>
    private readonly HashSet<string> _excluded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The providers built from this source (one per configuration); guarded by <see cref="_gate"/>.</summary>
    private readonly List<UppercaseEnvironmentVariablesProvider> _providers = [];

    /// <summary>The variables of this process.</summary>
    public UppercaseEnvironmentVariablesSource()
        : this(ProcessVariables())
    {
    }

    /// <summary>The given variables instead of the process environment (tests, tools that describe another process).</summary>
    public UppercaseEnvironmentVariablesSource(IEnumerable<KeyValuePair<string, string?>> variables)
    {
        ArgumentNullException.ThrowIfNull(variables);
        _variables = [.. variables];
    }

    /// <summary>The name of every variable the source was created with, mapped or not. Values are not exposed.</summary>
    public IReadOnlyList<string> Names => [.. _variables.Select(variable => variable.Key)];

    /// <summary>The names excluded from the mapping so far, in name order.</summary>
    public IReadOnlyList<string> ExcludedNames
    {
        get
        {
            lock (_gate)
            {
                return [.. _excluded.Order(StringComparer.Ordinal)];
            }
        }
    }

    /// <summary>
    /// Stops mapping the variables named <paramref name="names"/> (letter case ignored) to hierarchical keys: each keeps meaning only
    /// the root key of its own name. Takes effect at once, also for a configuration that already loaded this source (its provider is
    /// reloaded). A name that is no variable, or does not follow the rule, changes nothing.
    /// </summary>
    public void Exclude(params string[] names)
    {
        ArgumentNullException.ThrowIfNull(names);
        UppercaseEnvironmentVariablesProvider[] providers;
        lock (_gate)
        {
            var changed = false;
            foreach (var name in names)
            {
                ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(names));
                changed |= _excluded.Add(name);
            }

            if (!changed)
            {
                return;
            }

            providers = [.. _providers];
        }

        foreach (var provider in providers)
        {
            provider.Reload();
        }
    }

    public IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        var provider = new UppercaseEnvironmentVariablesProvider(this);
        lock (_gate)
        {
            _providers.Add(provider);
        }

        return provider;
    }

    /// <summary>
    /// The startup warnings about the variables with the old double-underscore names
    /// (<see cref="EnvironmentVariableNames.OldNameWarnings(IEnumerable{KeyValuePair{string, string}})"/>): names only. A name of the
    /// rule that is excluded from the mapping does not count as the replacement that is set.
    /// </summary>
    public IReadOnlyList<string> OldNameWarnings() => EnvironmentVariableNames.OldNameWarnings(_variables.Where(variable => !IsExcluded(variable.Key)));

    /// <summary>The mapped keys of the variables that follow the rule and are not excluded.</summary>
    internal Dictionary<string, string?> MappedKeys()
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        lock (_gate)
        {
            foreach (var (name, value) in _variables)
            {
                if (!_excluded.Contains(name) && EnvironmentVariableNames.TryGetKey(name, out var key))
                {
                    data[key] = value;
                }
            }
        }

        return data;
    }

    private bool IsExcluded(string name)
    {
        lock (_gate)
        {
            return _excluded.Contains(name);
        }
    }

    private static IEnumerable<KeyValuePair<string, string?>> ProcessVariables() =>
        Environment.GetEnvironmentVariables().Cast<DictionaryEntry>().Select(entry => KeyValuePair.Create((string)entry.Key, (string?)entry.Value));
}

/// <summary>
/// The provider of <see cref="UppercaseEnvironmentVariablesSource"/>. Public so a host that asks each provider of its configuration
/// (<c>configuration.Providers</c>, <c>TryGet</c>) can tell this one from the .NET environment provider and the settings files.
/// </summary>
public sealed class UppercaseEnvironmentVariablesProvider : ConfigurationProvider
{
    private readonly UppercaseEnvironmentVariablesSource _source;

    internal UppercaseEnvironmentVariablesProvider(UppercaseEnvironmentVariablesSource source) => _source = source;

    /// <summary>The source this provider was built from.</summary>
    public UppercaseEnvironmentVariablesSource Source => _source;

    public override void Load() => Data = _source.MappedKeys();

    /// <summary>Loads again after the exclusions of the source changed and tells the configuration.</summary>
    internal void Reload()
    {
        Load();
        OnReload();
    }
}

/// <summary>
/// A module that reads root configuration keys whose names the host chose (an alias such as
/// <c>IAP_GOOGLE_SERVICEACCOUNTJSONBASE64</c>). <c>GameServerBuilder.AddModule</c> excludes each from the environment-variable
/// mapping (<see cref="UppercaseEnvironmentVariablesSource.Exclude"/>), so a key that is itself a variable name of the rule keeps
/// meaning only itself.
/// </summary>
public interface IRootConfigurationKeysModule
{
    /// <summary>The root keys (no <c>:</c>) the module reads; keys with a <c>:</c> may be listed and change nothing.</summary>
    IReadOnlyCollection<string> RootConfigurationKeys { get; }
}

public static class UppercaseEnvironmentVariablesExtensions
{
    /// <summary>
    /// Adds <see cref="UppercaseEnvironmentVariablesSource"/> directly after the last .NET environment-variables source, so the
    /// order stays: settings files, variables with the old double-underscore names, variables named by the rule, command line.
    /// <c>AddGameServer</c> calls it before it binds anything; a host that reads configuration earlier calls it first. Returns the
    /// source already present when there is one (never added twice), and null when the configuration has no environment-variables
    /// source: a host that removed environment configuration keeps it removed.
    /// </summary>
    public static UppercaseEnvironmentVariablesSource? AddUppercaseEnvironmentVariables(this IConfigurationBuilder configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return configuration.Sources.OfType<UppercaseEnvironmentVariablesSource>().FirstOrDefault()
            ?? configuration.AddUppercaseEnvironmentVariables(new UppercaseEnvironmentVariablesSource());
    }

    /// <summary>
    /// <see cref="AddUppercaseEnvironmentVariables(IConfigurationBuilder)"/> with a given source (injected variables): the same
    /// place, and the source already present wins here too.
    /// </summary>
    public static UppercaseEnvironmentVariablesSource? AddUppercaseEnvironmentVariables(
        this IConfigurationBuilder configuration, UppercaseEnvironmentVariablesSource source)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(source);
        var sources = configuration.Sources;
        if (sources.OfType<UppercaseEnvironmentVariablesSource>().FirstOrDefault() is { } present)
        {
            return present;
        }

        for (var index = sources.Count - 1; index >= 0; index--)
        {
            if (sources[index] is EnvironmentVariablesConfigurationSource)
            {
                sources.Insert(index + 1, source);
                return source;
            }
        }

        return null;
    }

    /// <summary>
    /// Excludes the variables named <paramref name="names"/> from the mapping of <see cref="UppercaseEnvironmentVariablesSource"/>
    /// (<see cref="UppercaseEnvironmentVariablesSource.Exclude"/>): a host that reads a root configuration key whose name is itself
    /// upper case with single underscores (<c>configuration["MY_SECRET_JSON"]</c>) calls it once, before or after
    /// <c>AddGameServer</c>, so the variable never also sets <c>My:Secret:Json</c>. The source is added first when it is not there
    /// yet; a configuration without environment variables has nothing to exclude.
    /// </summary>
    public static TConfiguration ExcludeFromEnvironmentVariableMapping<TConfiguration>(this TConfiguration configuration, params string[] names)
        where TConfiguration : IConfigurationBuilder
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(names);
        configuration.AddUppercaseEnvironmentVariables()?.Exclude(names);
        return configuration;
    }
}

/// <summary>
/// The startup warnings about environment variables with the old double-underscore names, computed once by <c>AddGameServer</c>
/// from the variable names (never the values) and printed by every mode that prints startup warnings. Resolved after the host
/// is built, so the exclusions the host and its modules made are known.
/// </summary>
internal sealed record OldEnvironmentVariableWarnings(IReadOnlyList<string> Lines);
