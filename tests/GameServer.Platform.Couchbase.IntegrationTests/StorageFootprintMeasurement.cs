using GameServer.Platform.Commands;
using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Testing;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// Slice 019 FR-050 (T040, research R7) on a real Couchbase: the storage footprint of one sample account, read by key. The server
/// expires receipts on its own clock, so the "after retention" table counts every relayed (finished) receipt as expired instead
/// of waiting <c>ReceiptRetentionHours</c>; <see cref="CouchbaseReceiptExpiryTests"/> proves the expiry itself.
/// </summary>
public sealed class StorageFootprintMeasurement(CouchbaseGameFixture fixture, ITestOutputHelper output) : IClassFixture<CouchbaseGameFixture>
{
    [Fact]
    public async Task Sample_account_footprint()
    {
        fixture.RequireCouchbase();
        var logs = new CapturedLogSink();
        await using var host = await CouchbaseGameHost.StartAsync(
            fixture,
            new FakeClock(),
            s => s["GameServer:ConfigPath"] = StorageFootprint.SampleHostConfigPath(),
            services: s => s.AddSingleton<ILoggerProvider>(logs));
        var account = await StorageFootprint.BuildAccountAsync(host.Client, host.BearerClient, () => logs.Entries);

        var documents = await StorageFootprint.ReadAsync(host.Services, account);
        var rows = StorageFootprint.Rows(documents);
        output.WriteLine(StorageFootprint.Format($"After the command list and {StorageFootprint.Logins} logins (Couchbase):", rows));
        output.WriteLine(StorageFootprint.Format(
            "After ReceiptRetentionHours (computed: relayed receipts counted as expired):",
            StorageFootprint.Rows(documents, withoutFinishedReceipts: true)));

        rows.Single(r => r.Collection == "sessions").Documents.ShouldBe(1);
        rows.ShouldNotContain(r => r.Collection == "ledger");
        documents.Where(d => d.Key.Collection == ReceiptDocument.Collection).ShouldAllBe(d => d.FinishedReceipt);
    }
}
