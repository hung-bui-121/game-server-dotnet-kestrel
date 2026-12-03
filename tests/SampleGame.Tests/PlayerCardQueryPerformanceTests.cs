using System.Diagnostics;
using GameServer.Tests.Shared;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Opt-in measurement (slice 020 SC-002; <c>GAMESERVER_PERF=1</c>): p95 of <c>sample.player_card</c> in-process on the in-memory store
/// against p95 of the caller's snapshot read. Numbers are printed (and appended to <c>GAMESERVER_PERF_OUT</c> when set).
/// </summary>
public sealed class PlayerCardQueryPerformanceTests
{
    private const string OptIn = "Opt-in: set GAMESERVER_PERF=1 to measure the player_card latency against a snapshot read (SC-002).";
    private const int WarmUp = 100;
    private const int Samples = 1000;
    private const double MaxAddedP95Ms = 1.0;
    private const double Percentile = 0.95;

    [Fact]
    public async Task A_player_card_query_adds_at_most_1_ms_to_the_p95_of_a_snapshot_read()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("GAMESERVER_PERF") == "1", OptIn);
        await using var host = await GameHttp.StartGameAsync();
        var (caller, _) = await host.NewPlayerAsync();
        var (target, _) = await host.NewPlayerAsync();

        var snapshot = await P95Async(async () => await caller.SnapshotAsync());
        var card = await P95Async(async () => (await PlayerCardQueryTests.CardAsync(caller, target.PlayerId)).Code.ShouldBe("OK"));

        Print($"sample.player_card p95 {card:0.000} ms, snapshot p95 {snapshot:0.000} ms, delta {card - snapshot:0.000} ms");
        (card - snapshot).ShouldBeLessThanOrEqualTo(MaxAddedP95Ms);
    }

    private static async Task<double> P95Async(Func<Task> call)
    {
        for (var i = 0; i < WarmUp; i++)
        {
            await call();
        }

        var samples = new double[Samples];
        for (var i = 0; i < Samples; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await call();
            samples[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        Array.Sort(samples);
        return samples[(int)(Samples * Percentile) - 1];
    }

    private static void Print(string line)
    {
        TestContext.Current.SendDiagnosticMessage(line);
        if (Environment.GetEnvironmentVariable("GAMESERVER_PERF_OUT") is { Length: > 0 } file)
        {
            File.AppendAllText(file, line + Environment.NewLine);
        }
    }
}
