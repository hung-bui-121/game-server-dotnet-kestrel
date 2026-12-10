using System.Net;
using GameServer.Modules.Iap;
using GameServer.Platform;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using IapWire = GameServer.Modules.Iap.Protocol.V1;
using Wire = SampleGame.Protocol.V1;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 T041..T045 (FR-041..FR-048, SC-004) over HTTP on the in-memory and the File store: a test-only resolver
/// (<see cref="StageGrantResolver"/>; the sample host registers none) grants by the player's unlocked stage with a first-time bonus,
/// runs once per purchase (never for a replay or <c>ALREADY_GRANTED</c>), and a broken answer is <c>INTERNAL</c> with nothing committed.
/// </summary>
public sealed class IapGrantResolverHttpTests
{
    [Theory]
    [InlineData(TestStoreKind.InMemory)]
    [InlineData(TestStoreKind.File)]
    public async Task A_purchase_grants_what_the_resolver_decides_from_game_state_once(TestStoreKind store)
    {
        var probe = new ResolverProbe();
        await using var host = await StartAsync(probe, store);
        var (player, _) = await host.NewPlayerAsync();
        var battleId = Wire.StartBattleResult.Parser.ParseFrom((await player.StartBattleAsync(1)).Result).BattleId;
        (await player.EndBattleAsync(battleId, won: true)).Code.ShouldBe("OK");
        (await player.ProgressionAsync()).Stage.ShouldBe(2);
        var before = await player.WalletAsync();

        var first = await player.IapAsync("google", StageGrantResolver.Product, "valid:stage-1", requestId: "00000000-0000-4000-8000-0000000000a1");

        first.Code.ShouldBe("OK");
        Granted(first).ShouldBe([("gem", 200L), ("gold", StageGrantResolver.FirstTimeGold)]);
        var afterFirst = await player.WalletAsync();
        (afterFirst.Balances["gem"] - before.Balances.GetValueOrDefault("gem")).ShouldBe(200);
        (afterFirst.Balances["gold"] - before.Balances.GetValueOrDefault("gold")).ShouldBe(StageGrantResolver.FirstTimeGold);

        var second = await player.IapAsync("google", StageGrantResolver.Product, "valid:stage-2");
        Granted(second).ShouldBe([("gem", 200L)], "the second purchase of the product has no first-time bonus");
        probe.Calls.ShouldBe(2);

        var replay = await player.IapAsync("google", StageGrantResolver.Product, "valid:stage-1", requestId: "00000000-0000-4000-8000-0000000000a1");
        replay.Result.ShouldBe(first.Result, "the receipt replays the resolver's grants");
        (await player.IapAsync("google", StageGrantResolver.Product, "valid:stage-1")).Code.ShouldBe("ALREADY_GRANTED");
        probe.Calls.ShouldBe(2, "neither a replay nor ALREADY_GRANTED runs the resolver");
        host.LedgerSum(player.PlayerId, "gem").ShouldBe(400);
    }

    [Fact]
    public async Task A_broken_resolver_answer_is_internal_and_commits_nothing_until_fixed()
    {
        var probe = new ResolverProbe { Answer = [] };
        await using var host = await StartAsync(probe);
        var (player, _) = await host.NewPlayerAsync();

        var broken = await player.PostAsync(
            IapModule.PurchaseRoute, new IapWire.IapPurchaseRequest { Store = "google", ProductId = StageGrantResolver.Product, ReceiptPayload = "valid:broken" });

        broken.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await broken.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        host.LogEntries.ShouldContain(e => (e.Message + " " + e.Exception).Contains($"IAP grant resolver {typeof(StageGrantResolver).FullName} returned an empty grant list", StringComparison.Ordinal));
        (await player.WalletAsync()).Balances.GetValueOrDefault("gem").ShouldBe(0);

        probe.Answer = null;
        var fixedAnswer = await player.IapAsync("google", StageGrantResolver.Product, "valid:broken");
        fixedAnswer.Code.ShouldBe("OK", "the claim stayed free: the store's next delivery of the purchase is granted");
        Granted(fixedAnswer).ShouldBe([("gem", 100L), ("gold", StageGrantResolver.FirstTimeGold)]);
    }

    [Fact]
    public async Task A_grant_resolver_returning_an_unledgered_resource_answers_INTERNAL_and_commits_nothing()
    {
        // gold_earned has "ledger": false in the sample resources.json: iap.json may not grant it (IapConfigRules), nor may a resolver,
        // because a paid grant keeps its ledger record.
        var probe = new ResolverProbe { Answer = [new IapGrant("gem", 100), new IapGrant("gold_earned", 50)] };
        await using var host = await StartAsync(probe, sampleHostConfig: true);
        var (player, _) = await host.NewPlayerAsync();

        var broken = await player.PostAsync(
            IapModule.PurchaseRoute, new IapWire.IapPurchaseRequest { Store = "google", ProductId = StageGrantResolver.Product, ReceiptPayload = "valid:unledgered" });

        broken.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await broken.ReadErrorAsync()).Code.ShouldBe("INTERNAL");
        host.LogEntries.ShouldContain(e => (e.Message + " " + e.Exception).Contains(
            $"IAP grant resolver {typeof(StageGrantResolver).FullName} returned the unledgered resource 'gold_earned'", StringComparison.Ordinal));
        (await player.WalletAsync()).Balances.GetValueOrDefault("gem").ShouldBe(0);
        host.LedgerSum(player.PlayerId, "gem").ShouldBe(0);

        probe.Answer = null;
        (await player.IapAsync("google", StageGrantResolver.Product, "valid:unledgered")).Code.ShouldBe("OK", "the claim stayed free");
    }

    [Fact]
    public async Task An_unknown_read_aggregate_fails_the_start_with_the_registry_line()
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                modules: GoogleServiceAccountTests.Game(o => o.UseGrantResolver<StageGrantResolver>(["chapter"])),
                services: s => s.AddSingleton(new ResolverProbe()));
        });

        ex.Violations.ShouldContain(
            "[module iap] command 'iap.purchase' references unknown aggregate 'chapter'. Fix: register the aggregate or fix Touches/Reads.");
    }

    /// <summary>
    /// The test config, or with <paramref name="sampleHostConfig"/> the committed SampleHost config (its <c>resources.json</c> has the
    /// unledgered <c>gold_earned</c>).
    /// </summary>
    private static Task<TestHost> StartAsync(ResolverProbe probe, TestStoreKind? store = null, bool sampleHostConfig = false) =>
        SampleTestHost.StartAsync(
            modules: GoogleServiceAccountTests.Game(o => o.UseGrantResolver<StageGrantResolver>([SampleGameAggregates.Progression])),
            settings: s =>
            {
                if (sampleHostConfig)
                {
                    s[SeededConfig.ConfigPathKey] = StorageFootprint.SampleHostConfigPath();
                }
            },
            services: s => s.AddSingleton(probe),
            storeKind: store);

    private static (string Resource, long Quantity)[] Granted(GameServer.Protocol.Core.V1.CommandResponse response) =>
        [.. IapWire.IapPurchaseResult.Parser.ParseFrom(response.Result).Granted.Select(g => (g.Resource, g.Quantity))];
}
