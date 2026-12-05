using System.Globalization;
using System.Text.RegularExpressions;
using GameServer.Actors;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Sample.Counter.Adapters;
using SampleGame;
using SampleGame.Adapters;
using Shouldly;
using Wire = SampleGame.Protocol.V1;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 016 T052 (FR-034, SC-005, research R14, VERIFY V7): for the same actor, player, request id, receipt id, config version and
/// time, the receipt the host stores and the receipt the kit double measures with the runner's builder have the same size (0 bytes
/// difference): the sample <c>shop.buy</c> and <c>battle.end</c> (full game), a seeding account creation and the sample
/// initializer's creation (T064). Slice 022 T043 (FR-033, SC-003): the kit's size is read from
/// <c>PreviewCommit(...).ReceiptBytes</c> / <c>PreviewAccountCreation().ReceiptBytes</c> (and the written aggregates' document sizes
/// from <c>Aggregates</c>); only the Dev command case still parses the <c>CheckCommit</c> line, as a cross-check.
/// </summary>
public sealed partial class ReceiptParityTests
{
    /// <summary>The stored receipt must not change after the commit (the inline relay marks the outbox relayed).</summary>
    private static void NoInlineRelay(Dictionary<string, string?> settings) => settings["GameServer:Outbox:InlineRelayEnabled"] = "false";

    [Fact]
    public async Task The_shop_buy_receipt_measures_the_same_in_the_host_and_the_double()
    {
        await using var host = await GameHttp.StartGameAsync(settings: NoInlineRelay);
        var (player, _) = await host.NewPlayerAsync();
        (await player.CheatAsync("gold", 1000)).Code.ShouldBe("OK");
        var request = new BuyItemCommand("potion_pack", 2);

        var run = await MeasureAsync(host, player, BuyItemHandler.Operation, request, () => player.BuyAsync(request.ShopItemId, request.Quantity, RequestId));

        run.Measured.ShouldBe(run.Stored);
        run.Aggregates.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task The_battle_end_receipt_measures_the_same_in_the_host_and_the_double()
    {
        await using var host = await GameHttp.StartGameAsync(settings: NoInlineRelay);
        var (player, _) = await host.NewPlayerAsync();
        var battleId = Wire.StartBattleResult.Parser.ParseFrom((await player.StartBattleAsync(1)).Result).BattleId;
        var request = new EndBattleCommand(battleId, Won: true);

        var run = await MeasureAsync(host, player, EndBattleHandler.Operation, request, () => player.EndBattleAsync(battleId, won: true, RequestId));

        run.Stored.ShouldBeGreaterThan(0);
        run.Measured.ShouldBe(run.Stored);
    }

    /// <summary>
    /// Slice 027 T052 (FR-050): on the committed SampleHost config a won battle also writes the hidden, unledgered <c>gold_earned</c>
    /// (the <c>hiddenBalances</c> member of the stored wallet) and the trophies; host and double still measure the same receipt.
    /// </summary>
    [Fact]
    public async Task A_battle_end_with_the_hidden_gold_counter_measures_the_same_in_the_host_and_the_double()
    {
        await using var host = await GameHttp.StartSampleHostAsync(settings: NoInlineRelay);
        var (player, _) = await host.NewPlayerAsync();
        var battleId = Wire.StartBattleResult.Parser.ParseFrom((await player.StartBattleAsync(1)).Result).BattleId;
        var request = new EndBattleCommand(battleId, Won: true);

        var run = await MeasureAsync(host, player, EndBattleHandler.Operation, request, () => player.EndBattleAsync(battleId, won: true, RequestId));

        run.Measured.ShouldBe(run.Stored);
        var wallet = host.Store.Peek(new DocumentKey(EconomyAggregates.WalletDescriptor.Collection, player.PlayerId)).ShouldNotBeNull();
        wallet["state"]!["hiddenBalances"]!["gold_earned"]!.GetValue<long>().ShouldBeGreaterThan(0);
    }

    [Fact]
    public async Task The_creation_receipt_measures_the_same_in_the_host_and_the_double()
    {
        var behaviour = StartingStateBehaviour.Grant(250);
        await using var host = await SampleTestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule<EconomyModule>().AddModule(new StartingStateModule()),
            settings: NoInlineRelay,
            services: s => s.AddSingleton(behaviour));
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        login.IsNewPlayer.ShouldBeTrue();
        var (key, receipt) = host.Store.All(ReceiptDocument.Collection)
            .Single(d => d.Content["playerId"]!.GetValue<string>() == login.PlayerId && d.Content["operation"]!.GetValue<string>() == AccountCreation.Operation);
        var stored = ReceiptDocument.SizeOf(receipt);

        var context = CommandContextDouble.ForAccountInitializer(StartingStateModule.InitializerName, new StartingStateModule(), new EconomyModule());
        Configure(context, host, ReceiptDocument.FromJson(key, receipt), ActorType.System);
        var initializer = ActivatorUtilities.CreateInstance<StartingStateInitializer>(host.Services);
        (await initializer.InitializeAsync(context)).ShouldBeNull();

        var preview = context.PreviewAccountCreation();
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        preview.ReceiptBytes.ShouldBe(stored);
        preview.ResultBytes.ShouldBe(0);
        preview.OutputLimitsChecked.ShouldBeTrue();
        ShouldMatchStoredAggregates(host, login.PlayerId, preview.Aggregates);
    }

