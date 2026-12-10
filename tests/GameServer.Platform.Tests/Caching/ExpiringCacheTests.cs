using GameServer.Platform.Caching;
using GameServer.Platform.Testing;
using Shouldly;

namespace GameServer.Platform.Tests.Caching;

/// <summary>
/// Round 2 I5, X1: at its size threshold <see cref="ExpiringCache{TKey, TValue}"/> used to count and scan every entry on each
/// <c>Set</c>, also when all of them were live (more sessions within the TTL than the threshold). The sweep now runs at most once
/// per sweep interval (a quarter of the TTL, 1..15 s); the TTL itself is unchanged.
/// </summary>
public sealed class ExpiringCacheTests
{
    private const int Threshold = 100;

    private static readonly TimeSpan Ttl = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);

    [Fact]
    public void Sets_above_the_threshold_with_only_live_entries_sweep_once_per_interval()
    {
        var clock = new FakeClock();
        var cache = new ExpiringCache<int, string>(clock, Ttl, Threshold);
        Fill(cache, 0, Threshold);
        var before = cache.Sweeps;

        Fill(cache, 1000, 500);
        var sameInstant = cache.Sweeps - before;
        clock.Advance(SweepInterval);
        Fill(cache, 2000, 500);

        sameInstant.ShouldBeLessThanOrEqualTo(1, "one sweep per interval, not one per call");
        (cache.Sweeps - before).ShouldBeLessThanOrEqualTo(2);
        cache.Sweeps.ShouldBeGreaterThan(0, "the sweep still runs above the threshold");
        cache.Count.ShouldBe(Threshold + 1000, "live entries are never removed");
        cache.TryGet(0, out var first).ShouldBeTrue();
        first.ShouldBe("v0");
    }

    [Fact]
    public void Expired_entries_are_still_removed_by_the_next_due_sweep()
    {
        var clock = new FakeClock();
        var cache = new ExpiringCache<int, string>(clock, Ttl, Threshold);
        Fill(cache, 0, Threshold + 50);

        clock.Advance(Ttl);
        cache.Set(-1, "fresh");

        cache.Count.ShouldBe(1, "every expired entry is gone; the fresh one stays");
        cache.TryGet(-1, out _).ShouldBeTrue();
    }

    [Fact]
    public void An_entry_lives_for_the_ttl_and_a_zero_ttl_keeps_nothing()
    {
        var clock = new FakeClock();
        var cache = new ExpiringCache<string, int>(clock, Ttl);
        var off = new ExpiringCache<string, int>(clock, TimeSpan.Zero);

        cache.Set("a", 1);
        off.Set("a", 1);
        clock.Advance(Ttl - TimeSpan.FromSeconds(1));
        cache.TryGet("a", out var value).ShouldBeTrue();
        value.ShouldBe(1);
        clock.Advance(TimeSpan.FromSeconds(1));

        cache.TryGet("a", out _).ShouldBeFalse("expired at the TTL");
        cache.Count.ShouldBe(0, "an expired entry is evicted on access");
        off.TryGet("a", out _).ShouldBeFalse();
        off.Count.ShouldBe(0);
    }

    private static void Fill(ExpiringCache<int, string> cache, int from, int count)
    {
        for (var i = from; i < from + count; i++)
        {
            cache.Set(i, "v" + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
