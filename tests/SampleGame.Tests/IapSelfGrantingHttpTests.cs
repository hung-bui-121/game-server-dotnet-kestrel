using System.Diagnostics.Metrics;
using System.Net;
using GameServer.Analytics;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SampleGame.Adapters;
using Shouldly;
using IapWire = GameServer.Modules.Iap.Protocol.V1;
using Wire = SampleGame.Protocol.V1;

namespace SampleGame.Tests;

/// <summary>
/// Slice 024 T051 (FR-060, FR-061, SC-002) over HTTP with the fake verifier, on the committed sample config
/// (<c>samples/SampleHost/config</c>) and the sample host's IAP registration: the stage packs of <c>stage_packs.json</c> are sold by
/// <see cref="StagePackResolver"/> by the player's unlocked stage, the <c>iap.json</c> products as in 023. In-memory and File. A throwing
/// grant (FR-027, 024 review S3) and a non-pure <c>Plan</c> (review N4) run on the test config with <see cref="ProbeSelfGrantingResolver"/>.
/// </summary>
public sealed class IapSelfGrantingHttpTests
{
    private const long GemCap = 1_000_000;
    private const long SwordCap = 10;
    private const int SwordPriceInGem = 50;

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_stage_pack_grants_by_stage_touching_only_the_wallet_and_iap(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();
        await ReachStageAsync(player, 3);
        var gemBefore = (await player.WalletAsync()).Balances.GetValueOrDefault("gem");
        var requestId = Guid.NewGuid().ToString();

        var bought = await player.IapAsync("google", "stage_pack", "valid:sp-1", requestId);

        bought.Code.ShouldBe("OK");
        Granted(bought).ShouldBe([("gem", 300L)]);
        bought.Updates.Select(u => u.Id).ShouldBe([EconomyAggregates.Wallet, IapAggregates.Iap], ignoreOrder: true);
        ((await player.WalletAsync()).Balances["gem"] - gemBefore).ShouldBe(300);
        var ledger = IapLedger(host, player).ShouldHaveSingleItem();
        ledger["resource"]!.GetValue<string>().ShouldBe("gem");
        var payment = Payments(host, player).ShouldHaveSingleItem();
        ledger["externalReference"]!.GetValue<string>().ShouldBe(payment["transactionID"]!.GetValue<string>());
        payment["productId"]!.GetValue<string>().ShouldBe("stage_pack");
        (await IapStateAsync(player)).PurchaseCounts["google:stage_pack"].ShouldBe(1);

        var replay = await player.IapAsync("google", "stage_pack", "valid:sp-1", requestId);
        replay.Replayed.ShouldBeTrue();
        replay.Result.ShouldBe(bought.Result);
        var again = await player.IapAsync("google", "stage_pack", "valid:sp-1");
        again.Code.ShouldBe("ALREADY_GRANTED");
        again.Details["granted_to"].ShouldBe("this_player");
        IapLedger(host, player).Count.ShouldBe(1, "neither the replay nor ALREADY_GRANTED grants");
        Payments(host, player).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_stage_bundle_grants_gems_and_potions_touching_the_inventory_too(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();
        await ReachStageAsync(player, 2);
        var potionBefore = (await player.InventoryAsync()).Items.GetValueOrDefault("potion"); // battle drops

        var bought = await player.IapAsync("google", "stage_bundle", "valid:sb-1");

        bought.Code.ShouldBe("OK");
        Granted(bought).ShouldBe([("gem", 100L), ("potion", 3L)]);
        bought.Updates.Select(u => u.Id).ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap], ignoreOrder: true);
        ((await player.InventoryAsync()).Items["potion"] - potionBefore).ShouldBe(3);
        IapLedger(host, player).Select(l => l["resource"]!.GetValue<string>()).ShouldBe(["gem", "potion"]);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_stage_pack_over_the_gem_cap_commits_nothing_and_is_granted_once_there_is_room(TestStoreKind store)
    {
        using var listener = new MeterListener();
        var counted = 0L;
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == IapMetrics.MeterName && instrument.Name == "iap_self_grant_rejected_total")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref counted, value));
        listener.Start();
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();
        await ReachStageAsync(player, 3);
        var gem = (await player.WalletAsync()).Balances.GetValueOrDefault("gem");
        (await player.CheatAsync("gem", GemCap - gem)).Code.ShouldBe("OK");

        var refused = await player.IapAsync("google", "stage_pack", "valid:cap-1");

        refused.Code.ShouldBe("QUANTITY_LIMIT_EXCEEDED");
        refused.ReceiptId.ShouldBeEmpty("nothing committed: the client must not acknowledge");
        host.Store.Peek(new DocumentKey(EconomyOperations.ClaimCollection, "extref::iap_google::cap-1")).ShouldBeNull();
        (await player.WalletAsync()).Balances["gem"].ShouldBe(GemCap);
        (await IapStateAsync(player)).PurchaseCounts.ShouldNotContainKey("google:stage_pack");
        Payments(host, player).ShouldBeEmpty();
        var line = host.LogEntries.Where(e => e.Message.StartsWith("iap purchase refused by the self-granting resolver", StringComparison.Ordinal))
            .ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Warning);
        line.Message.ShouldContain("google:stage_pack");
        line.Message.ShouldContain("QUANTITY_LIMIT_EXCEEDED");
        Interlocked.Read(ref counted).ShouldBe(1);

        (await player.BuyAsync("sword", 6)).Code.ShouldBe("OK", $"six swords at {SwordPriceInGem} gem make room for 300 gem");
        var granted = await player.IapAsync("google", "stage_pack", "valid:cap-1");

        granted.Code.ShouldBe("OK", "the claim stayed free: the store's next delivery of the purchase is granted");
        Granted(granted).ShouldBe([("gem", 300L)]);
        Payments(host, player).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_throwing_grant_is_internal_commits_nothing_and_the_same_token_is_granted_once_fixed(TestStoreKind store)
    {
        // 024 review S3 (FR-027) end to end: the resolver writes the wallet and an outbox entry (a payment record), then throws.
        var probe = new SelfGrantProbe
        {
            Grant = (request, context) =>
            {
                context.Set(EconomyAggregates.Wallet, new WalletState { Balances = new Dictionary<string, long>(StringComparer.Ordinal) { ["gem"] = 999 } });
                context.AddAnalyticsEvent(IapAnalytics.Payment, IapAnalytics.Fields(request.Purchase));
                throw new TimeoutException("game bug");
            },
        };
        await using var host = await StartProbeAsync(store, probe);
        var (player, _) = await host.NewPlayerAsync();
        var gem = (await player.WalletAsync()).Balances.GetValueOrDefault("gem");

        var broken = await player.PostAsync(
            IapModule.PurchaseRoute, new IapWire.IapPurchaseRequest { Store = "google", ProductId = SelfGrantProbe.CashPack, ReceiptPayload = "valid:throw-1" });

        broken.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await broken.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        host.LogEntries.ShouldContain(e => (e.Message + " " + e.Exception).Contains("game bug", StringComparison.Ordinal));
        host.Store.Peek(new DocumentKey(EconomyOperations.ClaimCollection, "extref::iap_google::throw-1")).ShouldBeNull("the claim stays free");
        (await player.WalletAsync()).Balances.GetValueOrDefault("gem").ShouldBe(gem);
        (await IapStateAsync(player)).PurchaseCounts.ShouldNotContainKey("google:" + SelfGrantProbe.CashPack);
        Payments(host, player).ShouldBeEmpty("the resolver's outbox entry rolled back with the rest");
        IapLedger(host, player).ShouldBeEmpty();

        probe.Grant = null;
        var fixedAnswer = await player.IapAsync("google", SelfGrantProbe.CashPack, "valid:throw-1");

        fixedAnswer.Code.ShouldBe("OK", "the claim stayed free: the store's next delivery of the purchase is granted");
        Granted(fixedAnswer).ShouldBe([("gem", SelfGrantProbe.GemsPerStage)]);
        (await player.WalletAsync()).Balances["gem"].ShouldBe(gem + SelfGrantProbe.GemsPerStage);
        (await IapStateAsync(player)).PurchaseCounts["google:" + SelfGrantProbe.CashPack].ShouldBe(1);
        Payments(host, player).Count.ShouldBe(1);
        host.Store.Peek(new DocumentKey(EconomyOperations.ClaimCollection, "extref::iap_google::throw-1")).ShouldNotBeNull();
    }

    [Fact]
    public async Task A_resolver_whose_plan_changes_between_the_scope_and_the_handler_is_internal_with_the_purity_line()
    {
        // 024 review N4 on the runner: the request's scope plans the cash pack, the handler's second call adds the inventory.
        var probe = new SelfGrantProbe();
        await using var host = await StartProbeAsync(TestStoreKind.InMemory, probe);
        var (player, _) = await host.NewPlayerAsync();
        probe.NextPlans.Enqueue(new IapGrantPlan([EconomyAggregates.Wallet], [SampleGameAggregates.Progression]));
        probe.NextPlans.Enqueue(new IapGrantPlan([EconomyAggregates.Wallet, EconomyAggregates.Inventory], [SampleGameAggregates.Progression]));

        var broken = await player.PostAsync(
            IapModule.PurchaseRoute, new IapWire.IapPurchaseRequest { Store = "google", ProductId = SelfGrantProbe.CashPack, ReceiptPayload = "valid:np-1" });

        broken.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await broken.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        host.LogEntries.ShouldContain(e => (e.Message + " " + e.Exception).Contains(
            "returned a plan different from the request's scope (plan Touches [wallet, inventory, iap], Reads [progression]; scope Touches " +
            "[wallet, iap], Reads [progression]) for 'google:cash_pack'. Fix: Plan must be pure",
            StringComparison.Ordinal));
        probe.GrantCalls.ShouldBe(0);
        host.Store.Peek(new DocumentKey(EconomyOperations.ClaimCollection, "extref::iap_google::np-1")).ShouldBeNull();
    }

    [Fact]
    public async Task A_self_granting_resolver_reporting_an_unledgered_resource_answers_INTERNAL_and_frees_the_claim()
    {
        // gold_earned has "ledger": false in the sample resources.json: a paid grant keeps its ledger record, so the framework refuses
        // the reported line; a label that is no catalog resource stays allowed.
        var resources = new SelfGrantResources();
        var probe = new SelfGrantProbe
        {
            Grant = (request, context) =>
            {
                EconomyOperations.Grant(context, resources.Catalog!, "gold_earned", 50, request.Ledger).ShouldBeNull();
                return ValueTask.FromResult(IapSelfGrantOutcome.Ok([new IapGrant(resources.Reported, 50)]));
            },
        };
        await using var host = await StartProbeAsync(TestStoreKind.InMemory, probe, sampleHostConfig: true);
        resources.Catalog = host.Services.GetRequiredService<ResourceCatalog>();
        var (player, _) = await host.NewPlayerAsync();

        var broken = await player.PostAsync(
            IapModule.PurchaseRoute, new IapWire.IapPurchaseRequest { Store = "google", ProductId = SelfGrantProbe.CashPack, ReceiptPayload = "valid:unl-1" });

        broken.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await broken.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        host.LogEntries.ShouldContain(e => (e.Message + " " + e.Exception).Contains(
            $"IAP self-granting resolver {typeof(ProbeSelfGrantingResolver).FullName} returned the unledgered resource 'gold_earned' for 'google:cash_pack'",
            StringComparison.Ordinal));
        host.Store.Peek(new DocumentKey(EconomyOperations.ClaimCollection, "extref::iap_google::unl-1")).ShouldBeNull("the claim stays free");
        (await IapStateAsync(player)).PurchaseCounts.ShouldNotContainKey("google:" + SelfGrantProbe.CashPack);
        Payments(host, player).ShouldBeEmpty();

        resources.Reported = "season_pass_label";
        var labelled = await player.IapAsync("google", SelfGrantProbe.CashPack, "valid:unl-1");

        labelled.Code.ShouldBe("OK", "a reported line that names no catalog resource is a label and stays allowed");
        Granted(labelled).ShouldBe([("season_pass_label", 50L)]);
    }

    [Fact]
    public async Task A_resolver_whose_plan_vanishes_in_the_handler_is_internal_not_product_not_configured()
    {
        // 024 review r2 on the runner: the request's scope plans a product iap.json does not know, the handler's second call answers null.
        var probe = new SelfGrantProbe();
        await using var host = await StartProbeAsync(TestStoreKind.InMemory, probe);
        var (player, _) = await host.NewPlayerAsync();
        probe.NextPlans.Enqueue(new IapGrantPlan([EconomyAggregates.Wallet], [SampleGameAggregates.Progression]));
        probe.NextPlans.Enqueue(null);

        var broken = await player.PostAsync(
            IapModule.PurchaseRoute, new IapWire.IapPurchaseRequest { Store = "google", ProductId = "vanishing_pack", ReceiptPayload = "valid:nv-1" });

        broken.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await broken.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        host.LogEntries.ShouldContain(e => (e.Message + " " + e.Exception).Contains(
            "returned no plan although the request's scope came from one (scope Touches [wallet, iap], Reads [progression]; the iap.json " +
            "path's scope is Touches [wallet, inventory, iap], Reads []) for 'google:vanishing_pack'. Fix: Plan must be pure",
            StringComparison.Ordinal));
        host.LogEntries.ShouldNotContain(e => e.Message.Contains("PRODUCT_NOT_CONFIGURED", StringComparison.Ordinal), "no misleading product line");
        probe.GrantCalls.ShouldBe(0);
        host.Store.Peek(new DocumentKey(EconomyOperations.ClaimCollection, "extref::iap_google::nv-1")).ShouldBeNull();
    }

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task The_iap_json_products_answer_as_in_023_on_this_host(TestStoreKind store)
    {
        await using var host = await StartAsync(store);
        var (player, _) = await host.NewPlayerAsync();
        await ReachStageAsync(player, 3);

        var gems = await player.IapAsync("google", "gems_100", "valid:js-1");
        gems.Code.ShouldBe("OK");
        Granted(gems).ShouldBe([("gem", 100L)], "iap.json grants do not depend on the stage");

        var swords = (await player.InventoryAsync()).Items.GetValueOrDefault("sword");
        (await player.CheatAsync("sword", SwordCap - swords)).Code.ShouldBe("OK");
        var parked = await player.IapAsync("google", "starter_pack", "valid:js-2");
        parked.Code.ShouldBe("PURCHASE_PARKED");
        var result = IapWire.IapPurchaseResult.Parser.ParseFrom(parked.Result);
        result.Granted.ShouldBeEmpty();
        result.Parked.Select(g => (g.Resource, g.Quantity)).ShouldBe([("gold", 500L), ("sword", 1L)]);
        Payments(host, player).Count.ShouldBe(2);
    }

    /// <summary>The host's catalog and the resource the probe's grant reports (set after the host started).</summary>
    private sealed class SelfGrantResources
    {
        public ResourceCatalog? Catalog { get; set; }

        public string Reported { get; set; } = "gold_earned";
    }

    private static Task<TestHost> StartAsync(TestStoreKind store) => GameHttp.StartSampleHostAsync(storeKind: store);

    /// <summary>The test config with <see cref="ProbeSelfGrantingResolver"/> (cash pack, item pack) instead of the sample's stage packs.</summary>
    private static Task<TestHost> StartProbeAsync(TestStoreKind store, SelfGrantProbe probe, bool sampleHostConfig = false) =>
        SampleTestHost.StartAsync(
            modules: GoogleServiceAccountTests.Game(o => o.UseSelfGrantingResolver<ProbeSelfGrantingResolver>(
                mayTouch: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
                mayRead: [SampleGameAggregates.Progression])),
            settings: s =>
            {
                // The committed SampleHost config: its resources.json has the unledgered gold_earned.
                if (sampleHostConfig)
                {
                    s[SeededConfig.ConfigPathKey] = StorageFootprint.SampleHostConfigPath();
                }
            },
            services: s => s.AddSingleton(probe),
            storeKind: store);

    /// <summary>Wins the battles of stage 1 up to <paramref name="stage"/> - 1 (each win unlocks the next stage).</summary>
    private static async Task ReachStageAsync(GamePlayer player, int stage)
    {
        for (var current = 1; current < stage; current++)
        {
            var battleId = Wire.StartBattleResult.Parser.ParseFrom((await player.StartBattleAsync(current)).Result).BattleId;
            (await player.EndBattleAsync(battleId, won: true)).Code.ShouldBe("OK");
        }

        (await player.ProgressionAsync()).Stage.ShouldBe(stage);
    }

    private static (string Resource, long Quantity)[] Granted(CommandResponse response) =>
        [.. IapWire.IapPurchaseResult.Parser.ParseFrom(response.Result).Granted.Select(g => (g.Resource, g.Quantity))];

    private static async Task<IapWire.IapState> IapStateAsync(GamePlayer player) =>
        IapWire.IapState.Parser.ParseFrom((await player.SnapshotAsync()).Sections.Single(s => s.Id == IapAggregates.Iap).Payload);

    private static List<System.Text.Json.Nodes.JsonObject> Payments(TestHost host, GamePlayer player) =>
        [.. host.Analytics.OfEvent(IapAnalytics.Payment.Name).Where(d => d["userID"]?.GetValue<string>() == player.PlayerId)];

    private static List<System.Text.Json.Nodes.JsonObject> IapLedger(TestHost host, GamePlayer player) =>
        [.. host.Ledger(player.PlayerId).Where(d => d["sourceType"]!.GetValue<string>() == IapPurchaseHandler.LedgerSourceType)];
}
