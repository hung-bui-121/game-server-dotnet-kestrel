using System.Text.Json.Nodes;
using GameServer.Modules.Gm;
using GameServer.Modules.Iap;
using GameServer.Tests.Shared;
using Shouldly;
using IapWire = GameServer.Modules.Iap.Protocol.V1;

namespace GameServer.Gm.Tests;

/// <summary>
/// Slice 023 T015 (US2, FR-008): support removes a parked purchase after refunding it in the store console. Permission
/// <c>purchase.discard</c> (Administrator template; not EconomyOperator), audited with the removed entry as <c>before</c>, grants
/// nothing; an unknown id answers <c>PARKED_PURCHASE_NOT_FOUND</c> and writes nothing.
/// </summary>
public sealed class IapDiscardGmTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private GamePlayer _player = null!;
    private string _parkedId = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await GmTestHost.StartAsync();
        _player = await _host.NewPlayerAsync();
        (await _player.CheatAsync("sword", 10)).Code.ShouldBe("OK");
        var parked = await _player.IapAsync("google", "starter_pack", "valid:refund-me");
        parked.Code.ShouldBe("PURCHASE_PARKED");
        _parkedId = IapWire.IapPurchaseResult.Parser.ParseFrom(parked.Result).ParkedId;
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private string Route => IapModule.DiscardParkedRoute.Replace("{playerId}", _player.PlayerId, StringComparison.Ordinal);

    [Fact]
    public async Task A_gm_with_purchase_discard_removes_the_entry_with_an_audit_and_grants_nothing()
    {
        var gm = await _host.GmClientAsync("admin");

        var response = await gm.PostCommandAsync(Route, new { parkedId = _parkedId, reason = "refunded in Play Console, ticket 42" }).ShouldBeAsync(200);

        response["code"]!.GetValue<string>().ShouldBe("OK");
        response["result"]!["discarded"]!["id"]!.GetValue<string>().ShouldBe(_parkedId);
        response["updates"]!.AsArray().Select(u => u!["id"]!.GetValue<string>()).ShouldBe([IapAggregates.Iap]);
        (await IapAsync()).Parked.ShouldBeEmpty();
        (await _player.InventoryAsync()).Items["sword"].ShouldBe(10);
        (await _player.WalletAsync()).Balances.ContainsKey("gold").ShouldBeFalse();

        var audit = Audits().ShouldHaveSingleItem();
        audit["payload"]!["permission"]!.GetValue<string>().ShouldBe(IapPermissions.PurchaseDiscard);
        audit["payload"]!["action"]!.GetValue<string>().ShouldBe(IapDiscardParkedHandler.Operation);
        audit["payload"]!["targetPlayerId"]!.GetValue<string>().ShouldBe(_player.PlayerId);
        audit["payload"]!["reason"]!.GetValue<string>().ShouldBe("refunded in Play Console, ticket 42");
        audit["payload"]!["before"]!["id"]!.GetValue<string>().ShouldBe(_parkedId);
        audit["payload"]!["before"]!["productId"]!.GetValue<string>().ShouldBe("starter_pack");
        audit["payload"]!["before"]!["transactionId"]!.GetValue<string>().ShouldBe("google:GPA.refund-me");
    }

    [Fact]
    public async Task A_gm_without_purchase_discard_is_refused()
    {
        var gm = await _host.GmClientAsync("econ");

        await gm.PostCommandAsync(Route, new { parkedId = _parkedId, reason = "refund" }).ShouldBeAsync(403);

        (await IapAsync()).Parked.ShouldHaveSingleItem();
        Audits().ShouldBeEmpty();
    }

    [Fact]
    public async Task An_unknown_parked_id_is_not_found_and_writes_nothing()
    {
        var gm = await _host.GmClientAsync("admin");

        var response = await gm.PostCommandAsync(Route, new { parkedId = "nope", reason = "refund" }).ShouldBeAsync(200);

        response["code"]!.GetValue<string>().ShouldBe("PARKED_PURCHASE_NOT_FOUND");
        response["receiptId"]?.GetValue<string>().ShouldBeNullOrEmpty();
        (await IapAsync()).Parked.ShouldHaveSingleItem();
        Audits().ShouldBeEmpty();
    }

    /// <summary>
    /// Review r1 m4: the player delivers while support discards the same entry. Exactly one of them takes it: delivered and the discard
    /// answers <c>PARKED_PURCHASE_NOT_FOUND</c>, or discarded (audited) and the delivery is empty. Each side retries with its request id
    /// after <c>CONCURRENT_UPDATE</c>, as a client does.
    /// </summary>
    [Fact]
    public async Task A_delivery_racing_a_discard_ends_with_exactly_one_of_them()
    {
        const long gemCap = 1_000_000;
        var player = await _host.NewPlayerAsync();
        (await player.CheatAsync("gem", gemCap)).Code.ShouldBe("OK");
        var parked = await player.IapAsync("google", "gems_100", "valid:race-discard");
        parked.Code.ShouldBe("PURCHASE_PARKED");
        var parkedId = IapWire.IapPurchaseResult.Parser.ParseFrom(parked.Result).ParkedId;
        (await player.BuyAsync("sword", 2)).Code.ShouldBe("OK", "two swords at 50 gem each make room for 100 gem");
        var gm = await _host.GmClientAsync("admin");
        var route = IapModule.DiscardParkedRoute.Replace("{playerId}", player.PlayerId, StringComparison.Ordinal);

        var delivery = DeliverRetryingAsync(player, Guid.NewGuid().ToString());
        var discard = DiscardRetryingAsync(gm, route, parkedId, Guid.NewGuid().ToString());
        await Task.WhenAll(delivery, discard);

        var delivered = await delivery;
        var discardCode = await discard;
        (delivered, discardCode).ShouldBeOneOf((1, "PARKED_PURCHASE_NOT_FOUND"), (0, "OK"));
        (await IapAsync(player)).Parked.ShouldBeEmpty();
        (await player.WalletAsync()).Balances["gem"].ShouldBe(delivered == 1 ? gemCap : gemCap - 100);
        Audits(player).Count.ShouldBe(discardCode == "OK" ? 1 : 0);
    }

    [Theory]
    [InlineData(null, "refund")]
    [InlineData("x", null)]
    [InlineData("x", " ")]
    public async Task A_missing_parked_id_or_reason_is_400(string? parkedId, string? reason)
    {
        var gm = await _host.GmClientAsync("admin");

        await gm.PostCommandAsync(Route, new { parkedId, reason }).ShouldBeAsync(400);

        Audits().ShouldBeEmpty();
    }

    private const int MaxClientRetries = 5;

    private static async Task<int> DeliverRetryingAsync(GamePlayer player, string requestId)
    {
        for (var attempt = 0; attempt < MaxClientRetries; attempt++)
        {
            var response = await player.PostAsync(IapModule.DeliverParkedRoute, new IapWire.IapDeliverParkedRequest(), requestId);
            if (response.IsSuccessStatusCode)
            {
                var command = await response.ReadProtobufAsync<GameServer.Protocol.Core.V1.CommandResponse>();
                command.Code.ShouldBe("OK");
                return IapWire.IapDeliverParkedResult.Parser.ParseFrom(command.Result).Delivered.Count;
            }

            (await response.ReadErrorAsync()).Code.ShouldBe("CONCURRENT_UPDATE");
        }

        throw new ShouldAssertException($"iap.deliver_parked still answered CONCURRENT_UPDATE after {MaxClientRetries} attempts.");
    }

    private static async Task<string> DiscardRetryingAsync(HttpClient gm, string route, string parkedId, string requestId)
    {
        for (var attempt = 0; attempt < MaxClientRetries; attempt++)
        {
            var response = await gm.PostCommandAsync(route, new { parkedId, reason = "refunded in Play Console" }, requestId);
            if ((int)response.StatusCode != 409)
            {
                var body = await Task.FromResult(response).ShouldBeAsync(200);
                return body["code"]!.GetValue<string>();
            }
        }

        throw new ShouldAssertException($"iap.discard_parked still answered 409 after {MaxClientRetries} attempts.");
    }

    private Task<IapWire.IapState> IapAsync() => IapAsync(_player);

    private static async Task<IapWire.IapState> IapAsync(GamePlayer player) =>
        IapWire.IapState.Parser.ParseFrom((await player.SnapshotAsync()).Sections.Single(s => s.Id == IapAggregates.Iap).Payload);

    private IReadOnlyList<JsonObject> Audits() => Audits(_player);

    private IReadOnlyList<JsonObject> Audits(GamePlayer player) =>
        _host.Store.All(GmModule.AuditCollection).Select(d => d.Content)
            .Where(d => d["kind"]?.GetValue<string>() == GameServer.Commands.AuditExtensions.OutboxKind && d["playerId"]?.GetValue<string>() == player.PlayerId)
            .ToArray();
}
