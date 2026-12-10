using System.Collections.Concurrent;
using GameServer.Time;

namespace GameServer.Platform.Caching;

/// <summary>
/// Per-instance cache with a fixed TTL measured on <see cref="IClock"/> (PERF-08: session, profile, permission,
/// gate caches ≤ 60 s). Expired entries are evicted on access and, at the size threshold, by a sweep that runs at most once per
/// sweep interval (<see cref="SweepGate"/>): a cache whose entries are all live is not scanned on every <see cref="Set"/>.
/// </summary>
public sealed class ExpiringCache<TKey, TValue>(IClock clock, TimeSpan ttl, int sweepThreshold = 100_000)
    where TKey : notnull
{
    private readonly ConcurrentDictionary<TKey, Entry> _entries = new();
    private readonly SweepGate _sweepGate = new(ttl);

    private int _sweeps;

    public TimeSpan Ttl { get; } = ttl;

    /// <summary>Sweeps run so far (tests).</summary>
    internal int Sweeps => Volatile.Read(ref _sweeps);

    /// <summary>Entries held, live or expired (tests).</summary>
    internal int Count => _entries.Count;

    public bool TryGet(TKey key, out TValue value)
    {
        if (_entries.TryGetValue(key, out var entry) && entry.ExpiresAt > clock.UtcNow)
        {
            value = entry.Value;
            return true;
        }

        _entries.TryRemove(key, out _);
        value = default!;
        return false;
    }

    public void Set(TKey key, TValue value)
    {
        if (Ttl <= TimeSpan.Zero)
        {
            return;
        }

        var now = clock.UtcNow;
        if (_sweepGate.TryEnter(now) && _entries.Count >= sweepThreshold)
        {
            Sweep(now);
        }

        _entries[key] = new Entry(value, now + Ttl);
    }

    public async ValueTask<TValue> GetOrAddAsync(TKey key, Func<TKey, Task<TValue>> factory)
    {
        if (TryGet(key, out var cached))
        {
            return cached;
        }

        var value = await factory(key);
        Set(key, value);
        return value;
    }

    public void Remove(TKey key) => _entries.TryRemove(key, out _);

    private void Sweep(DateTimeOffset now)
    {
        Interlocked.Increment(ref _sweeps);
        foreach (var (key, entry) in _entries)
        {
            if (entry.ExpiresAt <= now)
            {
                _entries.TryRemove(key, out _);
            }
        }
    }

    private sealed record Entry(TValue Value, DateTimeOffset ExpiresAt);
}
