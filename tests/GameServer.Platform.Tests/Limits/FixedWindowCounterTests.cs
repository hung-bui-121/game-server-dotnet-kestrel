using GameServer.Platform.Limits;
using GameServer.Platform.Testing;
using Shouldly;

namespace GameServer.Platform.Tests.Limits;

/// <summary>
/// Round 2 I5: above 100 000 keys <see cref="FixedWindowCounter"/> used to count and scan every key on each increment. The sweep now
/// runs at most once per sweep interval (a quarter of the window, 1..15 s); the limits themselves are unchanged.
/// </summary>
public sealed class FixedWindowCounterTests
{
    private const int Threshold = 100_000;

    private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan SweepInterval = TimeSpan.FromSeconds(15);

    [Fact]
    public void Increments_above_the_threshold_with_only_live_keys_sweep_once_per_interval()
    {
        var clock = new FakeClock();
        var counter = new FixedWindowCounter(clock, Window, limit: 5);
        Fill(counter, Threshold + 1);
        var before = counter.Sweeps;

        Fill(counter, 1000, prefix: "more-");
        var sameInstant = counter.Sweeps - before;
        clock.Advance(SweepInterval);
        Fill(counter, 1000, prefix: "later-");

        sameInstant.ShouldBeLessThanOrEqualTo(1, "one sweep per interval, not one per call");
        (counter.Sweeps - before).ShouldBeLessThanOrEqualTo(2);
        counter.Sweeps.ShouldBeGreaterThan(0, "the sweep still runs above the threshold");
        counter.TrackedKeys.ShouldBe(Threshold + 2001, "live windows are never removed");
    }

    [Fact]
    public void Expired_windows_are_still_removed_by_the_next_due_sweep()
    {
        var clock = new FakeClock();
        var counter = new FixedWindowCounter(clock, Window, limit: 5);
        Fill(counter, Threshold + 1);

        clock.Advance(Window);
        counter.Increment("fresh").ShouldBe(1);

        counter.TrackedKeys.ShouldBe(1, "every expired window is gone; the fresh one stays");
    }

    [Fact]
    public void Counting_and_the_limit_are_unchanged()
    {
        var clock = new FakeClock();
        var counter = new FixedWindowCounter(clock, Window, limit: 2);

        counter.Increment("a").ShouldBe(1);
        counter.IsOver("a").ShouldBeFalse();
        counter.Increment("a").ShouldBe(2);
        counter.IsOver("a").ShouldBeTrue();
        counter.IsOver("b").ShouldBeFalse();
        clock.Advance(TimeSpan.FromSeconds(20));
        counter.RetryAfterSeconds("a").ShouldBe(40);
        clock.Advance(TimeSpan.FromSeconds(40));
        counter.IsOver("a").ShouldBeFalse("the window ended");
        counter.Increment("a").ShouldBe(1);
    }

    [Fact]
    public void Below_the_threshold_nothing_is_swept()
    {
        var clock = new FakeClock();
        var counter = new FixedWindowCounter(clock, Window, limit: 5);

        Fill(counter, 1000);
        clock.Advance(Window);
        Fill(counter, 10, prefix: "later-");

        counter.Sweeps.ShouldBe(0);
        counter.TrackedKeys.ShouldBe(1010);
    }

    private static void Fill(FixedWindowCounter counter, int keys, string prefix = "k-")
    {
        for (var i = 0; i < keys; i++)
        {
            counter.Increment(prefix + i.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
