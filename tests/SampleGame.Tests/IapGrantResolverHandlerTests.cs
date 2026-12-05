using GameServer.Commands;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform.Outbox;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 023 T040..T044 (FR-040..FR-047) on the kit's command-context double: the game's <see cref="IIapGrantResolver"/> reads a
/// declared game aggregate and the framework's purchase count, runs after the claim, its grants are granted or parked and are what
/// commits; invalid output is a programming error. The double is built from <c>new IapModule(o =&gt; o.UseGrantResolver&lt;T&gt;(…))</c>
/// so the per-instance descriptor (Reads) is the one under test.
/// </summary>
public sealed class IapGrantResolverHandlerTests
{
    private const string Player = "p_resolver";

    private static readonly ResourceCatalog Resources = new(
    [
        new ResourceDefinition("gold", ResourceKind.Currency, 1_000_000, "Gold"),
        new ResourceDefinition("gem", ResourceKind.Currency, 1_000, "Gem"),
        new ResourceDefinition("sword", ResourceKind.Item, 10, "Sword"),
        new ResourceDefinition("relic", ResourceKind.Item, 10, "Relic") { Retired = true },
    ]);

    private static readonly IapCatalog Catalog = new()
    {
        Products = new Dictionary<string, IReadOnlyList<IapGrant>>(StringComparer.Ordinal)
        {
            ["google:gems_100"] = [new IapGrant("gem", 100)],
            ["google:starter_pack"] = [new IapGrant("gold", 500), new IapGrant("sword", 1)],
        },
    };

    private readonly ResolverProbe _probe = new();

