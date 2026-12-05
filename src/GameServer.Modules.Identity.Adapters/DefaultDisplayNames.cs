using Microsoft.Extensions.Logging;

namespace GameServer.Modules.Identity;

/// <summary>
/// Checks the game's <see cref="IDefaultDisplayName"/> for a login (slice 028 FR-071, FR-072): the normalized name to store, or null.
/// A rejected default is counted every time and logged once per process, naming the provider type and never the name.
/// </summary>
public sealed class DefaultDisplayNames(IDefaultDisplayName source, IDisplayNamePolicy policy, IdentityMetrics metrics, ILogger<DefaultDisplayNames> logger)
{
    private int _logged;

    /// <summary>The name to store for <paramref name="playerId"/>, or null when there is no default or it is rejected.</summary>
    public string? For(string playerId)
    {
        string? proposed;
        string? failure = null;
        try
        {
            proposed = source.For(playerId);
        }
        catch (Exception ex)
        {
            proposed = null;
            failure = $"threw {ex.GetType().Name}";
        }

        if (proposed is { Length: 0 })
        {
            return null;
        }

        var normalized = DisplayNameRules.Normalize(proposed);
        if (normalized is not null && policy.IsAllowed(DisplayNameRules.ForPolicy(normalized)))
        {
            return normalized;
        }

        failure ??= proposed is null ? "returned null" : normalized is null ? "returned a value that is not a valid display name" : "returned a name IDisplayNamePolicy refuses";
        metrics.DefaultDisplayNameRejected();
        if (Interlocked.Exchange(ref _logged, 1) == 0)
        {
            logger.LogError(
                "Default display name provider {Provider} {Problem}; accounts without a name keep an empty one (logged once). Fix: return a name " +
                "that passes DisplayNameRules and IDisplayNamePolicy, or an empty string for no default (slice 028 FR-072).",
                source.GetType().FullName,
                failure);
        }

        return null;
    }
}
