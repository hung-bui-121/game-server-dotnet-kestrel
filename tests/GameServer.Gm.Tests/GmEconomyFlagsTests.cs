using System.Text.Json.Nodes;
using GameServer.Modules.Economy;
using GameServer.Modules.Gm;
using GameServer.Platform.Aggregates;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Gm.Tests;

/// <summary>
/// Slice 027 T034 (FR-045, FR-046, US3-4, US4-1, US4-2, US5-2): the GM resource options label hidden and retired resources;
/// <c>economy.adjust</c> refuses a positive delta on a retired resource, debits it down to 0, writes no ledger record for an unledgered
/// resource (the audit stays), and spends a balance above a lowered cap.
/// </summary>
public sealed class GmEconomyFlagsTests : IAsyncLifetime
{
    private const string Resources = """
        {"resources": [
          {"id": "gold", "kind": "currency", "maxQuantity": 1000000000, "displayName": "Gold"},
          {"id": "gem", "kind": "currency", "maxQuantity": 1000000, "displayName": "Gem"},
          {"id": "capped", "kind": "currency", "maxQuantity": 10, "displayName": "Capped"},
          {"id": "stat", "kind": "currency", "maxQuantity": 1000000, "displayName": "Stat", "clientVisible": false, "ledger": false},
          {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"},
          {"id": "sword", "kind": "item", "maxQuantity": 10, "displayName": "Sword"},
          {"id": "old_key", "kind": "item", "maxQuantity": 10, "displayName": "Old key", "retired": true},
          {"id": "ghost", "kind": "item", "maxQuantity": 10, "displayName": "Ghost", "clientVisible": false, "retired": true}
        ]}
        """;

    private SeededConfig _config = null!;
    private TestHost _host = null!;
    private GamePlayer _player = null!;

    public async ValueTask InitializeAsync()
    {
        _config = new SeededConfig().With(ResourceCatalog.ConfigFile, Resources);
        _host = await GmTestHost.StartAsync(settings: _config.Apply);
        _player = await _host.NewPlayerAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        _config.Dispose();
    }

    private string AdjustRoute => EconomyModule.AdjustRoute.Replace("{playerId}", _player.PlayerId, StringComparison.Ordinal);

    [Fact]
    public async Task Resource_options_label_hidden_and_retired_resources_still_sorted_by_id()
    {
        var support = await _host.GmClientAsync("support");

        var body = await support.GetAsync(EconomyRoutes.ResourceOptionsTemplate).ShouldBeAsync(200);

        body["items"]!.AsArray().Select(i => (i!["value"]!.GetValue<string>(), i["label"]!.GetValue<string>())).ShouldBe(
        [
            ("capped", "Capped"),
            ("gem", "Gem"),
            ("ghost", "Ghost (hidden, retired)"),
            ("gold", "Gold"),
            ("old_key", "Old key (retired)"),
            ("potion", "Potion"),
            ("stat", "Stat (hidden)"),
            ("sword", "Sword"),
        ]);
    }

    [Fact]
    public async Task A_positive_delta_on_a_retired_resource_is_refused_and_writes_nothing()
    {
        var gm = await _host.GmClientAsync("econ");

        var response = await gm.PostCommandAsync(AdjustRoute, new { resource = "old_key", delta = 1, reason = "test" }).ShouldBeAsync(200);

        response["code"]!.GetValue<string>().ShouldBe("RESOURCE_RETIRED");
        Audits().ShouldBeEmpty();
    }

    [Fact]
    public async Task A_negative_delta_takes_a_retired_resource_to_zero_with_ledger_and_audit()
    {
        await SeedAsync(inventory: new InventoryState { Items = Values(("old_key", 4)) });
        var gm = await _host.GmClientAsync("econ");

        var response = await gm.PostCommandAsync(AdjustRoute, new { resource = "old_key", delta = -4, reason = "retire vouchers" }).ShouldBeAsync(200);

        response["code"]!.GetValue<string>().ShouldBe("OK");
        response["result"]!["balanceAfter"]!.GetValue<long>().ShouldBe(0);
        (await _player.InventoryAsync()).Items.ShouldNotContainKey("old_key");
        var audit = Audits().ShouldHaveSingleItem();
        audit["payload"]!["before"]!.ToJsonString().ShouldBe("""{"resource":"old_key","balance":4}""");
        audit["payload"]!["after"]!.ToJsonString().ShouldBe("""{"resource":"old_key","balance":0}""");
        Ledger("old_key").ShouldHaveSingleItem()["delta"]!.GetValue<long>().ShouldBe(-4);
    }

    [Fact]
    public async Task An_unledgered_resource_is_audited_without_a_ledger_record()
    {
        var gm = await _host.GmClientAsync("econ");

        var response = await gm.PostCommandAsync(AdjustRoute, new { resource = "stat", delta = 7, reason = "fix counter" }).ShouldBeAsync(200);

        response["code"]!.GetValue<string>().ShouldBe("OK");
        response["result"]!["balanceAfter"]!.GetValue<long>().ShouldBe(7);
        Audits().ShouldHaveSingleItem()["payload"]!["after"]!.ToJsonString().ShouldBe("""{"resource":"stat","balance":7}""");
        Ledger("stat").ShouldBeEmpty();
        (await _player.WalletAsync()).Balances.ShouldNotContainKey("stat");
    }

    [Fact]
    public async Task A_balance_above_a_lowered_cap_can_be_adjusted_down()
    {
        // capped's cap is 10 now; the player kept 50 from a larger cap.
        await SeedAsync(wallet: new WalletState { Balances = Values(("capped", 50)) });
        var gm = await _host.GmClientAsync("econ");

        var down = await gm.PostCommandAsync(AdjustRoute, new { resource = "capped", delta = -5, reason = "spend" }).ShouldBeAsync(200);
        var up = await gm.PostCommandAsync(AdjustRoute, new { resource = "capped", delta = 1, reason = "grant" }).ShouldBeAsync(200);

        down["code"]!.GetValue<string>().ShouldBe("OK");
        down["result"]!["balanceAfter"]!.GetValue<long>().ShouldBe(45);
        up["code"]!.GetValue<string>().ShouldBe("QUANTITY_LIMIT_EXCEEDED");
    }

    private async Task SeedAsync(WalletState? wallet = null, InventoryState? inventory = null)
    {
        var writer = _host.Services.GetRequiredService<IPlayerAggregateWriter>();
        if (wallet is not null)
        {
            await writer.UpdateAsync<WalletState>(_player.PlayerId, EconomyAggregates.Wallet, _ => wallet, CancellationToken.None);
        }

        if (inventory is not null)
        {
            await writer.UpdateAsync<InventoryState>(_player.PlayerId, EconomyAggregates.Inventory, _ => inventory, CancellationToken.None);
        }
    }

    private IReadOnlyList<JsonObject> Audits() =>
        _host.Store.All(GmModule.AuditCollection).Select(d => d.Content).Where(d => d["kind"]?.GetValue<string>() == GameServer.Commands.AuditExtensions.OutboxKind).ToArray();

    private IReadOnlyList<JsonObject> Ledger(string resource) =>
        _host.Analytics.OfEvent(EconomyAnalytics.Ledger.Name).Where(d => d["resource"]!.GetValue<string>() == resource).ToArray();

    private static Dictionary<string, long> Values(params (string Key, long Value)[] entries)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            values[key] = value;
        }

        return values;
    }
}
