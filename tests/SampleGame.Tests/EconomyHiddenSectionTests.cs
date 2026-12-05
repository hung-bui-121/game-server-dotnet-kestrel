using GameServer.Modules.Economy;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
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

    private static Dictionary<string, long> Wallet(IEnumerable<SectionUpdate> updates) =>
        WalletWire.Parser.ParseFrom(updates.Single(u => u.Id == EconomyAggregates.Wallet).Payload).Balances.ToDictionary();

    private static Dictionary<string, long> Wallet(IEnumerable<Section> sections) =>
        WalletWire.Parser.ParseFrom(sections.Single(s => s.Id == EconomyAggregates.Wallet).Payload).Balances.ToDictionary();
}
