using GameServer.Platform;
using GameServer.Platform.Commands;
using GameServer.Platform.Testing;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 019 FR-050 (T040, research R7): the storage footprint of one sample account on the test store (in-memory, or File with
/// <c>GAMESERVER_TEST_STORE=File</c>), right after the command list and once every relayed receipt has expired (fake clock moved
/// past <c>ReceiptRetentionHours</c>). The tables go to the test output; the Couchbase run is in the integration tests.
/// </summary>
public sealed class StorageFootprintMeasurement(ITestOutputHelper output)
{
    /// <summary>Past the receipt expiry (commit + retention), well inside the 30-day sliding session expiry.</summary>
    private static readonly TimeSpan PastRetentionMargin = TimeSpan.FromHours(1);

    [Fact]
    public async Task Sample_account_footprint()
    {
        var clock = new FakeClock();
        await using var host = await GameHttp.StartGameAsync(
            s => s["GameServer:ConfigPath"] = StorageFootprint.SampleHostConfigPath(),
            clock: clock);
        var account = await StorageFootprint.BuildAccountAsync(host.Client, host.BearerClient, () => host.LogEntries);

        var now = await StorageFootprint.ReadAsync(host.Services, account);
        var rows = StorageFootprint.Rows(now);
        output.WriteLine(StorageFootprint.Format($"After the command list and {StorageFootprint.Logins} logins ({TestStores.Default}):", rows));

        var retention = host.Services.GetRequiredService<GameServerOptions>().Commands.EffectiveReceiptRetentionHours;
        clock.Advance(TimeSpan.FromHours(retention) + PastRetentionMargin);
        var expired = StorageFootprint.Rows(await StorageFootprint.ReadAsync(host.Services, account, now.Select(d => d.Key)));
        output.WriteLine(StorageFootprint.Format($"After {retention} h + 1 h (relayed receipts expired):", expired));

        // SC-004: one session document; no ledger; every receipt is relayed (finished) and gone after the retention.
        rows.Single(r => r.Collection == "sessions").Documents.ShouldBe(1);
        rows.ShouldNotContain(r => r.Collection == "ledger");
        rows.Single(r => r.Collection == ReceiptDocument.Collection).Documents.ShouldBe(account.ReceiptIds.Count);
        now.Where(d => d.Key.Collection == ReceiptDocument.Collection).ShouldAllBe(d => d.FinishedReceipt);
        expired.ShouldNotContain(r => r.Collection == ReceiptDocument.Collection);
        expired.ShouldBe(StorageFootprint.Rows(now, withoutFinishedReceipts: true));
    }
}
