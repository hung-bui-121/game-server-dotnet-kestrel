using GameServer.Modules.Economy;
using GameServer.Platform.Aggregates;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using CheatGrantRequest = GameServer.Modules.Economy.Protocol.V1.CheatGrantRequest;
using CheatGrantResult = GameServer.Modules.Economy.Protocol.V1.CheatGrantResult;
using WalletWire = GameServer.Modules.Economy.Protocol.V1.WalletState;

namespace SampleGame.Tests;

/// <summary>
/// Slice 027 T022 (FR-014, FR-017, SC-002, US2-1): a <c>clientVisible: false</c> resource never reaches the client — not in a command's
/// <c>updates</c>, not in a replayed response, not in the login or snapshot sections — while the <c>wallet</c> section is still sent
/// when only the hidden resource changed.
/// </summary>
public sealed class EconomyHiddenSectionTests
{
    private const string Resources = """
        {"resources": [
          {"id": "gold", "kind": "currency", "maxQuantity": 1000000000, "displayName": "Gold"},
          {"id": "gem", "kind": "currency", "maxQuantity": 1000000, "displayName": "Gem"},
          {"id": "stat", "kind": "currency", "maxQuantity": 1000000000000000, "displayName": "Stat", "clientVisible": false},
          {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"},
          {"id": "sword", "kind": "item", "maxQuantity": 10, "displayName": "Sword"}
        ]}
        """;

    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_hidden_currency_is_in_no_section_of_a_command_a_replay_a_login_or_a_snapshot(TestStoreKind store)
    {
        using var config = new SeededConfig().With(ResourceCatalog.ConfigFile, Resources);
        await using var host = await SampleTestHost.StartAsync(modules: GameHttp.FullGame, settings: config.Apply, storeKind: store);
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var login = await host.Client().LoginAsync(localId, secret);
        var player = new GamePlayer(host.BearerClient(login.SessionToken), login.PlayerId);
        (await player.CheatAsync("gold", 10)).Code.ShouldBe("OK");

        var requestId = ProtobufHttp.NewRequestId();
        var granted = await player.CommandAsync(CheatModule.GrantRoute, new CheatGrantRequest { Resource = "stat", Quantity = 5 }, requestId);
        var replayed = await player.CommandAsync(CheatModule.GrantRoute, new CheatGrantRequest { Resource = "stat", Quantity = 5 }, requestId);
        var relogin = await host.Client().LoginAsync(localId, secret);

        granted.Code.ShouldBe("OK");
        CheatGrantResult.Parser.ParseFrom(granted.Result).BalanceAfter.ShouldBe(5, "the handler reads the hidden balance");
        Wallet(granted.Updates).ShouldBe(new Dictionary<string, long> { ["gold"] = 10 }, "the wallet section is sent though only the hidden resource changed");
        replayed.Replayed.ShouldBeTrue();
        Wallet(replayed.Updates).ShouldBe(new Dictionary<string, long> { ["gold"] = 10 });
        Wallet(relogin.Sections).ShouldBe(new Dictionary<string, long> { ["gold"] = 10 });
        // The new login replaced the session: the snapshot goes with its token.
        (await new GamePlayer(host.BearerClient(relogin.SessionToken), relogin.PlayerId).WalletAsync()).Balances.ShouldBe(new Dictionary<string, long> { ["gold"] = 10 });
    }