    /// <summary>Slice 016 T064: the sample initializer <c>sample.starting_gold</c> on a config with <c>account.json</c> (SC-005 sample row).</summary>
    [Fact]
    public async Task The_sample_starting_gold_creation_receipt_measures_the_same_in_the_host_and_the_double()
    {
        using var seeded = new SeededConfig()
            .With(SampleAccountInitializer.ConfigFile, """{"startingGold": 100}""")
            .Manifest(m =>
            {
                m["files"]!.AsArray().Add(SampleAccountInitializer.ConfigFile);
                return m;
            });
        await using var host = await GameHttp.StartGameAsync(settings: s =>
        {
            NoInlineRelay(s);
            seeded.Apply(s);
        });
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        login.IsNewPlayer.ShouldBeTrue();
        var (key, receipt) = host.Store.All(ReceiptDocument.Collection)
            .Single(d => d.Content["playerId"]!.GetValue<string>() == login.PlayerId && d.Content["operation"]!.GetValue<string>() == AccountCreation.Operation);
        var stored = ReceiptDocument.SizeOf(receipt);

        var context = CommandContextDouble.ForAccountInitializer(SampleAccountInitializer.Name, new EconomyModule(), new SampleGameModule());
        Configure(context, host, ReceiptDocument.FromJson(key, receipt), ActorType.System);
        var initializer = ActivatorUtilities.CreateInstance<SampleAccountInitializer>(host.Services);
        (await initializer.InitializeAsync(context)).ShouldBeNull();

        var preview = context.PreviewAccountCreation();
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        preview.ReceiptBytes.ShouldBe(stored);
        ShouldMatchStoredAggregates(host, login.PlayerId, preview.Aggregates);
    }

    /// <summary>
    /// Slice 021 review m2: a Dev command's receipt carries the runner's <c>dev_command</c> outbox entry; the double adds the same
    /// entry, so it measures the stored size, and a limit one byte below it is reported (the entry is about 200 bytes). Slice 022
    /// FR-033: the one cross-check of the parsed <c>CheckCommit</c> line against <c>PreviewCommit(...).ReceiptBytes</c>; the preview's
    /// outbox ends with the <c>dev_command</c> entry while the double's own outbox never gets it.
    /// </summary>
    [Fact]
    public async Task A_dev_command_receipt_measures_the_same_in_the_host_and_the_double_with_its_dev_command_entry()
    {
        await using var host = await SampleTestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule<EconomyModule>().AddModule<CheatModule>(),
            settings: NoInlineRelay);
        var request = new CheatGrantCommand("gold", 5);
        var actor = new ActorContext("p-dev", ActorType.Player, "p-dev", "test", "test", new HashSet<string>(), "corr-dev");
        var execution = await host.Services.GetRequiredService<ICommandRunner>().ExecuteAsync(
            new CommandInvocation(CheatGrantHandler.Operation, actor, RequestId, new string('a', 64), request, _ => [1]), // SHA-256 hex length, as the HTTP path
            CancellationToken.None);
        var key = ReceiptDocument.KeyFor(execution.ReceiptId!);
        var json = host.Store.Peek(key).ShouldNotBeNull();
        json["outbox"]!.AsArray().ShouldContain(e => e!["payload"]!["event"]!.GetValue<string>() == "dev_command");
        var stored = ReceiptDocument.SizeOf(json);
        var receipt = ReceiptDocument.FromJson(key, json);

