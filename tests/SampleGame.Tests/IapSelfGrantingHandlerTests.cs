using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform.Outbox;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 024 T042, T043 (FR-023, FR-025..FR-029; proposal §10 tests 8–11) on the kit's double: the purchase scope, the order of
/// <c>iap.purchase</c> with a self-granting resolver, its writable context and the checks of its answer. The double is built from
/// <c>new IapModule(o =&gt; o.UseSelfGrantingResolver&lt;T&gt;(…))</c> and given the request's scope with <c>WithScopeOf</c>.
/// </summary>
public sealed class IapSelfGrantingHandlerTests
{
    private const string Player = "p_self";

    private static readonly ResourceCatalog Resources = new(
    [
        new ResourceDefinition("gold", ResourceKind.Currency, 1_000_000, "Gold"),
        new ResourceDefinition("gem", ResourceKind.Currency, 1_000, "Gem"),
        new ResourceDefinition("sword", ResourceKind.Item, 10, "Sword"),
    ]);

    private static readonly IapCatalog Catalog = new()
    {
        Products = new Dictionary<string, IReadOnlyList<IapGrant>>(StringComparer.Ordinal)
        {
            ["google:gems_100"] = [new IapGrant("gem", 100)],
        },
    };

    private readonly SelfGrantProbe _probe = new();
    private readonly ResolverProbe _readOnly = new();
    private readonly RecordingIapReporter _reporter = new();

