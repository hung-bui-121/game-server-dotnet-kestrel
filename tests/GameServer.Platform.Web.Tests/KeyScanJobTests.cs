using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using GameServer.Jobs;
using GameServer.Modules;
using GameServer.Platform.Jobs;
using GameServer.Platform.Persistence;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Removes the documents of <see cref="Collection"/> whose content says <c>orphan: true</c> (slice 025 FR-021; consumer guide §18.2
/// compiles this class verbatim). One pass per run; removing a document is idempotent, so a run that stops mid-pass (shutdown, lost
/// lease, cancellation) is simply followed by a new pass on the next run — the scan has no cursor and no order.
/// </summary>
public sealed class OrphanSweepJob(IMaintenanceScanStore scans, IKeyValueStore store) : ILeaseJob
{
    public const string JobName = "demo.orphan-sweep";
    public const string Collection = "scan_demo";
    public const string KeyPrefix = "rec::";

    public async Task RunAsync(IJobContext context)
    {
        await foreach (var key in scans.ScanKeysAsync(new KeyScanQuery(Collection, KeyPrefix), context.Cancellation))
        {
            var document = await store.GetAsync(new DocumentKey(Collection, key), context.Cancellation);
            if (document?.Content["orphan"]?.GetValue<bool>() == true)
            {
                // Compare-and-swap: a document rewritten since the read stays for the next pass to judge again.
                await store.RemoveAsync(document, context.Cancellation);
            }
        }
    }
}

/// <summary>A lease job walking a collection with the key scan (slice 025 T025, FR-021, US2-7), on in-memory and File.</summary>
public sealed class KeyScanJobTests
{
    private const int Orphans = 30;
    private const int Kept = 20;

    private static Task<TestHost> StartAsync() =>
        SampleTestHost.StartAsync(
            modules: b =>
            {
                SampleTestHost.DefaultModules(b);
                b.AddModule(new SweepModule());
            },
            settings: s => s[$"GameServer:Jobs:Settings:{OrphanSweepJob.JobName}:IntervalSeconds"] = "60");

    private static async Task SeedAsync(IKeyValueStore store)
    {
        for (var i = 0; i < Orphans + Kept; i++)
        {
            var content = new JsonObject { ["orphan"] = i < Orphans };
            (await store.InsertAsync(new DocumentKey(OrphanSweepJob.Collection, OrphanSweepJob.KeyPrefix + i), content, null, CancellationToken.None))
                .ShouldBeTrue();
        }
    }

    private static async Task<List<string>> RemainingAsync(IMaintenanceScanStore scans)
    {
        var keys = new List<string>();
        await foreach (var key in scans.ScanKeysAsync(new KeyScanQuery(OrphanSweepJob.Collection, OrphanSweepJob.KeyPrefix), CancellationToken.None))
        {
            keys.Add(key);
        }

        return keys;
    }

    [Fact]
    public async Task Every_flavor_resolves_the_scan_store_to_the_key_value_store_instance()
    {
        await using var host = await StartAsync();

        host.Services.GetRequiredService<IMaintenanceScanStore>().ShouldBeSameAs(host.Services.GetRequiredService<IKeyValueStore>());
    }

    [Fact]
    public async Task A_run_cancelled_mid_pass_leaves_the_rest_and_the_next_run_finishes_the_cleanup()
    {
        await using var host = await StartAsync();
        var store = host.Services.GetRequiredService<IKeyValueStore>();
        var scans = host.Services.GetRequiredService<IMaintenanceScanStore>();
        await SeedAsync(store);

        // An interrupted run: the token fires after the scan has yielded 10 keys.
        using var cancellation = new CancellationTokenSource();
        var interrupted = new OrphanSweepJob(new CancellingScans(scans, cancellation, afterKeys: 10), store);
        await Should.ThrowAsync<OperationCanceledException>(() => interrupted.RunAsync(new Context(cancellation.Token)));
        var afterInterruption = await RemainingAsync(scans);
        // At most 10 keys were handled (in an order the scan does not promise), so orphans are left for the next run.
        afterInterruption.Count.ShouldBeGreaterThan(Kept);

        // The next run of the registered job starts a new pass and removes what is left.
        (await host.Services.GetRequiredService<LeaseJobRunner>().RunOnceAsync(OrphanSweepJob.JobName, CancellationToken.None))
            .ShouldBe(JobRunResult.Completed);

        var remaining = await RemainingAsync(scans);
        remaining.ShouldBe(Enumerable.Range(Orphans, Kept).Select(i => OrphanSweepJob.KeyPrefix + i), ignoreOrder: true);
    }

    /// <summary>Forwards the scan and cancels the token once <paramref name="afterKeys"/> keys were yielded.</summary>
    private sealed class CancellingScans(IMaintenanceScanStore inner, CancellationTokenSource cancellation, int afterKeys) : IMaintenanceScanStore
    {
        public IAsyncEnumerable<string> ScanKeysAsync(KeyScanQuery query, CancellationToken cancellationToken) => ScanAsync(query, cancellationToken);

        private async IAsyncEnumerable<string> ScanAsync(KeyScanQuery query, [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var yielded = 0;
            await foreach (var key in inner.ScanKeysAsync(query, cancellationToken))
            {
                yield return key;
                if (++yielded == afterKeys)
                {
                    await cancellation.CancelAsync();
                }
            }
        }
    }

    private sealed class Context(CancellationToken cancellation) : IJobContext
    {
        public string JobName => OrphanSweepJob.JobName;

        public long FencingToken => 1;

        public CancellationToken Cancellation => cancellation;
    }

    private sealed class SweepModule : IGameModule
    {
        public ModuleDescriptor Describe() => new()
        {
            Name = "demo.sweep",
            Collections = [new CollectionSpec(OrphanSweepJob.Collection, Deletion: DeletionTreatment.NoPlayerData)],
            Jobs = [new JobDescriptor(OrphanSweepJob.JobName, typeof(OrphanSweepJob), 60)],
        };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }
    }
}
