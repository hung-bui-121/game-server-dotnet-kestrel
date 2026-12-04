using GameServer.Modules.Economy;
using GameServer.Modules.Economy.Protocol.V1;
using GameServer.Modules.Iap;
using GameServer.Modules.Iap.Protocol.V1;
using GameServer.Modules.Identity;
using GameServer.Platform.Web.Hosting;
using GameServer.Protocol.Core.V1;
using Google.Protobuf;
using Sample.Counter.Adapters;
using SampleGame.Adapters;
using SampleGame.Protocol.V1;

namespace GameServer.Tests.Shared;

/// <summary>A logged-in SampleGame player talking to one instance (HTTP + Protobuf).</summary>
public sealed class GamePlayer(HttpClient client, string playerId)
{
    public HttpClient Client { get; } = client;

    public string PlayerId { get; } = playerId;

    /// <summary>Same session on another instance (shares the store) — ACC-53 runs on two instances.</summary>
    public GamePlayer On(TestHost host, string token) => new(host.BearerClient(token), PlayerId);

    public Task<HttpResponseMessage> PostAsync(string route, IMessage message, string? requestId = null) =>
        Client.PostProtobufAsync(route, message, requestId ?? ProtobufHttp.NewRequestId());

    public async Task<CommandResponse> CommandAsync(string route, IMessage message, string? requestId = null)
    {
        var response = await PostAsync(route, message, requestId);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.ReadErrorAsync();
            throw new InvalidOperationException($"{route} → {(int)response.StatusCode} {error.Code}");
        }

        return await response.ReadProtobufAsync<CommandResponse>();
    }

    public Task<CommandResponse> CheatAsync(string resource, long quantity) =>
        CommandAsync(CheatModule.GrantRoute, new CheatGrantRequest { Resource = resource, Quantity = quantity });

    public Task<CommandResponse> StartBattleAsync(int stage, string? requestId = null) =>
        CommandAsync(SampleGameModule.StartRoute, new StartBattleRequest { Stage = stage }, requestId);

    public Task<CommandResponse> EndBattleAsync(string battleId, bool won, string? requestId = null) =>
        CommandAsync(SampleGameModule.EndRoute, new EndBattleRequest { BattleId = battleId, Won = won }, requestId);

    public Task<CommandResponse> BuyAsync(string shopItemId, int quantity, string? requestId = null) =>
        CommandAsync(SampleGameModule.BuyRoute, new BuyItemRequest { ShopItemId = shopItemId, Quantity = quantity }, requestId);

    public Task<CommandResponse> IapAsync(string store, string productId, string payload, string? requestId = null) =>
        CommandAsync(IapModule.PurchaseRoute, new IapPurchaseRequest { Store = store, ProductId = productId, ReceiptPayload = payload }, requestId);

    public async Task<SnapshotResponse> SnapshotAsync() =>
        await (await Client.PostProtobufAsync("/api/v1/player/snapshot", new SnapshotRequest())).ReadProtobufAsync<SnapshotResponse>();

    public async Task<GameServer.Modules.Economy.Protocol.V1.WalletState> WalletAsync() =>
        GameServer.Modules.Economy.Protocol.V1.WalletState.Parser.ParseFrom((await SnapshotAsync()).Sections.Single(s => s.Id == EconomyAggregates.Wallet).Payload);

    public async Task<GameServer.Modules.Economy.Protocol.V1.InventoryState> InventoryAsync() =>
        GameServer.Modules.Economy.Protocol.V1.InventoryState.Parser.ParseFrom((await SnapshotAsync()).Sections.Single(s => s.Id == EconomyAggregates.Inventory).Payload);

    public async Task<SampleGame.Protocol.V1.BattleState> BattleAsync() =>
        SampleGame.Protocol.V1.BattleState.Parser.ParseFrom((await SnapshotAsync()).Sections.Single(s => s.Id == "battle").Payload);

    public async Task<SampleGame.Protocol.V1.ProgressionState> ProgressionAsync() =>
        SampleGame.Protocol.V1.ProgressionState.Parser.ParseFrom((await SnapshotAsync()).Sections.Single(s => s.Id == "progression").Payload);
}

