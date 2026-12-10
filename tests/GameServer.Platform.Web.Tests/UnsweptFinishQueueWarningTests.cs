using GameServer.Platform.Web.Hosting;
using GameServer.Tests.Shared;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// A host whose sweeper is off while receipts without entries go through the finish queue starts, with one startup warning: a
/// receipt the queue drops, or still holds when the instance stops, is finished by a sweeper only. The test host runs without the
/// sweeper, so the queue's capacity decides.
/// </summary>
public sealed class UnsweptFinishQueueWarningTests
{
    private const string Prefix = "[outbox] GameServer:Outbox:SweeperEnabled=false with a finish queue of ";

    private static async Task<string[]> WarningsAsync(Action<Dictionary<string, string?>> settings)
    {
        await using var host = await SampleTestHost.StartAsync(settings: settings);
        return [.. host.LogEntries
            .Where(e => e.Category == GameServerApplicationExtensions.StartupLogCategory && e.Level == LogLevel.Warning)
            .Select(e => e.Message)
            .Where(message => message.StartsWith(Prefix, StringComparison.Ordinal))];
    }

    [Fact]
    public async Task A_queue_without_a_sweeper_starts_with_one_warning()
    {
        var warnings = await WarningsAsync(s => s["GameServer:Outbox:FinishQueueCapacity"] = "8");

        warnings.ShouldHaveSingleItem().ShouldStartWith(Prefix + "8 receipts (GameServer:Outbox:FinishQueueCapacity): ");
    }

    [Fact]
    public async Task No_queue_or_a_running_sweeper_gives_no_warning()
    {
        // Unset on the in-memory store is 0: finish before answering.
        (await WarningsAsync(_ => { })).ShouldBeEmpty();
        (await WarningsAsync(s =>
        {
            s["GameServer:Outbox:FinishQueueCapacity"] = "8";
            s["GameServer:Outbox:SweeperEnabled"] = "true";
        })).ShouldBeEmpty();
    }
}
