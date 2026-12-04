using GameServer.Commands;
using GameServer.Config;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.TestKit;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 024 T060: the consumer guide §17.6 example ("Selling products from a game table"), compiled and run as written — the resolver
/// (renamed <see cref="GuideStagePackResolver"/>) and the per-product kit test of the guide.
/// </summary>
public sealed class GuideStagePackResolverTests
{
    private static readonly ResourceCatalog Resources = new(
    [
        new ResourceDefinition("gem", ResourceKind.Currency, 1_000_000, "Gem"),
        new ResourceDefinition("potion", ResourceKind.Item, 999, "Potion"),
    ]);

    [Fact]
    public async Task Every_listed_product_commits_inside_its_plan_with_the_guide_test()
    {
        var packs = new StagePackCatalog
        {
            Packs = new Dictionary<string, StagePack>(StringComparer.Ordinal)
            {
                ["google:stage_pack"] = new(100),
                ["google:stage_bundle"] = new(50, 3),
            },
        };
        var resources = Resources;
        var config = TestGameConfig.Empty;
        var iapJson = new IapCatalog { Products = new Dictionary<string, IReadOnlyList<IapGrant>>(StringComparer.Ordinal) };
        var committed = new List<IReadOnlyList<IapGrant>>();

        // The guide's test, as written (plus the line that records what each product granted).
        var resolver = new GuideStagePackResolver(packs, resources);
        foreach (var product in resolver.Products(config))
        {
            var command = new IapPurchaseCommand(new VerifiedPurchase(true, product.Store, product.ProductId, "t-" + product.ProductId, null, null));
            var context = CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), new SampleGameModule(), Module())
                .AsPlayer("p1")
                .Seed(SampleGameAggregates.Progression, new ProgressionState { Stage = 3 })
                .WithScopeOf(new IapPurchaseScope(new IapPurchaseScopeSettings([]), resolver), command);
            var outcome = await new IapPurchaseHandler(iapJson, resources, selfGrantingResolver: resolver).HandleAsync(command, context);
            context.PreviewCommit(outcome, _ => [1]).Commits.ShouldBeTrue(); // DAT-09 here if the plan misses an aggregate it writes
            committed.Add(outcome.Result!.Granted);
        }

        committed.ShouldBe([[new IapGrant("gem", 300)], [new IapGrant("gem", 150), new IapGrant("potion", 3)]]);
    }

    [Fact]
    public async Task A_pack_over_the_gem_cap_is_rejected_and_commits_nothing()
    {
        var packs = new StagePackCatalog { Packs = new Dictionary<string, StagePack>(StringComparer.Ordinal) { ["google:stage_pack"] = new(100) } };
        var resolver = new GuideStagePackResolver(packs, Resources);
        var command = new IapPurchaseCommand(new VerifiedPurchase(true, "google", "stage_pack", "cap", null, null));
        var context = CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), new SampleGameModule(), Module())
            .AsPlayer("p1")
            .Seed(EconomyAggregates.Wallet, new WalletState { Balances = new Dictionary<string, long> { ["gem"] = 1_000_000 } })
            .WithScopeOf(new IapPurchaseScope(new IapPurchaseScopeSettings([]), resolver), command);

        var outcome = await new IapPurchaseHandler(
            new IapCatalog { Products = new Dictionary<string, IReadOnlyList<IapGrant>>(StringComparer.Ordinal) }, Resources, selfGrantingResolver: resolver)
            .HandleAsync(command, context);

        outcome.Error.ShouldBe(EconomyErrors.QuantityLimitExceeded);
        context.PreviewCommit(outcome, _ => [1]).Commits.ShouldBeFalse();
    }

    /// <summary>The IAP module of the host (the guide's registration).</summary>
    private static IapModule Module() =>
        new(o => o.UseSelfGrantingResolver<GuideStagePackResolver>(
            mayTouch: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
            mayRead: [SampleGameAggregates.Progression]));

    /// <summary>Verbatim copy of the consumer guide §17.6 example (keep both in step).</summary>
    public sealed class GuideStagePackResolver(StagePackCatalog packs, ResourceCatalog resources) : IIapSelfGrantingResolver
    {
        public IapGrantPlan? Plan(string store, string productId, IGameConfig config) =>
            packs.Find(store, productId) is { } pack
                ? new IapGrantPlan(EconomyAggregates.TouchesFor(resources, Resources(pack)), [SampleGameAggregates.Progression])
                : null; // not sold from the table: the iap.json way

        public IEnumerable<IapProductKey> Products(IGameConfig config) =>
            packs.Packs.Keys.Select(key => key.Split(':', 2)).Select(parts => new IapProductKey(parts[0], parts[1]));

        public ValueTask<IapSelfGrantOutcome> GrantAsync(IapSelfGrantRequest request, ICommandContext context)
        {
            var pack = packs.Find(request.Purchase.Store, request.Purchase.ProductId)!;
            var stage = context.Get<ProgressionState>(SampleGameAggregates.Progression).Stage;
            List<IapGrant> granted = [new IapGrant("gem", pack.GemPerStage * stage)];
            if (pack.Potion > 0)
            {
                granted.Add(new IapGrant("potion", pack.Potion));
            }

            foreach (var line in granted)
            {
                if (EconomyOperations.Grant(context, resources, line.Resource, line.Quantity, request.Ledger) is { } refused)
                {
                    return ValueTask.FromResult(IapSelfGrantOutcome.Reject(refused)); // nothing commits; the client does not acknowledge
                }
            }

            return ValueTask.FromResult(IapSelfGrantOutcome.Ok(granted));
        }

        private static string[] Resources(StagePack pack) => pack.Potion > 0 ? ["gem", "potion"] : ["gem"];
    }
}
