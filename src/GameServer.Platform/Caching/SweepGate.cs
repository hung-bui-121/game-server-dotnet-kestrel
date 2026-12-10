namespace GameServer.Platform.Caching;

/// <summary>
/// Lets one caller per sweep interval through, so a per-instance map (<see cref="ExpiringCache{TKey, TValue}"/>,
/// <c>FixedWindowCounter</c>) counts and scans its entries at most once per interval instead of on every write: counting a
/// <c>ConcurrentDictionary</c> takes all its locks, and a scan above the size threshold with only live entries removes nothing. The
/// interval is a quarter of the entry lifetime, between <see cref="MinInterval"/> and <see cref="MaxInterval"/>: an expired entry
/// outlives its lifetime by at most that long before the next due sweep can remove it. Thread-safe, lock-free.
/// </summary>
internal sealed class SweepGate(TimeSpan entryLifetime)
{
    /// <summary>Shortest sweep interval.</summary>
    public static readonly TimeSpan MinInterval = TimeSpan.FromSeconds(1);

    /// <summary>Longest sweep interval.</summary>
    public static readonly TimeSpan MaxInterval = TimeSpan.FromSeconds(15);

    private const int LifetimeFraction = 4;

    private readonly long _intervalTicks = Math.Clamp(entryLifetime.Ticks / LifetimeFraction, MinInterval.Ticks, MaxInterval.Ticks);

    // UTC ticks from which the next caller may sweep; 0 = the first caller.
    private long _nextSweepTicks;

    /// <summary>
    /// True for the one caller that may count and sweep now; the next one is let through an interval after <paramref name="now"/>.
    /// Every other caller returns at once.
    /// </summary>
    public bool TryEnter(DateTimeOffset now)
    {
        var due = Volatile.Read(ref _nextSweepTicks);
        return now.UtcTicks >= due && Interlocked.CompareExchange(ref _nextSweepTicks, now.UtcTicks + _intervalTicks, due) == due;
    }
}