public static class GameHttp
{
    /// <summary>
    /// All SampleGame modules (Identity, Economy, IAP, SampleGame, Counter), plus Cheat where development tools are allowed
    /// (the rule of SampleHost, FG-010: a Dev module outside Development/Test fails startup).
    /// </summary>
    public static void FullGame(GameServerBuilder builder)
    {
        builder.AddModule<IdentityModule>()
            .AddModule<EconomyModule>()
            .AddModule<IapModule>()
            .AddModule<SampleGameModule>()
            .AddModule<CounterModule>();
        if (builder.Options.AllowsDevelopmentTools)
        {
            builder.AddModule<CheatModule>();
        }
    }

    /// <summary>
    /// The IAP module of SampleHost (slice 024 FR-060): <c>iap.json</c> products plus the stage packs of <c>stage_packs.json</c>, sold
    /// by <see cref="SampleGame.StagePackResolver"/> (keep in step with <c>samples/SampleHost/Program.cs</c>).
    /// </summary>
    public static IapModule SampleHostIap() =>
        new(o => o.UseSelfGrantingResolver<SampleGame.StagePackResolver>(
            mayTouch: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
            mayRead: [SampleGame.SampleGameAggregates.Progression]));

    /// <summary><see cref="FullGame"/> with <see cref="SampleHostIap"/>: the SampleHost composition without the GM module.</summary>
    public static void SampleHostGame(GameServerBuilder builder)
    {
        builder.AddModule<IdentityModule>()
            .AddModule<EconomyModule>()
            .AddModule(SampleHostIap())
            .AddModule<SampleGameModule>()
            .AddModule<CounterModule>();
        if (builder.Options.AllowsDevelopmentTools)
        {
            builder.AddModule<CheatModule>();
        }
    }

    /// <summary><see cref="SampleHostGame"/> on the committed SampleHost config (<c>samples/SampleHost/config</c>, with <c>stage_packs.json</c>).</summary>
    public static Task<TestHost> StartSampleHostAsync(Action<Dictionary<string, string?>>? settings = null, TestStoreKind? storeKind = null) =>
        SampleTestHost.StartAsync(
            modules: SampleHostGame,
            settings: s =>
            {
                s[SeededConfig.ConfigPathKey] = StorageFootprint.SampleHostConfigPath();
                settings?.Invoke(s);
            },
            storeKind: storeKind);

    public static Task<TestHost> StartGameAsync(
        Action<Dictionary<string, string?>>? settings = null,
        GameServer.Platform.LocalStore.InMemoryDocumentStore? store = null,
        GameServer.Platform.Testing.FakeClock? clock = null,
        Action<GameServerBuilder>? extra = null) =>
        SampleTestHost.StartAsync(
            modules: b =>
            {
                FullGame(b);
                extra?.Invoke(b);
            },
            settings: settings,
            store: store,
            clock: clock);

    /// <summary>Logs a new guest in and returns the player plus its token.</summary>
    public static async Task<(GamePlayer Player, string Token)> NewPlayerAsync(this TestHost host)
    {
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        return (new GamePlayer(host.BearerClient(login.SessionToken), login.PlayerId), login.SessionToken);
    }

    /// <summary>
    /// <c>ledger</c> analytics records of a player written to the host's in-memory sink (ECO-06, slice 019 FR-010): fields
    /// (<c>sourceType</c>, <c>resource</c>, <c>delta</c>, …) at the top level next to the envelope (<c>userID</c>, <c>receiptId</c>).
    /// </summary>
    public static IReadOnlyList<System.Text.Json.Nodes.JsonObject> Ledger(this TestHost host, string playerId) =>
        host.Analytics.OfEvent(EconomyAnalytics.Ledger.Name)
            .Where(d => d["userID"]?.GetValue<string>() == playerId)
            .ToArray();

    public static long LedgerSum(this TestHost host, string playerId, string resource) =>
        host.Ledger(playerId)
            .Where(d => d["resource"]!.GetValue<string>() == resource)
            .Sum(d => d["delta"]!.GetValue<long>());
}
