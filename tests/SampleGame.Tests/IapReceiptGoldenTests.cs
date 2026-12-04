using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform.Commands;
using GameServer.Platform.Tests.Commands;
using GameServer.Platform.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 024 T003 (SC-003 preparation): the receipts and transaction read keys of the <c>iap.json</c> path of <c>iap.purchase</c>,
/// pinned on the 023 runner and handler. A granted purchase of <c>google:gems_100</c>, then a second one that is parked (the gem cap is
/// 100), on the runner harness with a fixed clock, player and request ids. <see cref="RunAsync"/> is shared with the 024 coexistence
/// tests, which register a self-granting resolver and must reproduce these fixtures byte for byte.
/// </summary>
public sealed class IapReceiptGoldenTests
{
    public const string GrantedReceipt = "tests/SampleGame.Tests/Fixtures/receipt-golden-iap-granted.json";
    public const string GrantedKeys = "tests/SampleGame.Tests/Fixtures/receipt-golden-iap-granted.keys.txt";
    public const string ParkedReceipt = "tests/SampleGame.Tests/Fixtures/receipt-golden-iap-parked.json";
    public const string ParkedKeys = "tests/SampleGame.Tests/Fixtures/receipt-golden-iap-parked.keys.txt";

    private const string PlayerId = "p_iap_golden";

    public static ResourceCatalog Resources { get; } = new(
    [
        new ResourceDefinition("gold", ResourceKind.Currency, 1_000_000, "Gold"),
        new ResourceDefinition("gem", ResourceKind.Currency, 100, "Gem"),
        new ResourceDefinition("sword", ResourceKind.Item, 10, "Sword"),
    ]);

    public static IapCatalog Catalog { get; } = new()
    {
        Products = new Dictionary<string, IReadOnlyList<IapGrant>>(StringComparer.Ordinal)
        {
            ["google:gems_100"] = [new IapGrant("gem", 100)],
            ["google:starter_pack"] = [new IapGrant("gold", 500), new IapGrant("sword", 1)],
        },
    };

    [Fact]
    public async Task The_iap_json_path_stores_the_pinned_receipts_and_reads_the_pinned_keys()
    {
        var (granted, parked) = await RunAsync(IapModuleDefinition.Describe(), _ => { });

        GoldenFiles.Match(GrantedReceipt, granted.Receipt);
        GoldenFiles.Match(GrantedKeys, granted.Keys);
        GoldenFiles.Match(ParkedReceipt, parked.Receipt);
        GoldenFiles.Match(ParkedKeys, parked.Keys);
    }

    /// <summary>
    /// Runs the granted then the parked purchase through the runner with the IAP module described by <paramref name="iap"/>; the
    /// handler gets the catalogs above plus what <paramref name="services"/> adds (a resolver of the 024 tests).
    /// </summary>
    public static async Task<(GoldenRun Granted, GoldenRun Parked)> RunAsync(ModuleDescriptor iap, Action<IServiceCollection> services)
    {
        using var harness = new RunnerHarness(
            null,
            new DescriptorModule(EconomyModuleDefinition.Describe()),
            new DescriptorModule(iap, s =>
            {
                s.AddSingleton(Catalog);
                s.AddSingleton(Resources);
                services(s);
            }));
        var granted = await PurchaseAsync(harness, "tok-golden-1", "00000000-0000-4000-8000-0000000000a1");
        granted.Code.ShouldBe("OK");
        var parked = await PurchaseAsync(harness, "tok-golden-2", "00000000-0000-4000-8000-0000000000a2");
        parked.Code.ShouldBe(IapErrors.PurchaseParked.Name);
        return (granted, parked);
    }

    private static async Task<GoldenRun> PurchaseAsync(RunnerHarness harness, string token, string requestId)
    {
        var recording = new RecordingStore(harness.Store);
        var purchase = new VerifiedPurchase(true, "google", "gems_100", token, "GPA." + token, null) { IsTest = true };
        var execution = await harness.RunAsync(IapPurchaseHandler.Operation, new IapPurchaseCommand(purchase), PlayerId, requestId, runner: harness.CreateRunner(recording));
        var receipt = recording.Inserts.Where(i => i.Key.Collection == ReceiptDocument.Collection).ShouldHaveSingleItem();
        return new GoldenRun(execution.Code.Name, receipt.Json, CommandReceiptGoldenTests.KeyLines(recording.ReadKeys));
    }

    public sealed record GoldenRun(string Code, string Receipt, string Keys);
}