        async Task<(IReadOnlyList<string> Lines, CommitPreview Preview)> CheckAsync(int receiptMaxBytes)
        {
            var context = CommandContextDouble.Create(CheatGrantHandler.Operation, new IdentityModule(), new EconomyModule(), new CheatModule());
            Configure(context, host, receipt, ActorType.Player);
            context.WithCommandSettings(new CommandSettings { ReceiptMaxBytes = receiptMaxBytes, ResultCompactMaxBytes = 16 * 1024 });
            var registration = host.Services.GetRequiredService<ModuleRegistry>().GetCommand(CheatGrantHandler.Operation);
            var handler = ActivatorUtilities.CreateInstance(host.Services, registration.HandlerType);
            var outcome = await registration.InvokeAsync(handler, request, context);
            var outbox = context.Outbox.ToArray();
            var lines = context.CheckCommit(outcome, _ => [1]);
            var preview = context.PreviewCommit(outcome, _ => [1]);
            context.Outbox.ShouldBe(outbox, "the check and the preview measure the dev_command entry on a copy (review r2 m2)");
            context.Outbox.ShouldNotContain(e => e.Payload!["event"]!.GetValue<string>() == "dev_command");
            context.CheckCommit(outcome, _ => [1]).ShouldBe(lines, "a second check measures the same");
            preview.Violations.ShouldBe(lines);
            return (lines, preview);
        }

        var (lines, preview) = await CheckAsync(1);
        preview.ReceiptBytes.ShouldBe(stored);
        MeasuredBytes(lines).ShouldBe(preview.ReceiptBytes!.Value, "the line and the preview come from one measure");
        preview.Commits.ShouldBeFalse();
        preview.Outbox.ShouldBeEmpty("a broken rule commits nothing");

        var fits = await CheckAsync(stored);
        fits.Lines.ShouldBeEmpty();
        fits.Preview.Commits.ShouldBeTrue();
        fits.Preview.ReceiptBytes.ShouldBe(stored);
        fits.Preview.Outbox[^1].Payload!["event"]!.GetValue<string>().ShouldBe("dev_command");
        json["outbox"]!.AsArray().Count.ShouldBe(fits.Preview.Outbox.Count);

