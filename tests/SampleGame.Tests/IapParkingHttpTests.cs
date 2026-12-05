using System.Diagnostics.Metrics;
using System.Text.Json.Nodes;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Testing;
using GameServer.Modules.Iap;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Shouldly;
using Economy = GameServer.Modules.Economy.Protocol.V1;
using IapWire = GameServer.Modules.Iap.Protocol.V1;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 T017 (SC-001, SC-002) over HTTP on the sample host (in-memory, and File with <c>GAMESERVER_TEST_STORE=File</c>): a paid
/// purchase over a cap answers the committed <c>PURCHASE_PARKED</c>, changes no balance, shows in the <c>iap</c> section and keeps one
/// <c>payment</c> record; a resend is a replay, a new request id <c>ALREADY_GRANTED</c>; after room is made <c>iap.deliver_parked</c>
/// grants it with the purchase's ledger reference, exactly once even when two deliveries race.
/// </summary>
public sealed class IapParkingHttpTests : IAsyncLifetime
{
    private const long GemCap = 1_000_000;
    private const long SwordCap = 10;
    private const int MaxClientRetries = 5;

    private TestHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await GameHttp.StartGameAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task A_purchase_over_the_cap_is_parked_replayed_already_granted_then_delivered_once_there_is_room()
    {
        var (player, _) = await _host.NewPlayerAsync();
        (await player.CheatAsync("gem", GemCap)).Code.ShouldBe("OK");
        var requestId = Guid.NewGuid().ToString();

        var parked = await player.IapAsync("google", "gems_100", "valid:park-1", requestId);

        parked.Code.ShouldBe("PURCHASE_PARKED");
        parked.ReceiptId.ShouldNotBeEmpty("PURCHASE_PARKED is committed");
        var result = IapWire.IapPurchaseResult.Parser.ParseFrom(parked.Result);
        result.Granted.ShouldBeEmpty();
        result.Parked.ShouldHaveSingleItem().ShouldBe(new IapWire.GrantedResource { Resource = "gem", Quantity = 100 });
        result.ParkedId.ShouldNotBeEmpty();
        parked.Updates.Select(u => u.Id).ShouldContain(IapAggregates.Iap);
        (await player.WalletAsync()).Balances["gem"].ShouldBe(GemCap);
        var state = await IapStateAsync(player);
        var entry = state.Parked.ShouldHaveSingleItem();
        entry.Id.ShouldBe(result.ParkedId);
        entry.ProductId.ShouldBe("gems_100");
        entry.TransactionId.ShouldBe("google:GPA.park-1");
        entry.Reason.ShouldBe(ParkedPurchase.QuantityLimitReason);
        state.PurchaseCounts["google:gems_100"].ShouldBe(1);
        Payments(player).ShouldHaveSingleItem()["transactionID"]!.GetValue<string>().ShouldBe("google:GPA.park-1");
        IapLedger(player).ShouldBeEmpty();

        var replay = await player.IapAsync("google", "gems_100", "valid:park-1", requestId);
        replay.Replayed.ShouldBeTrue();
        replay.Code.ShouldBe("PURCHASE_PARKED");
        replay.ReceiptId.ShouldBe(parked.ReceiptId);
        IapWire.IapPurchaseResult.Parser.ParseFrom(replay.Result).ParkedId.ShouldBe(result.ParkedId);
        (await player.IapAsync("google", "gems_100", "valid:park-1")).Code.ShouldBe("ALREADY_GRANTED");

        (await player.BuyAsync("sword", 2)).Code.ShouldBe("OK", "two swords at 50 gem each make room for 100 gem");
        var deliverId = Guid.NewGuid().ToString();
        var delivery = await DeliverAsync(player, deliverId);

        delivery.Code.ShouldBe("OK");
        var delivered = IapWire.IapDeliverParkedResult.Parser.ParseFrom(delivery.Result);
        delivered.Remaining.ShouldBe(0);
        var item = delivered.Delivered.ShouldHaveSingleItem();
        item.ParkedId.ShouldBe(result.ParkedId);
        item.Grants.ShouldHaveSingleItem().Quantity.ShouldBe(100);
        (await player.WalletAsync()).Balances["gem"].ShouldBe(GemCap);
        (await IapStateAsync(player)).Parked.ShouldBeEmpty();
        var ledger = IapLedger(player).ShouldHaveSingleItem();
        ledger["externalReference"]!.GetValue<string>().ShouldBe(Payments(player).Single()["transactionID"]!.GetValue<string>());
        ledger["orderId"]!.GetValue<string>().ShouldBe("GPA.park-1");
        ledger["delta"]!.GetValue<long>().ShouldBe(100);
        Payments(player).Count.ShouldBe(1, "a delivery writes no second payment record");

        (await DeliverAsync(player, deliverId)).Replayed.ShouldBeTrue();
        var empty = await DeliverAsync(player, Guid.NewGuid().ToString());
        empty.Code.ShouldBe("OK");
        empty.ReceiptId.ShouldNotBeEmpty("an empty delivery still has a receipt");
        IapWire.IapDeliverParkedResult.Parser.ParseFrom(empty.Result).Delivered.ShouldBeEmpty();
        IapLedger(player).Count.ShouldBe(1);
    }