    [Fact]
    public void The_scope_of_a_planned_product_is_its_plan_plus_iap_and_any_other_purchase_the_023_set()
    {
        var scope = Scope(reads: [SampleGameAggregates.Progression]);

        var cash = scope.Resolve(Valid("s1", SelfGrantProbe.CashPack), GameServer.TestKit.TestGameConfig.Empty);
        cash.Touches.ShouldBe([EconomyAggregates.Wallet, IapAggregates.Iap]);
        cash.Reads.ShouldBe([SampleGameAggregates.Progression]);
        var json = scope.Resolve(Valid("s2", "gems_100"), GameServer.TestKit.TestGameConfig.Empty);
        json.Touches.ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap]);
        json.Reads.ShouldBe([SampleGameAggregates.Progression], "the read-only resolver's reads, exactly the 023 descriptor");
        _probe.PlanCalls.ShouldBe(2);

        var invalid = scope.Resolve(new IapPurchaseCommand(VerifiedPurchase.Invalid("google", SelfGrantProbe.CashPack, "forged")), GameServer.TestKit.TestGameConfig.Empty);
        invalid.Touches.ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap]);
        _probe.PlanCalls.ShouldBe(2, "an invalid purchase never asks Plan");
    }

    [Theory]
    [InlineData("null-touches", "null Touches")]
    [InlineData("no-touches", "no Touches")]
    [InlineData("iap-touch", "'iap' in its Touches or Reads")]
    [InlineData("iap-read", "'iap' in its Touches or Reads")]
    public void An_invalid_plan_is_a_programming_error_naming_the_resolver_and_the_product(string name, string expected)
    {
        _probe.Plans["google:bad"] = name switch
        {
            "null-touches" => new IapGrantPlan(null!),
            "no-touches" => new IapGrantPlan([]),
            "iap-touch" => new IapGrantPlan([EconomyAggregates.Wallet, IapAggregates.Iap]),
            _ => new IapGrantPlan([EconomyAggregates.Wallet], [IapAggregates.Iap]),
        };

        Should.Throw<InvalidOperationException>(() => Scope().Resolve(Valid("b1", "bad"), GameServer.TestKit.TestGameConfig.Empty)).Message.ShouldBe(
            $"IAP self-granting resolver {typeof(ProbeSelfGrantingResolver).FullName} planned {expected} for 'google:bad'. Fix: plan 1 to 3 " +
            "Touches (EconomyAggregates.TouchesFor) and the Reads it needs, never 'iap' (the framework adds it) (FG-057).");
    }

    [Fact]
    public async Task A_planned_product_is_granted_by_the_resolver_with_the_iap_ledger_source_then_counted_and_paid()
    {
        var command = Valid("t1", SelfGrantProbe.CashPack);
        var context = Purchase(command, stage: 3);

        var outcome = await Handler().HandleAsync(command, context);

        outcome.IsOk.ShouldBeTrue();
        outcome.Error.ShouldBeNull();
        outcome.Result!.Granted.ShouldBe([new IapGrant("gem", 300)]);
        outcome.Result.Parked.ShouldBeEmpty();
        outcome.Result.ParkedId.ShouldBeNull();
        context.Descriptor.Touches.ShouldBe([EconomyAggregates.Wallet, IapAggregates.Iap], "a cash-only pack does not load inventory");
        _probe.GrantCalls.ShouldBe(1);
        var request = _probe.Requests.ShouldHaveSingleItem();
        request.Ledger.ShouldBe(new LedgerSource("iap", IapAnalytics.TransactionId(command.Purchase), "GPA.t1"));
        request.Ledger.ExternalReference.ShouldBe("google:GPA.t1", "the payment transaction id, never the token");
        request.PurchaseCount.ShouldBe(0);
        request.Plan.ShouldBe(_probe.Plans["google:" + SelfGrantProbe.CashPack]);
        var preview = context.PreviewCommit(outcome);
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        preview.Writes.Select(w => w.AggregateId).ShouldBe([EconomyAggregates.Wallet, IapAggregates.Iap]);
        Events(preview.Outbox).ShouldBe(["ledger", "payment"], "payment after the resolver's entries");
        preview.Outbox[0].Payload!["fields"]!["sourceType"]!.GetValue<string>().ShouldBe("iap");
        preview.Claims.ShouldHaveSingleItem().Key.ShouldBe(EconomyOperations.ExternalClaimKey("iap_google", "t1"));
        context.Written<IapState>(IapAggregates.Iap)!.PurchaseCounts.ShouldBe(new Dictionary<string, long> { ["google:cash_pack"] = 1 });
    }

    [Fact]
    public async Task The_purchase_count_given_to_the_resolver_counts_earlier_purchases_of_both_paths()
    {
        var command = Valid("t2", SelfGrantProbe.CashPack);
        var context = Purchase(command).Seed(IapAggregates.Iap, new IapState { PurchaseCounts = new Dictionary<string, long> { ["google:cash_pack"] = 2 } });

        await Handler().HandleAsync(command, context);

        _probe.Requests.Single().PurchaseCount.ShouldBe(2);
        context.Written<IapState>(IapAggregates.Iap)!.PurchaseCounts["google:cash_pack"].ShouldBe(3);
    }

    [Fact]
    public async Task An_item_pack_loads_inventory_and_grants_both()
    {
        var command = Valid("t3", SelfGrantProbe.ItemPack);
        var context = Purchase(command, stage: 2);

        var outcome = await Handler().HandleAsync(command, context);

        outcome.Result!.Granted.ShouldBe([new IapGrant("gem", 200), new IapGrant("sword", 1)]);
        context.PreviewCommit(outcome).Writes.Select(w => w.AggregateId).ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap]);
    }

    [Fact]
    public async Task An_iap_json_product_takes_the_023_path_with_the_read_only_resolver_and_parking()
    {
        var command = Valid("j1", "gems_100");
        var context = Purchase(command, readOnly: true);

        var outcome = await Handler(readOnly: true).HandleAsync(command, context);

        outcome.IsOk.ShouldBeTrue();
        _readOnly.Calls.ShouldBe(1);
        _probe.GrantCalls.ShouldBe(0);
        context.Descriptor.Touches.ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap]);

        var parkedCommand = Valid("j2", "gems_100");
        var full = Purchase(parkedCommand, gems: 1_000, readOnly: true);
        var parked = await Handler(readOnly: true).HandleAsync(parkedCommand, full);
        parked.Error.ShouldBe(IapErrors.PurchaseParked);
        _probe.GrantCalls.ShouldBe(0);
    }

    [Fact]
    public async Task Invalid_and_unknown_purchases_are_refused_before_any_resolver()
    {
        var invalid = new IapPurchaseCommand(VerifiedPurchase.Invalid("google", SelfGrantProbe.CashPack, "forged"));
        (await Handler().HandleAsync(invalid, Purchase(invalid))).Error.ShouldBe(IapErrors.InvalidReceipt);
        _probe.PlanCalls.ShouldBe(0);

        var unknown = Valid("u1", "nowhere");
        (await Handler().HandleAsync(unknown, Purchase(unknown))).Error.ShouldBe(IapErrors.ProductNotConfigured);
        _probe.GrantCalls.ShouldBe(0);
    }

    [Fact]
    public async Task A_claimed_purchase_answers_already_granted_without_calling_the_resolver()
    {
        var command = Valid("c1", SelfGrantProbe.CashPack);
        var context = Purchase(command).SeedClaim(EconomyOperations.ClaimCollection, EconomyOperations.ExternalClaimKey("iap_google", "c1"), Player);

        var outcome = await Handler().HandleAsync(command, context);

        outcome.Error.ShouldBe(EconomyErrors.AlreadyGranted);
        outcome.Details.ShouldBe(new Dictionary<string, string> { [IapGrantedTo.Detail] = IapGrantedTo.ThisPlayer });
        _probe.GrantCalls.ShouldBe(0);
    }

    /// <summary>T044 (d): a marker in Dead Gate's key form, written literally, blocks both paths (the key is the token's, not the product's).</summary>
    [Theory]
    [InlineData(SelfGrantProbe.CashPack)]
    [InlineData("gems_100")]
    public async Task A_marker_in_the_dead_gate_key_form_answers_already_granted_on_both_paths(string productId)
    {
        var command = Valid("dg-1", productId);
        var context = Purchase(command, readOnly: true).SeedClaim(EconomyOperations.ClaimCollection, "extref::iap_google::dg-1", Player);

        var outcome = await Handler(readOnly: true).HandleAsync(command, context);

        outcome.Error.ShouldBe(EconomyErrors.AlreadyGranted);
        outcome.Details.ShouldBe(new Dictionary<string, string> { [IapGrantedTo.Detail] = IapGrantedTo.ThisPlayer });
        _probe.GrantCalls.ShouldBe(0);
        _readOnly.Calls.ShouldBe(0);
    }

    [Fact]
    public async Task A_resolver_rejection_commits_nothing_and_is_reported()
    {
        _probe.Grant = (_, _) => ValueTask.FromResult(IapSelfGrantOutcome.Reject(EconomyErrors.QuantityLimitExceeded, new Dictionary<string, string> { ["why"] = "cap" }));
        var command = Valid("r1", SelfGrantProbe.CashPack);
        var context = Purchase(command);

        var outcome = await Handler().HandleAsync(command, context);

        outcome.IsOk.ShouldBeFalse();
        outcome.Error.ShouldBe(EconomyErrors.QuantityLimitExceeded);
        outcome.Details.ShouldBe(new Dictionary<string, string> { ["why"] = "cap" });
        var preview = context.PreviewCommit(outcome);
        preview.Commits.ShouldBeFalse();
        preview.Claims.ShouldBeEmpty("the claim rolls back with the rejection");
        preview.Writes.ShouldBeEmpty();
        preview.Outbox.ShouldBeEmpty();
        _reporter.Rejections.ShouldBe([$"{Player} google:cash_pack google:GPA.r1 QUANTITY_LIMIT_EXCEEDED"]);
    }

    [Theory]
    [InlineData("ALREADY_GRANTED")]
    [InlineData("PURCHASE_PARKED")]
    [InlineData("OK")]
    [InlineData("CONFLICT_409")]
    public async Task A_rejection_code_the_client_would_misread_is_a_programming_error(string name)
    {
        var code = name switch
        {
            "ALREADY_GRANTED" => EconomyErrors.AlreadyGranted,
            "PURCHASE_PARKED" => IapErrors.PurchaseParked,
            "OK" => CoreErrorCodes.Ok,
            _ => new ErrorCode(12099, "CONFLICT_409", 409, false, "Conflict."),
        };
        _probe.Grant = (_, _) => ValueTask.FromResult(IapSelfGrantOutcome.Reject(code));
        var command = Valid("x1", SelfGrantProbe.CashPack);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await Handler().HandleAsync(command, Purchase(command)));

        ex.Message.ShouldStartWith($"IAP self-granting resolver {typeof(ProbeSelfGrantingResolver).FullName} returned the rejection code {code.Name}");
        _reporter.Rejections.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_default_outcome_is_a_programming_error()
    {
        _probe.Grant = (_, _) => ValueTask.FromResult(default(IapSelfGrantOutcome));
        var command = Valid("d1", SelfGrantProbe.CashPack);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await Handler().HandleAsync(command, Purchase(command))))
            .Message.ShouldContain("returned no outcome (default IapSelfGrantOutcome)");
    }

    [Fact]
    public async Task A_throwing_resolver_propagates_its_exception()
    {
        _probe.Grant = (_, _) => throw new TimeoutException("game bug");
        var command = Valid("e1", SelfGrantProbe.CashPack);

        await Should.ThrowAsync<TimeoutException>(async () => await Handler().HandleAsync(command, Purchase(command)));
    }

    [Fact]
    public async Task The_resolver_context_forwards_presence()
    {
        // Slice 026 T033 (FR-051): the resolver's context answers Presence like the purchase's context.
        AggregatePresence? wallet = null;
        _probe.Grant = (_, context) =>
        {
            wallet = context.Presence(EconomyAggregates.Wallet);
            return ValueTask.FromResult(IapSelfGrantOutcome.Ok([]));
        };
        var command = Valid("p1", SelfGrantProbe.CashPack);
        var context = Purchase(command);

        (await Handler().HandleAsync(command, context)).IsOk.ShouldBeTrue();

        wallet.ShouldBe(context.Presence(EconomyAggregates.Wallet));
        wallet.ShouldBe(new AggregatePresence(true, 1, false), "the seeded wallet");
    }

    [Fact]
    public async Task A_plan_that_differs_from_the_request_scope_is_a_programming_error_before_the_grant()
    {
        // 024 review N4: the scope planned wallet (cash pack); the handler's second Plan call answers wallet + inventory.
        _probe.NextPlans.Enqueue(new IapGrantPlan([EconomyAggregates.Wallet], [SampleGameAggregates.Progression]));
        _probe.NextPlans.Enqueue(new IapGrantPlan([EconomyAggregates.Wallet, EconomyAggregates.Inventory], [SampleGameAggregates.Progression]));
        var command = Valid("np1", SelfGrantProbe.CashPack);
        var context = Purchase(command);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await Handler().HandleAsync(command, context));

        ex.Message.ShouldBe(
            $"IAP self-granting resolver {typeof(ProbeSelfGrantingResolver).FullName} returned a plan different from the request's scope (plan " +
            "Touches [wallet, inventory, iap], Reads [progression]; scope Touches [wallet, iap], Reads [progression]) for 'google:cash_pack'. " +
            "Fix: Plan must be pure: answer from the store, the product id and the config only, the same on every call (it runs for the " +
            "request's scope before the transaction and again in the handler) (FG-057).");
        context.Scope.ShouldNotBeNull().Touches.ShouldBe([EconomyAggregates.Wallet, IapAggregates.Iap]);
        _probe.GrantCalls.ShouldBe(0);
    }

    [Theory]
    [InlineData("vanishing_pack")]
    [InlineData("gems_100")]
    public async Task No_plan_in_the_handler_for_a_scope_that_came_from_a_plan_is_a_programming_error(string productId)
    {
        // 024 review r2: the scope planned the product, the handler's second call answers null. Unknown to iap.json, this used to answer
        // PRODUCT_NOT_CONFIGURED; in iap.json, it would grant the catalog's grants on the plan's scope.
        _probe.NextPlans.Enqueue(new IapGrantPlan([EconomyAggregates.Wallet], [SampleGameAggregates.Progression]));
        _probe.NextPlans.Enqueue(null);
        var command = Valid("nv1", productId);
        var context = Purchase(command);

        var ex = await Should.ThrowAsync<InvalidOperationException>(async () => await Handler().HandleAsync(command, context));

        ex.Message.ShouldBe(
            $"IAP self-granting resolver {typeof(ProbeSelfGrantingResolver).FullName} returned no plan although the request's scope came from " +
            $"one (scope Touches [wallet, iap], Reads [progression]; the iap.json path's scope is Touches [wallet, inventory, iap], Reads []) for 'google:{productId}'. Fix: Plan " +
            "must be pure: answer from the store, the product id and the config only, the same on every call (it runs for the request's scope " +
            "before the transaction and again in the handler) (FG-057).");
        context.Claims.ShouldBeEmpty();
        context.Writes.ShouldBeEmpty();
        _probe.GrantCalls.ShouldBe(0);
    }

    [Fact]
    public async Task No_plan_on_the_iap_json_scope_keeps_the_iap_json_answers_with_the_read_only_resolver_reads()
    {
        // The handler compares with the scope built from the same settings: the read-only resolver's reads are part of the iap.json scope.
        var unknown = Valid("nv2", "nowhere");
        (await Handler(readOnly: true).HandleAsync(unknown, Purchase(unknown, readOnly: true))).Error.ShouldBe(IapErrors.ProductNotConfigured);

        var gems = Valid("nv3", "gems_100");
        (await Handler(readOnly: true).HandleAsync(gems, Purchase(gems, readOnly: true))).IsOk.ShouldBeTrue();
        _probe.GrantCalls.ShouldBe(0);
    }

    [Fact]
    public async Task The_resolver_context_refuses_iap_a_second_claim_and_aggregates_outside_the_plan()
    {
        async Task<Exception> RunAsync(Func<ICommandContext, ValueTask> act)
        {
            _probe.Grant = async (_, context) =>
            {
                await act(context);
                return IapSelfGrantOutcome.Ok([]);
            };
            var command = Valid("w" + Guid.NewGuid().ToString("N"), SelfGrantProbe.CashPack);
            return await Should.ThrowAsync<InvalidOperationException>(async () => await Handler().HandleAsync(command, Purchase(command)));
        }

        (await RunAsync(c => Sync(() => c.Set(IapAggregates.Iap, new IapState())))).Message.ShouldContain("the iap aggregate belongs to the framework");
        (await RunAsync(async c => await c.TryClaimAsync(EconomyOperations.ClaimCollection, "second")))
            .Message.ShouldContain("exceeded MaxClaimMarkers = 1 (DAT-04)");
        (await RunAsync(c => Sync(() => c.Set(SampleGameAggregates.Progression, new ProgressionState())))).Message.ShouldEndWith(
            "wrote aggregate 'progression' which is not declared in Touches (DAT-09). It is outside this request's scope (Touches [wallet, " +
            "iap], Reads [progression]); the command's bound is Touches [wallet, inventory, iap], Reads [progression].");
        (await RunAsync(c => Sync(() => c.Get<InventoryState>(EconomyAggregates.Inventory)))).Message.ShouldContain("(DAT-11). It is outside this request's scope");
    }

    private static ValueTask Sync(Action act)
    {
        act();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData("33-lines", "33 granted lines (at most 32)")]
    [InlineData("null-line", "a null granted line")]
    [InlineData("empty-resource", "a granted line without a resource")]
    [InlineData("zero", "quantity 0 of 'gem' (at least 1)")]
    public async Task An_invalid_granted_list_is_a_programming_error(string name, string expected)
    {
        IReadOnlyList<IapGrant> granted = name switch
        {
            "33-lines" => [.. Enumerable.Range(0, 33).Select(_ => new IapGrant("gem", 1))],
            "null-line" => [null!],
            "empty-resource" => [new IapGrant(string.Empty, 1)],
            _ => [new IapGrant("gem", 0)],
        };
        _probe.Grant = (_, _) => ValueTask.FromResult(IapSelfGrantOutcome.Ok(granted));
        var command = Valid("g1", SelfGrantProbe.CashPack);

        (await Should.ThrowAsync<InvalidOperationException>(async () => await Handler().HandleAsync(command, Purchase(command)))).Message.ShouldBe(
            $"IAP self-granting resolver {typeof(ProbeSelfGrantingResolver).FullName} returned {expected} for 'google:cash_pack'. Fix: return at " +
            "most 32 granted lines, each with a non-empty resource and a quantity of at least 1 (FG-057).");
    }

    [Fact]
    public async Task An_empty_granted_list_commits_a_purchase_that_grants_game_state_only()
    {
        _probe.Grant = (_, _) => ValueTask.FromResult(IapSelfGrantOutcome.Ok([]));
        var command = Valid("n1", SelfGrantProbe.CashPack);
        var context = Purchase(command);

        var outcome = await Handler().HandleAsync(command, context);

        outcome.Result!.Granted.ShouldBeEmpty();
        context.PreviewCommit(outcome).Commits.ShouldBeTrue();
    }

    [Fact]
    public async Task An_account_mismatch_is_refused_before_the_claim_on_the_self_granting_path()
    {
        var command = new IapPurchaseCommand(
            new VerifiedPurchase(true, "google", SelfGrantProbe.CashPack, "m1", "GPA.m1", null) { AccountToken = IapAccountToken.For("someone_else") });
        var context = Purchase(command);

        var outcome = await Handler(binding: IapAccountBinding.IfPresent).HandleAsync(command, context);

        outcome.Error.ShouldBe(IapErrors.PurchaseAccountMismatch);
        context.Claims.ShouldBeEmpty();
        _probe.GrantCalls.ShouldBe(0);
    }

    private static IapPurchaseCommand Valid(string reference, string productId) =>
        new(new VerifiedPurchase(true, "google", productId, reference, "GPA." + reference, null) { IsTest = true });

    private static IEnumerable<string> Events(IReadOnlyList<OutboxEntry> outbox) => outbox.Select(e => e.Payload!["event"]!.GetValue<string>());

    private IapPurchaseScope Scope(IReadOnlyList<string>? reads = null) =>
        new(new IapPurchaseScopeSettings(reads ?? []), new ProbeSelfGrantingResolver(_probe, Resources));

    private static IapModule Module(bool readOnly) =>
        new(o =>
        {
            if (readOnly)
            {
                o.UseGrantResolver<StageGrantResolver>([SampleGameAggregates.Progression]);
            }

            o.UseSelfGrantingResolver<ProbeSelfGrantingResolver>(
                mayTouch: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
                mayRead: [SampleGameAggregates.Progression]);
        });

    private CommandContextDouble Purchase(IapPurchaseCommand command, int stage = 1, long gems = 0, bool readOnly = false) =>
        CommandContextDouble.Create(IapPurchaseHandler.Operation, new EconomyModule(), new SampleGameModule(), Module(readOnly))
            .AsPlayer(Player)
            .Seed(SampleGameAggregates.Progression, new ProgressionState { Stage = stage })
            .Seed(EconomyAggregates.Wallet, new WalletState { Balances = new Dictionary<string, long> { ["gem"] = gems } })
            .WithScopeOf(Scope(readOnly ? [SampleGameAggregates.Progression] : null), command);

    private IapPurchaseHandler Handler(bool readOnly = false, IapAccountBinding binding = IapAccountBinding.Off) =>
        new(
            Catalog,
            Resources,
            _reporter,
            grantResolver: readOnly ? new StageGrantResolver(_readOnly) : null,
            settings: new IapPurchaseSettings(binding),
            selfGrantingResolver: new ProbeSelfGrantingResolver(_probe, Resources),
            scopeSettings: new IapPurchaseScopeSettings(readOnly ? [SampleGameAggregates.Progression] : []));
}