        (await CheckAsync(stored - 1)).Preview.ReceiptBytes.ShouldBe(stored);
    }

    /// <summary>
    /// Slice 023 T017 (FR-003, FR-006): a parked purchase (committed with <c>PURCHASE_PARKED</c>: claim, <c>iap</c> write, payment
    /// record) and the delivery that grants it measure the same in the host and the double.
    /// </summary>
    [Fact]
    public async Task A_parked_purchase_and_its_delivery_measure_the_same_in_the_host_and_the_double()
    {
        await using var host = await GameHttp.StartGameAsync(settings: NoInlineRelay);
        var (player, _) = await host.NewPlayerAsync();
        (await player.CheatAsync("gem", 1_000_000)).Code.ShouldBe("OK");
        var purchase = new IapPurchaseCommand(new VerifiedPurchase(true, "google", "gems_100", "parity-1", "GPA.parity-1", null) { IsTest = true });

        var parked = await MeasureAsync(
            host, player, IapPurchaseHandler.Operation, purchase, () => player.IapAsync("google", "gems_100", "valid:parity-1", RequestId), "PURCHASE_PARKED");

        parked.Measured.ShouldBe(parked.Stored);
        parked.Aggregates.Select(a => a.AggregateId).ShouldBe([IapAggregates.Iap]);
        (await player.BuyAsync("sword", 2)).Code.ShouldBe("OK");
        var delivery = await MeasureAsync(
            host,
            player,
            IapDeliverParkedHandler.Operation,
            new IapDeliverParkedCommand(),
            () => player.CommandAsync(IapModule.DeliverParkedRoute, new GameServer.Modules.Iap.Protocol.V1.IapDeliverParkedRequest(), RequestId));

        delivery.Measured.ShouldBe(delivery.Stored);
        delivery.Aggregates.Select(a => a.AggregateId).ShouldBe([EconomyAggregates.Wallet, IapAggregates.Iap]);
    }

    /// <summary>
    /// Slice 024 T052 (FR-017): a stage bundle sold by the sample's self-granting resolver on the SampleHost composition and config
    /// measures the same in the host and the double built from the same <c>IapModule</c> and given the request's scope with
    /// <c>WithScopeOf(new IapPurchaseScope(…), command)</c>.
    /// </summary>
    [Fact]
    public async Task A_self_granting_purchase_measures_the_same_in_the_host_and_the_double()
    {
        await using var host = await GameHttp.StartSampleHostAsync(settings: NoInlineRelay);
        var (player, _) = await host.NewPlayerAsync();
        var purchase = new IapPurchaseCommand(new VerifiedPurchase(true, "google", "stage_bundle", "parity-2", "GPA.parity-2", null) { IsTest = true });

        var run = await MeasureAsync(
            host, player, IapPurchaseHandler.Operation, purchase, () => player.IapAsync("google", "stage_bundle", "valid:parity-2", RequestId), selfGranting: true);

        run.Measured.ShouldBe(run.Stored);
        run.Aggregates.Select(a => a.AggregateId).ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap], ignoreOrder: true);
    }

    /// <summary>
    /// The double changes by exactly the length difference of a configured value (here a longer config version; characters the JSON
    /// writer escapes, such as "+", count as their escaped length on both sides).
    /// </summary>
    [Fact]
    public async Task A_longer_config_version_changes_the_measure_by_its_length_difference()
    {
        await using var host = await GameHttp.StartGameAsync(settings: NoInlineRelay);
        var (player, _) = await host.NewPlayerAsync();
        (await player.CheatAsync("gold", 1000)).Code.ShouldBe("OK");
        var request = new BuyItemCommand("potion_pack", 1);
        var run = await MeasureAsync(host, player, BuyItemHandler.Operation, request, () => player.BuyAsync(request.ShopItemId, 1, RequestId));
        run.Measured.ShouldBe(run.Stored);

        var longer = new LongerVersionConfig(host.Services.GetRequiredService<IGameConfig>(), "-longer");
        var remeasured = await MeasureDoubleAsync(host, player.PlayerId, BuyItemHandler.Operation, request, run, longer);

        remeasured.ReceiptBytes.ShouldBe(run.Stored + "-longer".Length);
    }

    private const string RequestId = "3f2a9c1e-7b11-4d2a-9c0d-5e6f7a8b9c0d";

    private static async Task<Run> MeasureAsync(
        TestHost host,
        GamePlayer player,
        string operation,
        object request,
        Func<Task<CommandResponse>> send,
        string expectedCode = "OK",
        bool selfGranting = false)
    {
        var before = await LoadAsync(host, player.PlayerId, operation);
        var response = await send();
        response.Code.ShouldBe(expectedCode);
        var receipt = host.Store.Peek(ReceiptDocument.KeyFor(response.ReceiptId)).ShouldNotBeNull();
        var run = new Run(ReceiptDocument.FromJson(ReceiptDocument.KeyFor(response.ReceiptId), receipt), before, response.Result.ToByteArray(), ReceiptDocument.SizeOf(receipt), 0, []);
        var preview = await MeasureDoubleAsync(host, player.PlayerId, operation, request, run, host.Services.GetRequiredService<IGameConfig>(), selfGranting);
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        preview.ResultBytes.ShouldBe(run.Result.Length);
        ShouldMatchStoredAggregates(host, player.PlayerId, preview.Aggregates);
        return run with { Measured = preview.ReceiptBytes!.Value, Aggregates = preview.Aggregates };
    }

    /// <summary>Every aggregate the preview measures has exactly the size of the document the host stored for it.</summary>
    private static void ShouldMatchStoredAggregates(TestHost host, string playerId, IReadOnlyList<AggregateSizePreview> aggregates)
    {
        var registry = host.Services.GetRequiredService<ModuleRegistry>();
        foreach (var aggregate in aggregates)
        {
            var key = AggregateDocumentSerializer.KeyFor(registry.GetAggregate(aggregate.AggregateId), playerId);
            aggregate.DocumentBytes.ShouldBe(ReceiptDocument.SizeOf(host.Store.Peek(key).ShouldNotBeNull()), aggregate.AggregateId);
        }
    }

    /// <summary>
    /// Runs the host's handler in the double, configured with the stored receipt's inputs and the state before the command. With
    /// <paramref name="selfGranting"/> the double is built from SampleHost's IAP module and runs on the purchase's request scope.
    /// </summary>
    private static async Task<CommitPreview> MeasureDoubleAsync(
        TestHost host,
        string playerId,
        string operation,
        object request,
        Run run,
        IGameConfig config,
        bool selfGranting = false)
    {
        var iap = selfGranting ? GameHttp.SampleHostIap() : new IapModule();
        var context = CommandContextDouble.Create(operation, new IdentityModule(), new EconomyModule(), iap, new SampleGameModule(), new CounterModule());
        run.Receipt.PlayerId.ShouldBe(playerId);
        Configure(context, host, run.Receipt, ActorType.Player);
        context.WithConfig(config);
        if (selfGranting)
        {
            var scope = new IapPurchaseScope(
                host.Services.GetRequiredService<IapPurchaseScopeSettings>(), host.Services.GetRequiredService<IIapSelfGrantingResolver>());
            context.WithScopeOf(scope, (IapPurchaseCommand)request);
        }

        foreach (var loaded in run.Before.Values.Where(l => l.Document is not null))
        {
            SeedAt(context, loaded);
        }

        var registration = host.Services.GetRequiredService<ModuleRegistry>().GetCommand(operation);
        var handler = ActivatorUtilities.CreateInstance(host.Services, registration.HandlerType);
        var outcome = await registration.InvokeAsync(handler, request, context);
        return context.PreviewCommit(outcome, _ => run.Result);
    }

    /// <summary>
    /// The double with the inputs of the stored receipt: its player as actor of <paramref name="actorType"/>, the host's game and
    /// environment (slice 019: no longer stored), the correlation id (stored only when it differs from the request id), request and
    /// receipt id (the key), config and commit time.
    /// </summary>
    private static void Configure(CommandContextDouble context, TestHost host, ReceiptDocument receipt, ActorType actorType)
    {
        var options = host.Services.GetRequiredService<GameServer.Platform.GameServerOptions>();
        context
            .WithActor(new ActorContext(receipt.PlayerId, actorType, receipt.PlayerId, options.GameId, options.EnvironmentId, new HashSet<string>(), receipt.EffectiveCorrelationId))
            .WithRequestId(receipt.RequestId)
            .WithReceiptId(receipt.ReceiptId)
            .WithConfig(host.Services.GetRequiredService<IGameConfig>())
            .At(receipt.CommittedAt)
            .WithCommandSettings(new CommandSettings { ResultCompactMaxBytes = 16 * 1024 });
    }

    private static void SeedAt(CommandContextDouble context, LoadedAggregate loaded) =>
        typeof(CommandContextDouble).GetMethods()
            .Single(m => m.Name == nameof(CommandContextDouble.Seed) && m.GetParameters().Length == 3)
            .MakeGenericMethod(loaded.Descriptor.StateType)
            .Invoke(context, [loaded.Descriptor.AggregateId, loaded.State, loaded.Rev]);

    /// <summary>The aggregates of the command's Touches ∪ Reads as the runner will load them.</summary>
    private static async Task<Dictionary<string, LoadedAggregate>> LoadAsync(TestHost host, string playerId, string operation)
    {
        var registry = host.Services.GetRequiredService<ModuleRegistry>();
        var serializer = host.Services.GetRequiredService<AggregateDocumentSerializer>();
        var descriptor = registry.GetCommand(operation).Descriptor;
        var result = new Dictionary<string, LoadedAggregate>(StringComparer.Ordinal);
        foreach (var aggregate in descriptor.Touches.Concat(descriptor.Reads).Distinct(StringComparer.Ordinal).Select(registry.GetAggregate))
        {
            var document = await host.Store.GetAsync(AggregateDocumentSerializer.KeyFor(aggregate, playerId), CancellationToken.None);
            result[aggregate.AggregateId] = serializer.Load(aggregate, playerId, document);
        }

        return result;
    }

    /// <summary>The receipt size parsed from the double's line (the Dev case's cross-check with a 1-byte limit; nowhere else).</summary>
    private static int MeasuredBytes(IReadOnlyList<string> lines)
    {
        var line = lines.ShouldHaveSingleItem();
        var match = ReceiptBytes().Match(line);
        match.Success.ShouldBeTrue(line);
        return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
    }

    [GeneratedRegex(@"receipt would be (\d+) bytes")]
    private static partial Regex ReceiptBytes();

    /// <summary>One command through the host: its stored receipt, the state before it, the encoded result and both sizes.</summary>
    private sealed record Run(
        ReceiptDocument Receipt,
        Dictionary<string, LoadedAggregate> Before,
        byte[] Result,
        int Stored,
        int Measured,
        IReadOnlyList<AggregateSizePreview> Aggregates);

    /// <summary>The host's config with a longer version label (everything else the same).</summary>
    private sealed class LongerVersionConfig(IGameConfig inner, string suffix) : IGameConfig
    {
        public string ConfigVersion => inner.ConfigVersion + suffix;

        public string ClientConfigVersion => inner.ClientConfigVersion;

        public string Label => inner.Label;

        public IReadOnlyCollection<string> FileNames => inner.FileNames;

        public IReadOnlyCollection<string> ClientVisibleFiles => inner.ClientVisibleFiles;

        public bool HasFile(string name) => inner.HasFile(name);

        public ReadOnlyMemory<byte> GetFileBytes(string name) => inner.GetFileBytes(name);

        public System.Text.Json.Nodes.JsonNode GetFileJson(string name) => inner.GetFileJson(name);

        public T GetFile<T>(string name) => inner.GetFile<T>(name);
    }
}
