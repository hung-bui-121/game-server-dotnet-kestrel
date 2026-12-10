using GameServer.Time;

namespace GameServer.Platform.Aggregates.Maintenance;

/// <summary>
/// Keeps the bulk upgrade's writes at or below <c>GameServer:Aggregates:Maintenance:MaxDocumentsPerSecond</c> (slice 026 FR-064), and the
/// reads of the census and of the bulk upgrade at or below <c>MaxCensusDocumentsPerSecond</c> (026 review r1 m6; one instance per rate, never
/// shared between reads and writes): document n of a run starts no earlier than <c>start + n / rate</c> on
/// <see cref="IClock"/>. After a stall (a slow store) the schedule restarts from now, so the documents the stall delayed are not sent in a
/// burst above the rate.
/// </summary>
internal sealed class AggregateUpgradePacer
{
    /// <summary>A run behind its schedule by more than this restarts the schedule.</summary>
    private static readonly TimeSpan MaxLag = TimeSpan.FromSeconds(1);

    private readonly IClock _clock;
    private readonly int _perSecond;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private DateTimeOffset _start;
    private long _started = -1;

    /// <param name="clock">The host clock.</param>
    /// <param name="perSecond">Documents per second, at least 1.</param>
    /// <param name="delay">Waits the given time (<c>Task.Delay</c> in the host; a test advances its fake clock).</param>
    public AggregateUpgradePacer(IClock clock, int perSecond, Func<TimeSpan, CancellationToken, Task> delay)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentOutOfRangeException.ThrowIfLessThan(perSecond, 1);
        ArgumentNullException.ThrowIfNull(delay);
        _clock = clock;
        _perSecond = perSecond;
        _delay = delay;
    }

    /// <summary>Waits until the next document may start.</summary>
    public Task WaitAsync(CancellationToken cancellationToken) => WaitAsync(1, cancellationToken);

    /// <summary>Waits until the next <paramref name="documents"/> documents may start (a census page read with one call).</summary>
    public async Task WaitAsync(int documents, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(documents, 1);

        // r3 close review m2: a run behind its schedule (documents slower than 1 / rate) never reaches the delay, which alone saw the token.
        cancellationToken.ThrowIfCancellationRequested();
        var now = _clock.UtcNow;
        if (_started < 0)
        {
            _start = now;
            _started = 0;
        }

        var due = _start + TimeSpan.FromTicks(_started * TimeSpan.TicksPerSecond / _perSecond);
        if (now - due > MaxLag)
        {
            _start = now;
            _started = 0;
            due = now;
        }

        if (due > now)
        {
            await _delay(due - now, cancellationToken);
        }

        _started += documents;
    }
}