    [Fact]
    public async Task A_product_whose_second_grant_does_not_fit_is_parked_whole_and_its_first_grant_stays_ungranted()
    {
        var (player, _) = await _host.NewPlayerAsync();
        (await player.CheatAsync("sword", SwordCap)).Code.ShouldBe("OK");

        var response = await player.IapAsync("google", "starter_pack", "valid:pack-1");

        response.Code.ShouldBe("PURCHASE_PARKED");
        IapWire.IapPurchaseResult.Parser.ParseFrom(response.Result).Parked.Select(g => (g.Resource, g.Quantity)).ShouldBe([("gold", 500L), ("sword", 1L)]);
        (await player.WalletAsync()).Balances.ContainsKey("gold").ShouldBeFalse();
        (await player.InventoryAsync()).Items["sword"].ShouldBe(SwordCap);
        (await IapStateAsync(player)).Parked.ShouldHaveSingleItem().Grants.Count.ShouldBe(2);

        var delivery = IapWire.IapDeliverParkedResult.Parser.ParseFrom((await DeliverAsync(player, Guid.NewGuid().ToString())).Result);
        delivery.Delivered.ShouldBeEmpty("the sword still does not fit");
        delivery.Remaining.ShouldBe(1);
    }

    [Fact]
    public async Task Two_deliveries_racing_deliver_the_parked_purchase_once()
    {
        var (player, _) = await _host.NewPlayerAsync();
        (await player.CheatAsync("gem", GemCap)).Code.ShouldBe("OK");
        (await player.IapAsync("google", "gems_100", "valid:race-1")).Code.ShouldBe("PURCHASE_PARKED");
        (await player.BuyAsync("sword", 2)).Code.ShouldBe("OK");

        var responses = await Task.WhenAll(
            player.PostAsync(IapModule.DeliverParkedRoute, new IapWire.IapDeliverParkedRequest()),
            player.PostAsync(IapModule.DeliverParkedRoute, new IapWire.IapDeliverParkedRequest()));

        var delivered = 0;
        foreach (var response in responses)
        {
            if (response.IsSuccessStatusCode)
            {
                var command = await response.ReadProtobufAsync<CommandResponse>();
                command.Code.ShouldBe("OK");
                delivered += IapWire.IapDeliverParkedResult.Parser.ParseFrom(command.Result).Delivered.Count;
            }
            else
            {
                (await response.ReadErrorAsync()).Code.ShouldBe("CONCURRENT_UPDATE");
            }
        }

        delivered.ShouldBe(1);
        (await player.WalletAsync()).Balances["gem"].ShouldBe(GemCap);
        IapLedger(player).Count.ShouldBe(1);
    }

    /// <summary>
    /// Review r1 m4: two instances on one store deliver the same parked purchase at once. One run grants it; the other, retried with
    /// its request id after <c>CONCURRENT_UPDATE</c>, finds it gone and delivers nothing. One ledger entry over both sinks.
    /// </summary>
    [Fact]
    public async Task Deliveries_on_two_instances_deliver_the_parked_purchase_once()
    {
        var clock = new FakeClock();
        var store = new InMemoryDocumentStore(clock);
        await using var other = await GameHttp.StartGameAsync(store: store, clock: clock);
        await using var first = await GameHttp.StartGameAsync(store: store, clock: clock);
        var (player, token) = await first.NewPlayerAsync();
        (await player.CheatAsync("gem", GemCap)).Code.ShouldBe("OK");
        (await player.IapAsync("google", "gems_100", "valid:two-hosts-1")).Code.ShouldBe("PURCHASE_PARKED");
        (await player.BuyAsync("sword", 2)).Code.ShouldBe("OK");

        var delivered = await Task.WhenAll(
            DeliverRetryingAsync(player, Guid.NewGuid().ToString()),
            DeliverRetryingAsync(player.On(other, token), Guid.NewGuid().ToString()));

        delivered.Order().ShouldBe([0, 1]);
        (await player.WalletAsync()).Balances["gem"].ShouldBe(GemCap);
        (await IapStateAsync(player)).Parked.ShouldBeEmpty();
        (IapLedger(first, player).Count + IapLedger(other, player).Count).ShouldBe(1, "each host writes to its own sink: count both");
    }

