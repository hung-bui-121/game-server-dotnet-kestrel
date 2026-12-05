using GameServer.Modules.Identity;
using GameServer.Platform.Commands;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Sample.Counter;
using Sample.Counter.Adapters;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T021 (FR-060..FR-062, US5): the host registers <see cref="AdapterOutbox"/>; an ambiguous commit of the adapter's
/// transaction delivers exactly when the commit happened. In-memory and, with <c>GAMESERVER_TEST_STORE=File</c>, File store.
/// </summary>
public sealed class AdapterOutboxHostTests
{
    private const string Player = "p_adapter_host";
    private const string Operation = "adapter.host_link";

    [Theory]
    [InlineData(StoreFault.AmbiguousAfterCommit, 1)]
    [InlineData(StoreFault.AmbiguousBeforeCommit, 0)]
    public async Task An_ambiguous_commit_delivers_exactly_when_it_committed(StoreFault fault, int delivered)
    {
        await using var host = await SampleTestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule<CounterModule>(),
            settings: s => s["GameServer:Outbox:InlineRelayEnabled"] = "false");
        var outbox = host.Services.GetRequiredService<AdapterOutbox>();
        var store = host.Services.GetRequiredService<ITransactionalDocumentStore>();
        var batch = new AdapterOutboxBatch(Player, Operation, "ambiguous-" + fault);
        batch.AddOutbox(IncrementHandler.LogKind, new { by = 1, note = "adapter" });
        host.Store.Faults.Enqueue(fault);

        await Should.ThrowAsync<TransactionCommitAmbiguousException>(() => store.RunTransactionAsync(
            async tx =>
            {
                await outbox.StageAsync(tx, batch);
                return 0;
            },
            new TransactionRunOptions(TimeSpan.FromSeconds(10))));
        host.Clock.Advance(TimeSpan.FromSeconds(11));
        await host.Services.GetRequiredService<OutboxSweeper>().SweepOnceAsync(CancellationToken.None);

        (host.Store.Peek(AdapterOutbox.CarrierKeyOf(batch)) is not null).ShouldBe(delivered == 1);
        host.Store.All(CounterModuleDefinition.LogCollection).Count(d => d.Content["playerId"]?.GetValue<string>() == Player).ShouldBe(delivered);
        if (delivered == 1)
        {
            ReceiptDocument.IsPending(host.Store.Peek(AdapterOutbox.CarrierKeyOf(batch))!).ShouldBeFalse("the sweeper finished the carrier");
        }
    }
}
