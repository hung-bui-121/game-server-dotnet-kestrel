using System.Security.Claims;
using GameServer.Actors;
using GameServer.Errors;
using GameServer.Platform.Limits;
using GameServer.Platform.Web.Auth;
using GameServer.Time;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace GameServer.Modules.Iap;

/// <summary>
/// The per-player budget of receipt verifications that call the store (<see cref="IapOptions.VerifyPerPlayerPerMinute"/>): such a
/// verification is an outbound request on the deployment's API quota, so one player's requests are counted before it. Entered by
/// <see cref="IapVerification"/> for a verifier whose <see cref="IStoreReceiptVerifier.CallsStore"/> is true (Google; not Apple's local
/// signature check, so a restore of many App Store purchases is never refused, and not the fake verifiers), on the framework's purchase
/// route and on every game route that verifies with the module's <see cref="IStoreReceiptVerifiers"/>: one budget per player for all of
/// them. Per instance (budget = limit × instances).
/// <para>
/// The player is the authenticated player of the current request (<see cref="IHttpContextAccessor"/>): the public helper takes no
/// player id, and a game route must be counted without a change. A call outside a player's request is not counted.
/// </para>
/// <para>
/// The limit of a minute is enforced in windows of <see cref="Window"/> with half of it (rounded up, at least 1): the
/// <c>retry_after_ms</c> of a refusal is the rest of the window, and the released Unity SDK waits by itself only up to its
/// <c>MaxRetryAfter</c> of 30 s (a longer delay makes it throw). An odd limit therefore serves one more per minute than its value.
/// </para>
/// </summary>
internal sealed class IapVerifyLimiter(IClock clock, IOptions<IapOptions> options, IHttpContextAccessor requests) : IStoreCallGate
{
    private const int MillisecondsPerSecond = 1000;
    private const int MinRetryAfterSeconds = 1;
    private const int WindowsPerMinute = 2;

    /// <summary>The longest <c>retry_after_ms</c> the released SDK still waits for (<c>GameServerClientOptions.MaxRetryAfter</c>).</summary>
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(30);

    private readonly FixedWindowCounter _perPlayer = new(clock, Window, PerWindow(options.Value.VerifyPerPlayerPerMinute));

    /// <summary>The budget of one <see cref="Window"/>: half of <paramref name="perMinute"/>, rounded up, at least 1.</summary>
    internal static int PerWindow(int perMinute) => Math.Max(1, (perMinute + WindowsPerMinute - 1) / WindowsPerMinute);

    /// <summary>Counts one store call for the player of the current request; without one (no request, or a GM's) nothing is counted.</summary>
    /// <exception cref="GameServerException"><c>RATE_LIMITED</c>, as <see cref="Enter(string)"/>.</exception>
    public void Enter()
    {
        var user = requests.HttpContext?.User;
        if (user is not null && ActorClaims.GetActorType(user) == ActorType.Player && user.FindFirstValue(ActorClaims.ActorId) is { Length: > 0 } playerId)
        {
            Enter(playerId);
        }
    }

    /// <summary>Counts one store call of <paramref name="playerId"/>.</summary>
    /// <exception cref="GameServerException">
    /// <c>RATE_LIMITED</c> above the window's budget, with <c>retry_after_ms</c> 1 000 to 30 000: the rest of the window, held inside
    /// the window because a clock stepped backwards leaves the window's start in the future and the rest longer than the window.
    /// </exception>
    internal void Enter(string playerId)
    {
        ArgumentException.ThrowIfNullOrEmpty(playerId);
        if (_perPlayer.Increment(playerId) > _perPlayer.Limit)
        {
            throw new GameServerException(CoreErrorCodes.RateLimited, "IAP verification rate limit.")
            {
                RetryAfterMs = Math.Clamp(_perPlayer.RetryAfterSeconds(playerId), MinRetryAfterSeconds, (int)Window.TotalSeconds) * MillisecondsPerSecond,
            };
        }
    }
}