    /// <summary>
    /// Review r1 M1: a purchase parked under one <c>resources.json</c> can exceed a cap lowered later. Delivery keeps it (never
    /// discarded automatically), logs a warning naming the entry and counts it in every run, so support can refund and discard it.
    /// </summary>
    [Fact]
    public async Task An_entry_over_a_cap_lowered_after_parking_is_kept_warned_and_counted_in_every_delivery()
    {
        using var listener = new MeterListener();
        var counted = 0L;
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == IapMetrics.MeterName && instrument.Name == "iap_parked_never_fits_total")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref counted, value));
        listener.Start();
        using var before = new SeededConfig();
        before.With("iap.json", Edited(before, "iap.json", json => json["products"]!["google:swords_5"] = JsonNode.Parse("""{"grants": [{"resource": "sword", "quantity": 5}]}""")));
        using var after = new SeededConfig();
        after.With("resources.json", Edited(after, "resources.json", json =>
            json["resources"]!.AsArray().Single(r => r!["id"]!.GetValue<string>() == "sword")!["maxQuantity"] = 4));
        var clock = new FakeClock();
        var store = new InMemoryDocumentStore(clock);
        await using var parking = await GameHttp.StartGameAsync(s => s[SeededConfig.ConfigPathKey] = before.Path, store, clock);
        await using var lowered = await GameHttp.StartGameAsync(s => s[SeededConfig.ConfigPathKey] = after.Path, store, clock);
        var (player, token) = await parking.NewPlayerAsync();
        (await player.CheatAsync("sword", SwordCap)).Code.ShouldBe("OK");
        var parked = IapWire.IapPurchaseResult.Parser.ParseFrom((await player.IapAsync("google", "swords_5", "valid:lowered-1")).Result).ParkedId;
        var onLowered = player.On(lowered, token);

        for (var run = 1; run <= 2; run++)
        {
            var delivery = IapWire.IapDeliverParkedResult.Parser.ParseFrom((await DeliverAsync(onLowered, Guid.NewGuid().ToString())).Result);
            delivery.Delivered.ShouldBeEmpty();
            delivery.Remaining.ShouldBe(1);
            Interlocked.Read(ref counted).ShouldBe(run, "counted in every delivery run");
        }

        (await IapStateAsync(onLowered)).Parked.ShouldHaveSingleItem().Id.ShouldBe(parked);
        var warnings = lowered.LogEntries.Where(e => e.Message.StartsWith($"iap.deliver_parked kept parked purchase {parked}", StringComparison.Ordinal)).ToList();
        warnings.Count.ShouldBe(2);
        warnings.ShouldAllBe(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        warnings[0].Message.ShouldContain(player.PlayerId);
        warnings[0].Message.ShouldContain("it grants 5 'sword', more than its maxQuantity 4 now");
    }

    /// <summary>
    /// Slice 027 T041 (FR-042): a purchase parked before its resource was retired is kept by delivery with a Warning naming the entry, the
    /// player and the resource, in every run.
    /// </summary>
    [Fact]
    public async Task An_entry_granting_a_resource_retired_after_parking_is_kept_and_warned()
    {
        const string voucher = """{"id": "voucher", "kind": "item", "maxQuantity": 10, "displayName": "Voucher"}""";
        using var before = new SeededConfig();
        before.With("resources.json", Edited(before, "resources.json", json => json["resources"]!.AsArray().Add(JsonNode.Parse(voucher))));
        before.With("iap.json", Edited(before, "iap.json", json => json["products"]!["google:voucher_5"] = JsonNode.Parse("""{"grants": [{"resource": "voucher", "quantity": 5}]}""")));
        using var after = new SeededConfig();
        after.With("resources.json", Edited(after, "resources.json", json =>
        {
            var row = JsonNode.Parse(voucher)!;
            row["retired"] = true;
            json["resources"]!.AsArray().Add(row);
        }));
        var clock = new FakeClock();
        var store = new InMemoryDocumentStore(clock);
        await using var parking = await GameHttp.StartGameAsync(s => s[SeededConfig.ConfigPathKey] = before.Path, store, clock);
        await using var retired = await GameHttp.StartGameAsync(s => s[SeededConfig.ConfigPathKey] = after.Path, store, clock);
        var (player, token) = await parking.NewPlayerAsync();
        (await player.CheatAsync("voucher", 10)).Code.ShouldBe("OK");
        var parked = IapWire.IapPurchaseResult.Parser.ParseFrom((await player.IapAsync("google", "voucher_5", "valid:retired-1")).Result).ParkedId;
        var onRetired = player.On(retired, token);

        for (var run = 1; run <= 2; run++)
        {
            var delivery = IapWire.IapDeliverParkedResult.Parser.ParseFrom((await DeliverAsync(onRetired, Guid.NewGuid().ToString())).Result);
            delivery.Delivered.ShouldBeEmpty();
            delivery.Remaining.ShouldBe(1);
        }

        var warnings = retired.LogEntries.Where(e => e.Message.StartsWith($"iap.deliver_parked kept parked purchase {parked}", StringComparison.Ordinal)).ToList();
        warnings.Count.ShouldBe(2, "warned in every run");
        warnings.ShouldAllBe(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning);
        warnings[0].Message.ShouldBe(
            $"iap.deliver_parked kept parked purchase {parked} of player {player.PlayerId}: resource 'voucher' is retired in resources.json. " +
            "Fix: support un-retires it to deliver, or refunds and discards it (GM iap.discard_parked) (PCR iap).");
    }

    /// <summary>T013 (FR-005): the 21st purchase over a cap keeps today's rejection, commits nothing, logs an error and counts.</summary>
    [Fact]
    public async Task A_purchase_over_the_cap_with_a_full_parked_list_is_rejected_logged_and_counted()
    {
        using var listener = new MeterListener();
        var counted = 0L;
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == IapMetrics.MeterName && instrument.Name == "iap_parking_full_total")
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => Interlocked.Add(ref counted, value));
        listener.Start();
        var (player, _) = await _host.NewPlayerAsync();
        (await player.CheatAsync("gem", GemCap)).Code.ShouldBe("OK");
        for (var i = 0; i < IapState.MaxParked; i++)
        {
            (await player.IapAsync("google", "gems_100", $"valid:full-{i}")).Code.ShouldBe("PURCHASE_PARKED");
        }

        var rejected = await player.IapAsync("google", "gems_100", "noorder:secret-token-21");

        rejected.Code.ShouldBe("QUANTITY_LIMIT_EXCEEDED");
        rejected.ReceiptId.ShouldBeEmpty("nothing committed: the client must not acknowledge");
        _host.Store.Peek(new GameServer.Platform.Persistence.DocumentKey("extref_claims", "extref::iap_google::secret-token-21")).ShouldBeNull();
        (await IapStateAsync(player)).Parked.Count.ShouldBe(IapState.MaxParked);
        Payments(player).Count.ShouldBe(IapState.MaxParked);
        Interlocked.Read(ref counted).ShouldBe(1);
        var line = _host.LogEntries.Where(e => e.Message.StartsWith("iap purchase over cap and parking full", StringComparison.Ordinal)).ShouldHaveSingleItem();
        line.Level.ShouldBe(Microsoft.Extensions.Logging.LogLevel.Error);
        line.Message.ShouldContain(player.PlayerId);
        line.Message.ShouldContain("google:gems_100");
        line.Message.ShouldContain("google:h:");
        line.Message.ShouldNotContain("secret-token-21");
    }

    /// <summary>Delivers, retrying with the same request id on <c>CONCURRENT_UPDATE</c> as a client does; returns how many were delivered.</summary>
    private static async Task<int> DeliverRetryingAsync(GamePlayer player, string requestId)
    {
        for (var attempt = 0; attempt < MaxClientRetries; attempt++)
        {
            var response = await player.PostAsync(IapModule.DeliverParkedRoute, new IapWire.IapDeliverParkedRequest(), requestId);
            if (response.IsSuccessStatusCode)
            {
                var command = await response.ReadProtobufAsync<CommandResponse>();
                command.Code.ShouldBe("OK");
                return IapWire.IapDeliverParkedResult.Parser.ParseFrom(command.Result).Delivered.Count;
            }

            (await response.ReadErrorAsync()).Code.ShouldBe("CONCURRENT_UPDATE");
        }

        throw new ShouldAssertException($"iap.deliver_parked still answered CONCURRENT_UPDATE after {MaxClientRetries} attempts.");
    }

    /// <summary>
    /// 027 review r1 M2: a product granting a hidden resource — the purchase result, the <c>iap</c> section (update and snapshot) and the
    /// delivery result name only the visible grant; the stored entry keeps both, and delivery grants both.
    /// </summary>
    [Fact]
    public async Task A_hidden_grant_is_in_no_purchase_result_iap_section_or_delivery_result()
    {
        using var seeded = new SeededConfig();
        seeded.With("resources.json", Edited(seeded, "resources.json", json => json["resources"]!.AsArray().Add(JsonNode.Parse(
            """{"id": "vip", "kind": "currency", "maxQuantity": 1000, "displayName": "VIP points", "clientVisible": false}"""))));
        seeded.With("iap.json", Edited(seeded, "iap.json", json => json["products"]!["google:vip_pack"] = JsonNode.Parse(
            """{"grants": [{"resource": "gem", "quantity": 100}, {"resource": "vip", "quantity": 5}]}""")));
        await using var host = await GameHttp.StartGameAsync(s => s[SeededConfig.ConfigPathKey] = seeded.Path);
        var (player, _) = await host.NewPlayerAsync();
        (await player.CheatAsync("gem", GemCap)).Code.ShouldBe("OK");

        var parked = await player.IapAsync("google", "vip_pack", "valid:vip-1");

        parked.Code.ShouldBe("PURCHASE_PARKED");
        IapWire.IapPurchaseResult.Parser.ParseFrom(parked.Result).Parked.Select(g => g.Resource).ShouldBe(["gem"]);
        IapWire.IapState.Parser.ParseFrom(parked.Updates.Single(u => u.Id == IapAggregates.Iap).Payload).Parked.ShouldHaveSingleItem()
            .Grants.Select(g => g.Resource).ShouldBe(["gem"]);
        (await IapStateAsync(player)).Parked.ShouldHaveSingleItem().Grants.Select(g => g.Resource).ShouldBe(["gem"]);

        (await player.BuyAsync("sword", 2)).Code.ShouldBe("OK", "two swords at 50 gem each make room for 100 gem");
        var delivery = await DeliverAsync(player, Guid.NewGuid().ToString());

        IapWire.IapDeliverParkedResult.Parser.ParseFrom(delivery.Result).Delivered.ShouldHaveSingleItem().Grants.Select(g => g.Resource).ShouldBe(["gem"]);
        var vip = await player.CheatAsync("vip", 1);
        Economy.CheatGrantResult.Parser.ParseFrom(vip.Result).BalanceAfter.ShouldBe(6, "the parked entry kept the hidden grant and delivery granted it");
    }

    private static string Edited(SeededConfig config, string file, Action<JsonNode> edit)
    {
        var json = JsonNode.Parse(File.ReadAllText(Path.Combine(config.BasePath, file)))!;
        edit(json);
        return json.ToJsonString();
    }

    private static Task<CommandResponse> DeliverAsync(GamePlayer player, string requestId) =>
        player.CommandAsync(IapModule.DeliverParkedRoute, new IapWire.IapDeliverParkedRequest(), requestId);

    private static async Task<IapWire.IapState> IapStateAsync(GamePlayer player) =>
        IapWire.IapState.Parser.ParseFrom((await player.SnapshotAsync()).Sections.Single(s => s.Id == IapAggregates.Iap).Payload);

    private List<System.Text.Json.Nodes.JsonObject> Payments(GamePlayer player) =>
        [.. _host.Analytics.OfEvent(IapAnalytics.Payment.Name).Where(d => d["userID"]?.GetValue<string>() == player.PlayerId)];

    private List<System.Text.Json.Nodes.JsonObject> IapLedger(GamePlayer player) => IapLedger(_host, player);

    private static List<System.Text.Json.Nodes.JsonObject> IapLedger(TestHost host, GamePlayer player) =>
        [.. host.Ledger(player.PlayerId).Where(d => d["sourceType"]!.GetValue<string>() == IapPurchaseHandler.LedgerSourceType)];
}