    /// <summary>
    /// 027 review r1 M2: a key of a resource turned hidden after it was granted stays in <c>Balances</c> until the next economy write; the
    /// wallet's client state filter keeps it off the replay, the login and the snapshot meanwhile, and the next write moves it.
    /// </summary>
    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_hidden_resource_left_in_balances_by_a_flip_reaches_no_section(TestStoreKind store)
    {
        using var config = new SeededConfig().With(ResourceCatalog.ConfigFile, Resources);
        await using var host = await SampleTestHost.StartAsync(modules: GameHttp.FullGame, settings: config.Apply, storeKind: store);
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var login = await host.Client().LoginAsync(localId, secret);
        var player = new GamePlayer(host.BearerClient(login.SessionToken), login.PlayerId);
        var requestId = ProtobufHttp.NewRequestId();
        (await player.CommandAsync(CheatModule.GrantRoute, new CheatGrantRequest { Resource = "gold", Quantity = 10 }, requestId)).Code.ShouldBe("OK");

        // As stored before "stat" was turned hidden: in the visible member.
        await host.Services.GetRequiredService<IPlayerAggregateWriter>().UpdateAsync<WalletState>(
            login.PlayerId,
            EconomyAggregates.Wallet,
            wallet => wallet with { Balances = new Dictionary<string, long>(wallet.Balances, StringComparer.Ordinal) { ["stat"] = 7 } },
            CancellationToken.None);

        var replayed = await player.CommandAsync(CheatModule.GrantRoute, new CheatGrantRequest { Resource = "gold", Quantity = 10 }, requestId);
        var relogin = await host.Client().LoginAsync(localId, secret);
        var again = new GamePlayer(host.BearerClient(relogin.SessionToken), relogin.PlayerId);

        replayed.Replayed.ShouldBeTrue();
        Wallet(replayed.Updates).ShouldBe(new Dictionary<string, long> { ["gold"] = 10 }, "a replay maps the current state");
        Wallet(relogin.Sections).ShouldBe(new Dictionary<string, long> { ["gold"] = 10 });
        (await again.WalletAsync()).Balances.ShouldBe(new Dictionary<string, long> { ["gold"] = 10 });

        var next = await again.CommandAsync(CheatModule.GrantRoute, new CheatGrantRequest { Resource = "stat", Quantity = 1 });
        next.Code.ShouldBe("OK");
        CheatGrantResult.Parser.ParseFrom(next.Result).BalanceAfter.ShouldBe(8, "the next write moved the key and kept its balance");
        Wallet(next.Updates).ShouldBe(new Dictionary<string, long> { ["gold"] = 10 });
    }

    /// <summary>
    /// r3 close review M1: while a receipt's outbox is undelivered (inline relay off here), the player's receipt lookup lists the entries
    /// without their payloads, so the ledger event of a hidden resource (resource, delta, balance after) never reaches the player.
    /// </summary>
    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task The_player_receipt_of_a_pending_hidden_grant_carries_no_outbox_payload(TestStoreKind store)
    {
        using var config = new SeededConfig().With(ResourceCatalog.ConfigFile, Resources);
        await using var host = await SampleTestHost.StartAsync(
            modules: GameHttp.FullGame,
            settings: s =>
            {
                config.Apply(s);
                s["GameServer:Outbox:InlineRelayEnabled"] = "false";
            },
            storeKind: store);
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var player = new GamePlayer(host.BearerClient(login.SessionToken), login.PlayerId);
        var granted = await player.CommandAsync(CheatModule.GrantRoute, new CheatGrantRequest { Resource = "stat", Quantity = 5 });
        granted.Code.ShouldBe("OK");

        var response = await player.Client.GetAsync($"/api/v1/player/receipts/{granted.ReceiptId}");
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadAsByteArrayAsync();

        var view = ReceiptView.Parser.ParseFrom(body);
        view.Outbox.ShouldNotBeEmpty("the entries are still pending: the lookup lists them");
        view.Outbox.ShouldAllBe(e => e.EntryId.Length > 0 && e.Kind.Length > 0 && e.PayloadJson.Length == 0);
        var text = System.Text.Encoding.UTF8.GetString(body);
        foreach (var leak in new[] { "\"stat\"", "balanceAfter", "delta", "\"resource\"" })
        {
            text.ShouldNotContain(leak, Case.Sensitive, "no payload field reaches the player");
        }
    }

    private static Dictionary<string, long> Wallet(IEnumerable<SectionUpdate> updates) =>
        WalletWire.Parser.ParseFrom(updates.Single(u => u.Id == EconomyAggregates.Wallet).Payload).Balances.ToDictionary();

    private static Dictionary<string, long> Wallet(IEnumerable<Section> sections) =>
        WalletWire.Parser.ParseFrom(sections.Single(s => s.Id == EconomyAggregates.Wallet).Payload).Balances.ToDictionary();
}
