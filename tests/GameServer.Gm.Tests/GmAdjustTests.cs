using System.Text.Json.Nodes;
using GameServer.Modules.Economy;
using GameServer.Modules.Gm;
using GameServer.Platform.Outbox;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using SampleGame.Adapters;
using Shouldly;

namespace GameServer.Gm.Tests;

/// <summary>Resource adjustment and progression edit with audit (US3: GM-03, SEC-14, ACC-27, ACC-45).</summary>
public sealed class GmAdjustTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private GamePlayer _player = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await GmTestHost.StartAsync();
        _player = await _host.NewPlayerAsync();
        await _player.CheatAsync("gold", 50);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private string PlayerId => _player.PlayerId;

    private string AdjustRoute => AdjustRouteFor(PlayerId);

    private string ProgressionRoute => SampleGameModule.GmProgressionRoute.Replace("{playerId}", PlayerId, StringComparison.Ordinal);

    private static string AdjustRouteFor(string playerId) => EconomyModule.AdjustRoute.Replace("{playerId}", playerId, StringComparison.Ordinal);

    /// <summary>Player audit entries (staff changes, e.g. the bootstrap seed, are audited in the same collection).</summary>
    private IReadOnlyList<JsonObject> Audits() =>
        _host.Store.All(GmModule.AuditCollection).Select(d => d.Content).Where(d => d["kind"]?.GetValue<string>() == GameServer.Commands.AuditExtensions.OutboxKind).ToArray();

    /// <summary><c>ledger</c> analytics records of one source type (slice 019 FR-010).</summary>
    private IReadOnlyList<JsonObject> Ledger(string sourceType) =>
        _host.Analytics.OfEvent(EconomyAnalytics.Ledger.Name).Where(d => d["sourceType"]!.GetValue<string>() == sourceType).ToArray();

    /// <summary>FR-043 (slice 015 T036): GM command responses keep the server version and gain no client version.</summary>
    [Fact]
    public async Task A_gm_command_response_carries_the_server_config_version_only()
    {
        var gm = await _host.GmClientAsync("econ");
        var config = _host.Services.GetRequiredService<GameServer.Config.IGameConfig>();

        var response = await gm.PostCommandAsync(AdjustRoute, new { resource = "gold", delta = 1, reason = "version check" }).ShouldBeAsync(200);

        response["configVersion"]!.GetValue<string>().ShouldBe(config.ConfigVersion);
        response.AsObject().ContainsKey("clientConfigVersion").ShouldBeFalse();
    }

    [Fact]
    public async Task Adjust_changes_the_wallet_with_receipt_ledger_and_a_complete_audit()
    {
        var gm = await _host.GmClientAsync("econ");
        var response = await gm.PostCommandAsync(AdjustRoute, new { resource = "gold", delta = 100, reason = "compensation" }).ShouldBeAsync(200);

        response["code"]!.GetValue<string>().ShouldBe("OK");
        response["result"]!["balanceBefore"]!.GetValue<long>().ShouldBe(50);
        response["result"]!["balanceAfter"]!.GetValue<long>().ShouldBe(150);
        response["updates"]!.AsArray().Select(u => u!["id"]!.GetValue<string>()).ShouldBe(["wallet"]);
        (await _player.WalletAsync()).Balances["gold"].ShouldBe(150);

        var receiptId = response["receiptId"]!.GetValue<string>();
        var receipt = await gm.GetAsync($"/gm/v1/receipts/{receiptId}").ShouldBeAsync(200);
        receipt["actorType"]!.GetValue<string>().ShouldBe("gm");
        receipt["actorId"]!.GetValue<string>().ShouldBe("econ");
        receipt["playerId"]!.GetValue<string>().ShouldBe(PlayerId);

        receipt["receiptId"]!.GetValue<string>().ShouldBe(receiptId);

        // The ledger record names the GM: the actor is not the player (slice 019 FR-010).
        var ledger = Ledger(AdjustResourceHandler.SourceType).ShouldHaveSingleItem();
        ledger["receiptId"]!.GetValue<string>().ShouldBe(receiptId);
        ledger["userID"]!.GetValue<string>().ShouldBe(PlayerId);
        ledger["delta"]!.GetValue<long>().ShouldBe(100);
        ledger["balanceAfter"]!.GetValue<long>().ShouldBe(150);
        ledger["actorId"]!.GetValue<string>().ShouldBe("econ");

        // SEC-14: actor, permission/action, target, reason, before/after (slice 019 FR-013), UTC time, correlation.
        var audit = Audits().ShouldHaveSingleItem();
        audit["actorId"]!.GetValue<string>().ShouldBe("econ");
        audit["payload"]!["actorId"]!.GetValue<string>().ShouldBe("econ");
        audit["payload"]!["permission"]!.GetValue<string>().ShouldBe("resource.adjust");
        audit["payload"]!["action"]!.GetValue<string>().ShouldBe("economy.adjust");
        audit["payload"]!["targetPlayerId"]!.GetValue<string>().ShouldBe(PlayerId);
        audit["playerId"]!.GetValue<string>().ShouldBe(PlayerId);
        audit["payload"]!["reason"]!.GetValue<string>().ShouldBe("compensation");
        audit["receiptId"]!.GetValue<string>().ShouldBe(receiptId);
        audit["payload"]!["before"]!.ToJsonString().ShouldBe("""{"resource":"gold","balance":50}""");
        audit["payload"]!["after"]!.ToJsonString().ShouldBe("""{"resource":"gold","balance":150}""");
        DateTimeOffset.Parse(audit["committedAtUtc"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).ShouldBe(_host.Clock.UtcNow);
        audit["payload"]!["correlationId"]!.GetValue<string>().ShouldNotBeNullOrEmpty();

        var listed = await gm.GetAsync($"/gm/v1/players/{PlayerId}/audit?pageSize=10").ShouldBeAsync(200);
        listed["items"]!.AsArray().Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(null, "gold", 10)]
    [InlineData("  ", "gold", 10)]
    [InlineData("ok", null, 10)]
    public async Task Missing_reason_or_resource_is_400_without_changes(string? reason, string? resource, long delta)
    {
        var gm = await _host.GmClientAsync("econ");
        await gm.PostCommandAsync(AdjustRoute, new { resource, delta, reason }).ShouldBeAsync(400);
        (await _player.WalletAsync()).Balances["gold"].ShouldBe(50);
        Audits().ShouldBeEmpty();
    }

    /// <summary>Slice 017 T023 (FR-027, BC-3): [Required] on resource answers the same 400 as before, now with errors.resource.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task A_blank_resource_is_400_with_the_field_error(string? resource)
    {
        var gm = await _host.GmClientAsync("econ");

        var problem = await gm.PostCommandAsync(AdjustRoute, new { resource, delta = 10, reason = "ok" }).ShouldBeAsync(400);

        problem["code"]!.GetValue<string>().ShouldBe("BAD_REQUEST");
        problem["errors"]!.ToJsonString().ShouldBe("""{"resource":["The resource field is required."]}""");
        (await _player.WalletAsync()).Balances["gold"].ShouldBe(50);
        Audits().ShouldBeEmpty();
    }

    /// <summary>
    /// Review r1 m3: a missing delta is a 400 with errors.delta (before: read as 0), nothing written; the document lists delta as
    /// required.
    /// </summary>
    [Fact]
    public async Task A_missing_delta_is_400_with_the_field_error_and_writes_nothing()
    {
        var gm = await _host.GmClientAsync("econ");
        var receipts = _host.Store.Count(GameServer.Platform.Commands.ReceiptDocument.Collection);

        var problem = await gm.PostCommandAsync(AdjustRoute, new { resource = "gold", reason = "no delta" }).ShouldBeAsync(400);

        problem["errors"]!.ToJsonString().ShouldBe("""{"delta":["The delta field is required."]}""");
        _host.Store.Count(GameServer.Platform.Commands.ReceiptDocument.Collection).ShouldBe(receipts);
        Audits().ShouldBeEmpty();
        (await _player.WalletAsync()).Balances["gold"].ShouldBe(50);
    }

    [Theory]
    [InlineData("diamond", 10, "UNKNOWN_ITEM")]
    [InlineData("gold", -51, "INSUFFICIENT_FUNDS")]
    [InlineData("gold", 0, "INVALID_QUANTITY")]
    public async Task Business_errors_change_nothing(string resource, long delta, string code)
    {
        var gm = await _host.GmClientAsync("econ");
        var response = await gm.PostCommandAsync(AdjustRoute, new { resource, delta, reason = "test" }).ShouldBeAsync(200);
        response["code"]!.GetValue<string>().ShouldBe(code);
        response["receiptId"].ShouldBeNull();
        (await _player.WalletAsync()).Balances["gold"].ShouldBe(50);
        Audits().ShouldBeEmpty();
        Ledger(AdjustResourceHandler.SourceType).ShouldBeEmpty();
    }

    [Fact]
    public async Task Negative_delta_debits()
    {
        var gm = await _host.GmClientAsync("econ");
        var response = await gm.PostCommandAsync(AdjustRoute, new { resource = "gold", delta = -20, reason = "chargeback" }).ShouldBeAsync(200);
        response["result"]!["balanceAfter"]!.GetValue<long>().ShouldBe(30);
        Ledger(AdjustResourceHandler.SourceType).ShouldHaveSingleItem()["delta"]!.GetValue<long>().ShouldBe(-20);
    }

    [Fact]
    public async Task Retry_with_the_same_request_id_replays()
    {
        var gm = await _host.GmClientAsync("econ");
        var requestId = Guid.NewGuid().ToString("D");
        var first = await gm.PostCommandAsync(AdjustRoute, new { resource = "gold", delta = 100, reason = "compensation" }, requestId).ShouldBeAsync(200);
        var second = await gm.PostCommandAsync(AdjustRoute, new { resource = "gold", delta = 100, reason = "compensation" }, requestId).ShouldBeAsync(200);

        second["replayed"]!.GetValue<bool>().ShouldBeTrue();
        second["receiptId"]!.GetValue<string>().ShouldBe(first["receiptId"]!.GetValue<string>());
        second["result"]!["balanceAfter"]!.GetValue<long>().ShouldBe(150);
        (await _player.WalletAsync()).Balances["gold"].ShouldBe(150);
        Audits().Count.ShouldBe(1);

        await gm.PostCommandAsync(AdjustRoute, new { resource = "gold", delta = 999, reason = "compensation" }, requestId).ShouldBeAsync(409);
    }

    [Fact]
    public async Task Mutations_on_unknown_players_are_404_and_write_nothing()
    {
        var gm = await _host.GmClientAsync("econ");
        var problem = await gm.PostCommandAsync(AdjustRouteFor("no-such-player"), new { resource = "gold", delta = 1000, reason = "typo" }).ShouldBeAsync(404);
        problem["code"]!.GetValue<string>().ShouldBe("NOT_FOUND");
        _host.Store.Count("pa_wallet").ShouldBe(1);
        Audits().ShouldBeEmpty();
    }

    [Fact]
    public async Task Command_without_request_id_is_400()
    {
        var gm = await _host.GmClientAsync("econ");
        var response = await gm.PostAsync(AdjustRoute, System.Net.Http.Json.JsonContent.Create(new { resource = "gold", delta = 1, reason = "x" }));
        ((int)response.StatusCode).ShouldBe(400);
    }

    [Fact]
    public async Task Progression_edit_records_before_and_after()
    {
        var gm = await _host.GmClientAsync("operator");
        var response = await gm.PostCommandAsync(ProgressionRoute, new { stage = 3, reason = "support ticket 42" }).ShouldBeAsync(200);
        response["code"]!.GetValue<string>().ShouldBe("OK");
        (await _player.ProgressionAsync()).Stage.ShouldBe(3);

        var audit = Audits().ShouldHaveSingleItem();
        audit["payload"]!["permission"]!.GetValue<string>().ShouldBe("progression.edit");
        audit["payload"]!["action"]!.GetValue<string>().ShouldBe("progression.set");
        audit["payload"]!["before"]!["stage"]!.GetValue<int>().ShouldBe(1);
        audit["payload"]!["after"]!["stage"]!.GetValue<int>().ShouldBe(3);
        audit["payload"]!["reason"]!.GetValue<string>().ShouldBe("support ticket 42");

        await gm.PostCommandAsync(ProgressionRoute, new { reason = "nothing" }).ShouldBeAsync(400);
        await gm.PostCommandAsync(ProgressionRoute, new { level = 0, reason = "bad" }).ShouldBeAsync(400);
        (await gm.PostCommandAsync(ProgressionRoute, new { stage = 999, reason = "too far" }).ShouldBeAsync(200))
            ["code"]!.GetValue<string>().ShouldBe("STAGE_LOCKED");
    }

    [Fact]
    public async Task Audit_is_delivered_by_the_sweeper_when_inline_relay_is_off()
    {
        await using var host = await GmTestHost.StartAsync(s => s["GameServer:Outbox:InlineRelayEnabled"] = "false");
        var gm = await host.GmClientAsync("econ");
        var player = await host.NewPlayerAsync();
        await gm.PostCommandAsync(AdjustRouteFor(player.PlayerId), new { resource = "gold", delta = 5, reason = "late audit" }).ShouldBeAsync(200);
        host.Store.All(GmModule.AuditCollection).Where(d => d.Content["kind"]?.GetValue<string>() == GameServer.Commands.AuditExtensions.OutboxKind).ShouldBeEmpty();

        host.Clock.Advance(TimeSpan.FromSeconds(11));
        (await host.Services.GetRequiredService<OutboxSweeper>().SweepOnceAsync(CancellationToken.None)).ShouldBe(1);
        host.Store.All(GmModule.AuditCollection).Where(d => d.Content["kind"]?.GetValue<string>() == GameServer.Commands.AuditExtensions.OutboxKind).ShouldHaveSingleItem().Content["payload"]!["reason"]!.GetValue<string>().ShouldBe("late audit");
    }
}
