using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform.Commands;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using SampleGame.Adapters;
using Shouldly;
using IapWire = GameServer.Modules.Iap.Protocol.V1;

namespace SampleGame.Tests;

/// <summary>
/// Slice 024 T044 (FR-040..FR-045, SC-003) and T046 (proposal §10 test 11): both resolver kinds on one host. An <c>iap.json</c> purchase
/// keeps its 023 receipt byte for byte; each path calls only its own resolver; both share the purchase counts and the claim of the
/// token; parked purchases are delivered as before; and a self-granting purchase forced through two transaction attempts plans its scope
/// once and commits the same receipt as a single attempt. Hosts run on the in-memory and the File store.
/// </summary>
public sealed class IapSelfGrantingCoexistenceTests
{
    private const long GemCap = 1_000_000;

    private readonly SelfGrantProbe _probe = new();
    private readonly ResolverProbe _readOnly = new();

    [Fact]
    public async Task The_iap_json_receipts_and_read_keys_are_the_023_ones_with_a_self_granting_resolver_registered()
    {
        var (granted, parked) = await IapReceiptGoldenTests.RunAsync(
            IapModuleDefinition.Describe([], [EconomyAggregates.Wallet, EconomyAggregates.Inventory], []),
            SelfGranting(_probe));

        GoldenFiles.Match(IapReceiptGoldenTests.GrantedReceipt, granted.Receipt);
        GoldenFiles.Match(IapReceiptGoldenTests.GrantedKeys, granted.Keys);
        GoldenFiles.Match(IapReceiptGoldenTests.ParkedReceipt, parked.Receipt);
        GoldenFiles.Match(IapReceiptGoldenTests.ParkedKeys, parked.Keys);
        _probe.PlanCalls.ShouldBe(4, "each purchase is planned by its scope and by the handler, and has no plan");
        _probe.GrantCalls.ShouldBe(0);
    }