    [Fact]
    public void The_module_instance_adds_the_resolver_reads_to_iap_purchase()
    {
        var context = Purchase();

        context.Descriptor.Reads.ShouldBe([SampleGameAggregates.Progression]);
        context.Descriptor.Touches.ShouldBe(IapPurchaseHandler.Descriptor.Touches);
        context.Descriptor.MaxClaimMarkers.ShouldBe(IapPurchaseHandler.Descriptor.MaxClaimMarkers);
        new IapModule().Describe().Commands.Single(c => c.Descriptor.Operation == IapPurchaseHandler.Operation).Descriptor.Reads.ShouldBeEmpty();
        Should.Throw<ArgumentException>(() => CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), Module()))
            .Message.ShouldContain($"'{SampleGameAggregates.Progression}'");
    }

    [Fact]
    public async Task The_resolver_grants_by_a_game_aggregate_with_a_first_time_bonus()
    {
        var context = Purchase(stage: 3);

        var outcome = await Handler().HandleAsync(Valid("t1"), context);

        outcome.IsOk.ShouldBeTrue();
        outcome.Result!.Granted.ShouldBe([new IapGrant("gem", 300), new IapGrant("gold", StageGrantResolver.FirstTimeGold)]);
        var preview = context.PreviewCommit(outcome);
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        context.Written<WalletState>(EconomyAggregates.Wallet)!.Balances.ShouldBe(new Dictionary<string, long> { ["gem"] = 300, ["gold"] = 500 });
        Events(preview.Outbox).ShouldBe(["ledger", "ledger", "payment"]);
        context.Written<IapState>(IapAggregates.Iap)!.PurchaseCounts.ShouldBe(new Dictionary<string, long> { ["google:gems_100"] = 1 });
        _probe.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task The_purchase_count_is_the_number_of_earlier_purchases_of_the_product()
    {
        var context = Purchase(stage: 2).Seed(IapAggregates.Iap, new IapState { PurchaseCounts = new Dictionary<string, long> { ["google:gems_100"] = 1 } });

        var outcome = await Handler().HandleAsync(Valid("t2"), context);

        outcome.Result!.Granted.ShouldBe([new IapGrant("gem", 200)], "no first-time bonus on the second purchase");
        context.Written<IapState>(IapAggregates.Iap)!.PurchaseCounts["google:gems_100"].ShouldBe(2);
    }

    [Fact]
    public async Task Resolver_grants_that_do_not_fit_are_parked_with_the_resolver_grants()
    {
        var context = Purchase(stage: 4, gems: 900);

        var outcome = await Handler().HandleAsync(Valid("t3"), context);

        outcome.Error.ShouldBe(IapErrors.PurchaseParked);
        outcome.Result!.Granted.ShouldBeEmpty();
        outcome.Result.Parked.ShouldBe([new IapGrant("gem", 400), new IapGrant("gold", StageGrantResolver.FirstTimeGold)]);
        var preview = context.PreviewCommit(outcome);
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        context.Written<IapState>(IapAggregates.Iap)!.Parked.ShouldHaveSingleItem().Grants
            .ShouldBe([new IapGrant("gem", 400), new IapGrant("gold", StageGrantResolver.FirstTimeGold)]);
        context.Written<WalletState>(EconomyAggregates.Wallet).ShouldBeNull("nothing granted");
    }

    [Fact]
    public async Task The_resolver_is_not_called_for_a_claimed_token_or_a_refusal_before_the_claim()
    {
        var claimed = Purchase().SeedClaim(EconomyOperations.ClaimCollection, "extref::iap_google::t4");
        (await Handler().HandleAsync(Valid("t4"), claimed)).Error.ShouldBe(EconomyErrors.AlreadyGranted);

        var unknown = new IapPurchaseCommand(new VerifiedPurchase(true, "google", "not_configured", "t5", "GPA.t5", null));
        (await Handler().HandleAsync(unknown, Purchase())).Error.ShouldBe(IapErrors.ProductNotConfigured);

        var invalid = new IapPurchaseCommand(VerifiedPurchase.Invalid("google", StageGrantResolver.Product, "test"));
        (await Handler().HandleAsync(invalid, Purchase())).Error.ShouldBe(IapErrors.InvalidReceipt);

        _probe.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task Null_keeps_the_catalog_grants()
    {
        var context = Purchase();

        var outcome = await Handler().HandleAsync(Valid("t6", "starter_pack"), context);

        outcome.Result!.Granted.ShouldBe([new IapGrant("gold", 500), new IapGrant("sword", 1)]);
        _probe.Calls.ShouldBe(1);
    }

    public static TheoryData<string, IapGrant[]> InvalidAnswers => new()
    {
        { "an empty grant list", [] },
        { "the unknown resource 'ruby'", [new IapGrant("ruby", 1)] },

        // Slice 027 T040 (FR-041): a retired resource can never be granted, so the answer is invalid (INTERNAL, nothing committed).
        { "the retired resource 'relic'", [new IapGrant("gem", 1), new IapGrant("relic", 1)] },
        { "quantity 0 of 'gem' (allowed 1..1000)", [new IapGrant("gem", 0)] },
        { "quantity -5 of 'gem' (allowed 1..1000)", [new IapGrant("gem", -5)] },
        { "quantity 11 of 'sword' (allowed 1..10)", [new IapGrant("gem", 1), new IapGrant("sword", 11)] },

        // Review r1 M1: each line fits, the total of one resource does not; it could never be delivered, so it is not parked either.
        { "grants of 'gem' adding up to 1200 (maxQuantity 1000)", [new IapGrant("gold", 1), new IapGrant("gem", 600), new IapGrant("gem", 600)] },

        // Review r1 m3: the list is bounded.
        { $"{IapGrantRequest.MaxGrants + 1} grants (at most {IapGrantRequest.MaxGrants})", [.. Enumerable.Repeat(new IapGrant("gold", 1), IapGrantRequest.MaxGrants + 1)] },
    };

    [Fact]
    public async Task The_most_grants_and_a_total_at_the_cap_are_accepted()
    {
        _probe.Answer = [.. Enumerable.Repeat(new IapGrant("gold", 1), IapGrantRequest.MaxGrants - 2), new IapGrant("gem", 400), new IapGrant("gem", 600)];
        var context = Purchase();

        var outcome = await Handler().HandleAsync(Valid("t7b"), context);

        outcome.Error.ShouldBeNull();
        outcome.Result!.Granted.Count.ShouldBe(IapGrantRequest.MaxGrants);
        context.PreviewCommit(outcome).Commits.ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(InvalidAnswers))]
    public async Task Invalid_resolver_output_throws_naming_the_resolver(string problem, IapGrant[] answer)
    {
        _probe.Answer = answer;
        var context = Purchase();

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await Handler().HandleAsync(Valid("t7"), context));

        ex.Message.ShouldStartWith($"IAP grant resolver {typeof(StageGrantResolver).FullName} returned {problem} for 'google:gems_100'.");
    }

    [Fact]
    public async Task The_context_is_read_only_and_its_seeds_have_their_own_namespace()
    {
        IIapGrantContext? seen = null;
        var context = Purchase(stage: 2);
        var handler = new IapPurchaseHandler(Catalog, Resources, grantResolver: new CapturingResolver(c => seen = c));

        await handler.HandleAsync(Valid("t8"), context);

        seen.ShouldNotBeNull();
        seen.ShouldNotBeAssignableTo<ICommandContext>();
        seen.Actor.PlayerId.ShouldBe(Player);
        seen.Now.ShouldBe(context.Now);
        seen.Get<ProgressionState>(SampleGameAggregates.Progression).Stage.ShouldBe(2);
        seen.Get<WalletState>(EconomyAggregates.Wallet).ShouldNotBeNull();
        seen.NewSeed("x").ShouldNotBe(context.NewSeed("x"));
        Should.Throw<InvalidOperationException>(() => seen.Get<BattleState>(SampleGameAggregates.Battle));
    }

    [Fact]
    public void A_deployment_has_one_resolver_and_declares_only_new_reads()
    {
        var options = new IapModuleOptions().UseGrantResolver<StageGrantResolver>([SampleGameAggregates.Progression]);

        Should.Throw<ArgumentException>(() => options.UseGrantResolver<CapturingResolver>());
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseGrantResolver<StageGrantResolver>([EconomyAggregates.Wallet]));
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseGrantResolver<StageGrantResolver>(["a", "a"]));
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseGrantResolver<StageGrantResolver>([" "]));
        new IapModuleOptions().UseGrantResolver<StageGrantResolver>().GrantResolverReads.ShouldBeEmpty();
    }

    /// <summary>The consumer guide §17.4 example, compiled and run as written.</summary>
    [Fact]
    public async Task The_consumer_guide_example_grants_by_stage_with_a_first_time_bonus()
    {
        var context = Purchase(stage: 2);
        var handler = new IapPurchaseHandler(Catalog, Resources, grantResolver: new GuideStageGrantResolver());

        var outcome = await handler.HandleAsync(Valid("guide"), context);

        outcome.Result!.Granted.ShouldBe([new IapGrant("gem", 200), new IapGrant("gold", 500)]);
        (await handler.HandleAsync(Valid("guide-2", "starter_pack"), Purchase())).Result!.Granted
            .ShouldBe([new IapGrant("gold", 500), new IapGrant("sword", 1)]);
    }

    private static IapPurchaseCommand Valid(string reference, string productId = StageGrantResolver.Product) =>
        new(new VerifiedPurchase(true, "google", productId, reference, "GPA." + reference, null) { IsTest = true });

    private static IEnumerable<string> Events(IReadOnlyList<OutboxEntry> outbox) => outbox.Select(e => e.Payload!["event"]!.GetValue<string>());

    private static IapModule Module() =>
        new(o => o.UseGrantResolver<StageGrantResolver>([SampleGameAggregates.Progression]));

    private static CommandContextDouble Purchase(int stage = 1, long gems = 0) =>
        CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), new SampleGameModule(), Module())
            .AsPlayer(Player)
            .Seed(SampleGameAggregates.Progression, new ProgressionState { Stage = stage })
            .Seed(EconomyAggregates.Wallet, new WalletState { Balances = new Dictionary<string, long> { ["gem"] = gems } });

    private IapPurchaseHandler Handler() => new(Catalog, Resources, grantResolver: new StageGrantResolver(_probe));

    /// <summary>Verbatim copy of the consumer guide §17.4 example (keep both in step).</summary>
    public sealed class GuideStageGrantResolver : IIapGrantResolver
    {
        public ValueTask<IReadOnlyList<IapGrant>?> ResolveAsync(IapGrantRequest request, IIapGrantContext context)
        {
            if (request.Purchase.ProductId != "gems_100")
            {
                return ValueTask.FromResult<IReadOnlyList<IapGrant>?>(null); // the iap.json grants
            }

            var stage = context.Get<ProgressionState>(SampleGameAggregates.Progression).Stage;
            List<IapGrant> grants = [new IapGrant("gem", 100L * stage)];
            if (context.PurchaseCount(request.Purchase.Store, request.Purchase.ProductId) == 0)
            {
                grants.Add(new IapGrant("gold", 500)); // first-time bonus
            }

            return ValueTask.FromResult<IReadOnlyList<IapGrant>?>(grants);
        }
    }

    private sealed class CapturingResolver(Action<IIapGrantContext> capture) : IIapGrantResolver
    {
        public CapturingResolver()
            : this(_ => { })
        {
        }

        public ValueTask<IReadOnlyList<IapGrant>?> ResolveAsync(IapGrantRequest request, IIapGrantContext context)
        {
            capture(context);
            return ValueTask.FromResult<IReadOnlyList<IapGrant>?>(null);
        }
    }
}
