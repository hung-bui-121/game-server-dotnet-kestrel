using GameServer.Modules.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.TestKit;

/// <summary>
/// Login pauses for race tests of a test host (slice 028 FR-084): run something between two steps of every login until the returned
/// handle is disposed. One pause of each kind at a time per host; disposing clears it.
/// </summary>
public static class IdentityTestSeams
{
    /// <summary>
    /// Awaits <paramref name="pause"/> (with the player id) after the login read the identity mapping and before it reads and writes the
    /// profile: e.g. commit a take-over, a purge or a ban in between.
    /// </summary>
    public static IDisposable PauseAfterMappingRead(IServiceProvider services, Func<string, Task> pause)
    {
        ArgumentNullException.ThrowIfNull(pause);
        var completion = Completion(services);
        if (completion.AfterMappingRead is not null)
        {
            throw new InvalidOperationException("A pause after the mapping read is already set on this host; dispose it first.");
        }

        completion.AfterMappingRead = pause;
        return new Seam(() => completion.AfterMappingRead = null);
    }

    /// <summary>
    /// Awaits <paramref name="pause"/> (with the player id) after the login's profile transaction committed and before the session is
    /// written: an exception thrown there fails the login after its commit.
    /// </summary>
    public static IDisposable PauseAfterProfileWritten(IServiceProvider services, Func<string, Task> pause)
    {
        ArgumentNullException.ThrowIfNull(pause);
        var completion = Completion(services);
        if (completion.AfterProfileWritten is not null)
        {
            throw new InvalidOperationException("A pause after the profile write is already set on this host; dispose it first.");
        }

        completion.AfterProfileWritten = pause;
        return new Seam(() => completion.AfterProfileWritten = null);
    }

    private static LoginCompletion Completion(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        return services.GetService<LoginCompletion>()
            ?? throw new InvalidOperationException("The host has no identity module: register IdentityModule to pause its logins.");
    }

    private sealed class Seam(Action clear) : IDisposable
    {
        private Action? _clear = clear;

        public void Dispose() => Interlocked.Exchange(ref _clear, null)?.Invoke();
    }
}