    [Fact]
    public void The_parked_purchase_commands_keep_their_023_registration()
    {
        var plain = new IapModule().Describe().Commands;
        var scoped = new IapModule(o => o.UseSelfGrantingResolver<ProbeSelfGrantingResolver>([EconomyAggregates.Wallet])).Describe().Commands;

        foreach (var operation in new[] { IapDeliverParkedHandler.Operation, IapDiscardParkedHandler.Operation })
        {
            var before = plain.Single(c => c.Descriptor.Operation == operation);
            var after = scoped.Single(c => c.Descriptor.Operation == operation);
            after.ScopeResolverType.ShouldBeNull();
            after.Descriptor.Touches.ShouldBe(before.Descriptor.Touches);
            after.Descriptor.Reads.ShouldBe(before.Descriptor.Reads);
            after.Descriptor.MaxClaimMarkers.ShouldBe(before.Descriptor.MaxClaimMarkers);
        }
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task Each_path_calls_only_its_resolver_and_a_token_claimed_on_one_is_already_granted_on_the_other(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();

        var json = await player.IapAsync("google", "gems_100", "valid:co-1");
        json.Code.ShouldBe("OK");
        Granted(json).ShouldBe([("gem", 100L), ("gold", StageGrantResolver.FirstTimeGold)]);
        (_readOnly.Calls, _probe.GrantCalls).ShouldBe((1, 0));

        var own = await player.IapAsync("google", SelfGrantProbe.CashPack, "valid:co-2");
        own.Code.ShouldBe("OK");
        Granted(own).ShouldBe([("gem", SelfGrantProbe.GemsPerStage)]);
        (_readOnly.Calls, _probe.GrantCalls).ShouldBe((1, 1));
        host.Store.Peek(new DocumentKey(EconomyOperations.ClaimCollection, "extref::iap_google::co-2")).ShouldNotBeNull("Dead Gate's key form");

        var crossed = await player.IapAsync("google", SelfGrantProbe.CashPack, "valid:co-1");
        crossed.Code.ShouldBe("ALREADY_GRANTED");
        crossed.Details["granted_to"].ShouldBe("this_player");
        var back = await player.IapAsync("google", "gems_100", "valid:co-2");
        back.Code.ShouldBe("ALREADY_GRANTED");
        back.Details["granted_to"].ShouldBe("this_player");
        (_readOnly.Calls, _probe.GrantCalls).ShouldBe((1, 1), "ALREADY_GRANTED runs no resolver");
        host.LedgerSum(player.PlayerId, "gem").ShouldBe(200);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task Both_paths_count_the_purchases_of_a_product_moved_between_them(TestStoreKind store)
    {
        await using var host = await StartAsync(store);

        // iap.json first, then the game table: the self-granting resolver sees the earlier purchase.
        var (first, _) = await host.NewPlayerAsync();
        (await first.IapAsync("google", "gems_100", "valid:mv-1")).Code.ShouldBe("OK");
        _probe.Plans["google:gems_100"] = new IapGrantPlan([EconomyAggregates.Wallet], [SampleGameAggregates.Progression]);
        (await first.IapAsync("google", "gems_100", "valid:mv-2")).Code.ShouldBe("OK");
        _probe.Requests.ShouldHaveSingleItem().PurchaseCount.ShouldBe(1);

        // The game table first, then iap.json: the read-only resolver sees it too (no first-time bonus).
        var (second, _) = await host.NewPlayerAsync();
        (await second.IapAsync("google", "gems_100", "valid:mv-3")).Code.ShouldBe("OK");
        _probe.Requests[^1].PurchaseCount.ShouldBe(0);
        _probe.Plans.Remove("google:gems_100");
        var later = await second.IapAsync("google", "gems_100", "valid:mv-4");
        Granted(later).ShouldBe([("gem", 100L)]);

        (await IapStateAsync(first)).PurchaseCounts["google:gems_100"].ShouldBe(2);
        (await IapStateAsync(second)).PurchaseCounts["google:gems_100"].ShouldBe(2);
        _readOnly.Calls.ShouldBe(2);
        _probe.GrantCalls.ShouldBe(2);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_parked_iap_json_purchase_is_delivered_as_in_023(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();
        (await player.CheatAsync("gem", GemCap)).Code.ShouldBe("OK");

        (await player.IapAsync("google", "gems_100", "valid:pk-1")).Code.ShouldBe("PURCHASE_PARKED");
        (await player.BuyAsync("sword", 2)).Code.ShouldBe("OK", "two swords at 50 gem each make room for 100 gem");
        var delivery = await player.CommandAsync(IapModule.DeliverParkedRoute, new IapWire.IapDeliverParkedRequest(), Guid.NewGuid().ToString());

        delivery.Code.ShouldBe("OK");
        IapWire.IapDeliverParkedResult.Parser.ParseFrom(delivery.Result).Delivered.ShouldHaveSingleItem();
        (await IapStateAsync(player)).Parked.ShouldBeEmpty();
        _probe.GrantCalls.ShouldBe(0);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_self_granting_purchase_over_two_attempts_plans_its_scope_once_and_commits_one_payment_last(TestStoreKind store)
    {
        // Inline relay off: the receipt is read as committed, before the relay strips its outbox (slice 019 FR-003).
        await using var host = await StartAsync(store, s => s["GameServer:Outbox:InlineRelayEnabled"] = "false");
        var (player, _) = await host.NewPlayerAsync();
        var plannedBefore = _probe.PlanCalls; // the startup check planned every listed product

        host.Store.Faults.Enqueue(StoreFault.ConflictOnce);

        var response = await player.IapAsync("google", SelfGrantProbe.CashPack, "valid:two-1");

        response.Code.ShouldBe("OK");
        _probe.GrantCalls.ShouldBe(2);
        (_probe.PlanCalls - plannedBefore).ShouldBe(3, "the scope once, the handler once per attempt");
        var outbox = host.Store.Peek(ReceiptDocument.KeyFor(response.ReceiptId)).ShouldNotBeNull()["outbox"]!.AsArray();
        outbox.Select(e => e!["entryId"]!.GetValue<string>()).ShouldBe([response.ReceiptId + ":0", response.ReceiptId + ":1"]);
        outbox.Select(e => e!["payload"]!["event"]!.GetValue<string>()).ShouldBe(["ledger", "payment"]);
        outbox[0]!["payload"]!["fields"]!["delta"]!.GetValue<long>().ShouldBe(SelfGrantProbe.GemsPerStage, "one grant: the first attempt's was discarded");
    }

    [Fact]
    public async Task Two_attempts_commit_the_receipt_of_a_single_attempt_byte_for_byte()
    {
        var single = await RunOnHarnessAsync(conflicts: 0);
        var retried = await RunOnHarnessAsync(conflicts: 1);

        retried.Receipt.ShouldBe(single.Receipt);
        single.Receipt.ShouldContain("\"event\":\"ledger\"");
        single.Receipt.IndexOf("\"event\":\"ledger\"", StringComparison.Ordinal)
            .ShouldBeLessThan(single.Receipt.IndexOf("\"event\":\"payment\"", StringComparison.Ordinal), "payment after the resolver's entries");
        (single.Plans, single.Grants).ShouldBe((2, 1));
        (retried.Plans, retried.Grants).ShouldBe((3, 2), "the scope is planned once; the handler plans and grants per attempt");
    }

    private static async Task<(string Receipt, int Plans, int Grants)> RunOnHarnessAsync(int conflicts)
    {
        var probe = new SelfGrantProbe();
        probe.Plans.Clear();
        probe.Plans["google:" + SelfGrantProbe.CashPack] = new IapGrantPlan([EconomyAggregates.Wallet]);
        probe.Grant = (request, context) => ValueTask.FromResult(
            EconomyOperations.Grant(context, IapReceiptGoldenTests.Resources, "gem", 50, request.Ledger) is { } refused
                ? IapSelfGrantOutcome.Reject(refused)
                : IapSelfGrantOutcome.Ok([new IapGrant("gem", 50)]));
        using var harness = new RunnerHarness(
            null,
            new DescriptorModule(EconomyModuleDefinition.Describe()),
            new DescriptorModule(IapModuleDefinition.Describe([], [EconomyAggregates.Wallet, EconomyAggregates.Inventory], []), s =>
            {
                s.AddSingleton(IapReceiptGoldenTests.Catalog);
                s.AddSingleton(IapReceiptGoldenTests.Resources);
                SelfGranting(probe)(s);
            }));
        if (conflicts > 0)
        {
            harness.Store.Faults.Enqueue(StoreFault.ConflictOnce, conflicts);
        }

        var recording = new RecordingStore(harness.Store);
        var purchase = new VerifiedPurchase(true, "google", SelfGrantProbe.CashPack, "tok-two", "GPA.tok-two", null) { IsTest = true };
        var execution = await harness.RunAsync(
            IapPurchaseHandler.Operation,
            new IapPurchaseCommand(purchase),
            "p_iap_two",
            "00000000-0000-4000-8000-0000000000d1",
            runner: harness.CreateRunner(recording));

        execution.Code.Name.ShouldBe("OK");
        var receipts = recording.Inserts.Where(i => i.Key.Collection == ReceiptDocument.Collection).ToArray();
        receipts.Length.ShouldBe(conflicts + 1, "each attempt stages the receipt; the last one commits");
        return (receipts[^1].Json, probe.PlanCalls, probe.GrantCalls);
    }

    private static Action<IServiceCollection> SelfGranting(SelfGrantProbe probe) => s => s
        .AddSingleton(probe)
        .AddTransient<IIapSelfGrantingResolver, ProbeSelfGrantingResolver>()
        .AddSingleton(new IapPurchaseScopeSettings([]));

    private Task<TestHost> StartAsync(TestStoreKind store, Action<Dictionary<string, string?>>? settings = null)
    {
        // gems_100 stays in iap.json; the probe plans only cash_pack and item_pack until a test moves a product at run time.
        return SampleTestHost.StartAsync(
            modules: GoogleServiceAccountTests.Game(o => o
                .UseGrantResolver<StageGrantResolver>([SampleGameAggregates.Progression])
                .UseSelfGrantingResolver<ProbeSelfGrantingResolver>(
                    mayTouch: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
                    mayRead: [SampleGameAggregates.Progression])),
            settings: settings,
            services: s => s.AddSingleton(_probe).AddSingleton(_readOnly),
            storeKind: store);
    }

    private static (string Resource, long Quantity)[] Granted(CommandResponse response) =>
        [.. IapWire.IapPurchaseResult.Parser.ParseFrom(response.Result).Granted.Select(g => (g.Resource, g.Quantity))];

    private static async Task<IapWire.IapState> IapStateAsync(GamePlayer player) =>
        IapWire.IapState.Parser.ParseFrom((await player.SnapshotAsync()).Sections.Single(s => s.Id == IapAggregates.Iap).Payload);
}
