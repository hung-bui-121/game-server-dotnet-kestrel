using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Platform;
using GameServer.Platform.Persistence;
using GameServer.Platform.Web.Hosting;
using GameServer.TestKit;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 024 T045 (FR-043, FR-050..FR-052): the per-product startup check of the self-granting resolver. Every product it lists must plan
/// a purchase scope the runner accepts and must not also be in <c>iap.json</c>; each fault is one line naming the resolver and the
/// product, so a misconfigured product stops the deploy instead of a paying player. The resolver here may touch <c>wallet</c> and
/// <c>inventory</c> and read <c>progression</c>.
/// </summary>
[Collection(ConsoleErrorCollection.Name)]
public sealed class IapSelfGrantingStartupCheckTests
{
    private const string PlanFix = "Plan reads config only and must not throw";

    private static readonly string Resolver = typeof(ProbeSelfGrantingResolver).FullName!;

    private readonly SelfGrantProbe _probe = new();

    [Fact]
    public async Task A_resolver_whose_products_all_plan_inside_the_bound_starts_without_a_line()
    {
        await using var host = await StartAsync<ProbeSelfGrantingResolver>();

        // Two listed products, each planned for the "no plan" line and again through the request's scope code (Plan is pure), then the
        // four iap.json keys of the test config once each (024 review S1).
        _probe.PlanCalls.ShouldBe(8);
        host.LogEntries.ShouldNotContain(e => e.Message.Contains("self-granting resolver", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_invalid_product_key_is_one_line()
    {
        _probe.Products = [new IapProductKey("steam", "pack")];

        (await ViolationsAsync()).ShouldBe(
            [Line("steam:pack", "is not a valid product key", $"use store google or apple and a product id of 1..{IapConfigRules.MaxProductIdLength} characters")]);
    }

    [Fact]
    public async Task A_listed_product_without_a_plan_is_one_line()
    {
        _probe.Products = [new IapProductKey("google", SelfGrantProbe.CashPack), new IapProductKey("google", "missing")];

        (await ViolationsAsync()).ShouldBe([Line("google:missing", "has no plan (Plan returned null)", "list in Products exactly the products Plan answers for")]);
    }

    [Theory]
    [InlineData("touch-outside", "Touches 'battle' not in the bound's Touches")]
    [InlineData("read-outside", "Reads 'battle' not in the bound's Touches or Reads")]
    [InlineData("five-touches", "Touches holds 5 aggregates (1..4)")]
    public async Task A_plan_outside_the_bound_is_one_line_with_the_runner_rule(string name, string problem)
    {
        _probe.Plans["google:bad"] = name switch
        {
            "touch-outside" => new IapGrantPlan([EconomyAggregates.Wallet, SampleGameAggregates.Battle]),
            "read-outside" => new IapGrantPlan([EconomyAggregates.Wallet], [SampleGameAggregates.Battle]),
            _ => new IapGrantPlan([EconomyAggregates.Wallet, EconomyAggregates.Inventory, SampleGameAggregates.Progression, SampleGameAggregates.Battle]),
        };

        var line = (await ViolationsAsync()).ShouldHaveSingleItem();

        line.ShouldStartWith(
            $"[module iap] self-granting resolver {Resolver}: product 'google:bad' plans a purchase scope the runner refuses: Command iap.purchase " +
            $"scope from {typeof(IapPurchaseScope).FullName} is outside its declared bound: {problem} (scope Touches [");
        line.ShouldEndWith(
            "Fix: plan only aggregates declared with UseSelfGrantingResolver (mayTouch, mayRead), at most 3 Touches, never 'iap' (FG-057).");
    }

    [Fact]
    public async Task A_plan_naming_iap_is_one_line_with_the_scope_error()
    {
        _probe.Plans["google:bad"] = new IapGrantPlan([EconomyAggregates.Wallet, IapAggregates.Iap]);

        (await ViolationsAsync()).ShouldBe(
        [
            Line(
                "google:bad",
                $"plans a purchase scope the runner refuses: IAP self-granting resolver {Resolver} planned 'iap' in its Touches or Reads for " +
                "'google:bad'. Fix: plan 1 to 3 Touches (EconomyAggregates.TouchesFor) and the Reads it needs, never 'iap' (the framework adds it) (FG-057).",
                "plan only aggregates declared with UseSelfGrantingResolver (mayTouch, mayRead), at most 3 Touches, never 'iap'"),
        ]);
    }

    [Fact]
    public async Task A_product_also_in_iap_json_is_one_line()
    {
        _probe.Plans["google:gems_100"] = new IapGrantPlan([EconomyAggregates.Wallet]);

        (await ViolationsAsync()).ShouldBe(
        [
            Line(
                "google:gems_100",
                "is also in iap.json",
                "sell each product one way: remove it from iap.json in the same config change, or stop listing it in the resolver (BC-3)"),
        ]);
    }

    [Fact]
    public async Task An_iap_json_product_that_Plan_answers_for_but_Products_omits_is_the_same_line()
    {
        // 024 review S1: Plan wins at run time (FR-041), so the iap.json row would be dead without a word.
        _probe.Products = [new IapProductKey("google", SelfGrantProbe.CashPack)];
        _probe.Plans["google:gems_100"] = new IapGrantPlan([EconomyAggregates.Wallet]);

        (await ViolationsAsync()).ShouldBe(
        [
            Line(
                "google:gems_100",
                "is also in iap.json (Plan answers for it although Products does not list it)",
                "sell each product one way: remove it from iap.json in the same config change, or stop listing it in the resolver (BC-3)"),
        ]);
    }

    [Fact]
    public async Task A_throwing_Plan_is_a_line_on_its_product_and_the_other_products_are_still_checked()
    {
        // 024 review N1: one line per product whose Plan throws, listed or in iap.json; the rest of the check still runs.
        _probe.Plans["google:bad_1"] = new IapGrantPlan([EconomyAggregates.Wallet]);
        _probe.Plans["google:bad_2"] = new IapGrantPlan([EconomyAggregates.Wallet]);
        _probe.Plans["google:z_outside"] = new IapGrantPlan([SampleGameAggregates.Battle]);
        _probe.PlanThrows["google:bad_1"] = new InvalidOperationException("table row 1 broken");
        _probe.PlanThrows["google:bad_2"] = new KeyNotFoundException("table row 2 missing");
        _probe.PlanThrows["google:starter_pack"] = new InvalidOperationException("iap.json key");

        var violations = await ViolationsAsync();

        violations.ShouldContain(Line("google:bad_1", "could not be planned: Plan threw InvalidOperationException: table row 1 broken", PlanFix));
        violations.ShouldContain(Line("google:bad_2", "could not be planned: Plan threw KeyNotFoundException: table row 2 missing", PlanFix));
        violations.ShouldContain(Line("google:starter_pack", "could not be planned: Plan threw InvalidOperationException: iap.json key", PlanFix));
        violations.ShouldContain(l => l.Contains("product 'google:z_outside' plans a purchase scope the runner refuses", StringComparison.Ordinal));
        violations.Count.ShouldBe(4);
    }

    [Fact]
    public async Task A_resolver_taking_the_command_runner_is_refused_at_startup()
    {
        // 024 review N2: the registry checks IapPurchaseScope, which takes the resolver as an interface; the module checks the concrete type.
        var violations = await ViolationsAsync<RunnerTakingSelfGrantingResolver>();

        violations.ShouldBe(
        [
            $"[module iap] self-granting resolver {typeof(RunnerTakingSelfGrantingResolver).FullName} takes ICommandRunner 'runner': Plan reads " +
            "config only (before the transaction) and GrantAsync writes only through its context. Fix: inject only services that never reach " +
            "the store; write through the ICommandContext GrantAsync receives (FG-057).",
        ]);
    }

    [Fact]
    public async Task A_throwing_products_list_is_one_line()
    {
        _probe.ProductsThrows = new InvalidOperationException("table missing");

        (await ViolationsAsync()).ShouldBe([Unchecked("InvalidOperationException: table missing")]);
    }

    [Fact]
    public async Task A_throwing_resolver_constructor_is_one_line_naming_the_resolver()
    {
        var violations = await ViolationsAsync<BrokenSelfGrantingResolver>();

        violations.ShouldBe([Unchecked("InvalidOperationException: broken constructor", typeof(BrokenSelfGrantingResolver))]);
    }

    [Fact]
    public async Task A_config_error_that_leaves_a_catalog_unbuilt_gets_no_second_line_from_this_check()
    {
        // FG-065: the resolver takes ResourceCatalog, which is not built when resources.json has a rule error. The config line is the
        // whole report; before, creating the resolver threw and this check added "the products could not be checked".
        using var seeded = new SeededConfig();
        var configLine = SeededFaults.Apply("resources unknown kind", seeded);

        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(modules: Modules(), settings: seeded.Apply, services: s => s.AddSingleton(_probe));
        });

        ex.Violations.ShouldBe([configLine]);
        _probe.PlanCalls.ShouldBe(0);
    }

    [Fact]
    public void A_config_with_errors_skips_the_check_with_a_warning_and_never_creates_the_resolver()
    {
        // FG-065: the resolver here throws in its constructor, so an empty error list also shows it was never created.
        var config = TestGameConfig.FromJson(new Dictionary<string, string>
        {
            [ResourceCatalog.ConfigFile] = """{"resources": [{"id": "gold", "kind": "gems", "maxQuantity": 5, "displayName": "Gold"}]}""",
        });
        var report = ConfigDeclarationCheck.Check(config, new EconomyModule());
        report.Passed.ShouldBeFalse();
        using var services = new ServiceCollection().AddSingleton(TestGameConfigStatus.From(report)).BuildServiceProvider();
        var result = new StartupCheckResult();

        new IapSelfGrantingProductsCheck(services, typeof(BrokenSelfGrantingResolver)).Check(result);

        result.Errors.ShouldBeEmpty();
        result.Warnings.ShouldBe(
        [
            $"[module iap] self-granting resolver {typeof(BrokenSelfGrantingResolver).FullName}: the per-product startup check did not run: the game " +
            "config has errors (reported above), so a catalog the resolver takes may not be built. Fix: correct the config lines above; the " +
            "check runs on the next start (FG-065).",
        ]);
    }

    [Fact]
    public async Task Provision_mode_warns_that_the_check_did_not_run()
    {
        _probe.Products = [new IapProductKey("steam", "pack")];
        await using var app = SampleTestHost.BuildApp(
            Modules(),
            services: s => s.AddSingleton(_probe).AddSingleton<IStoreProvisioner>(new NoopProvisioner()));

        var code = 0;
        var error = await ConsoleErrorCapture.RunAsync(async () => code = await app.RunGameServerAsync(HostMode.Provision));

        code.ShouldBe(HostExitCodes.Ok);
        error.ShouldContain(
            $"warning: [module iap] self-granting resolver {Resolver}: the per-product startup check did not run: the game config is NotLoaded");
        error.ShouldNotContain("is not a valid product key");
        _probe.PlanCalls.ShouldBe(0);
    }

    [Fact]
    public async Task The_config_check_mode_runs_no_startup_check()
    {
        _probe.Products = [new IapProductKey("steam", "pack")];
        await using var app = SampleTestHost.BuildApp(Modules(), testAuthentication: false, services: s => s.AddSingleton(_probe));

        var code = 0;
        var error = await ConsoleErrorCapture.RunAsync(async () => code = await app.RunGameServerAsync(HostMode.CheckConfig));

        code.ShouldBe(HostExitCodes.Ok);
        error.ShouldNotContain("self-granting resolver");
    }

    private static string Line(string product, string problem, string fix) =>
        $"[module iap] self-granting resolver {Resolver}: product '{product}' {problem}. Fix: {fix} (FG-057).";

    private static string Unchecked(string cause, Type? resolver = null) =>
        $"[module iap] self-granting resolver {(resolver ?? typeof(ProbeSelfGrantingResolver)).FullName}: the products could not be checked: {cause}. " +
        "Fix: Products, Plan and the resolver's constructor read config only and must not throw (FG-057).";

    private static Action<GameServerBuilder> Modules<TResolver>()
        where TResolver : class, IIapSelfGrantingResolver =>
        GoogleServiceAccountTests.Game(o => o.UseSelfGrantingResolver<TResolver>(
            mayTouch: [EconomyAggregates.Wallet, EconomyAggregates.Inventory],
            mayRead: [SampleGameAggregates.Progression]));

    private static Action<GameServerBuilder> Modules() => Modules<ProbeSelfGrantingResolver>();

    private Task<TestHost> StartAsync<TResolver>()
        where TResolver : class, IIapSelfGrantingResolver =>
        SampleTestHost.StartAsync(modules: Modules<TResolver>(), services: s => s.AddSingleton(_probe));

    private Task<IReadOnlyList<string>> ViolationsAsync() => ViolationsAsync<ProbeSelfGrantingResolver>();

    /// <summary>The lines of this check (the start fails on them; other modules' lines would fail these tests too).</summary>
    private async Task<IReadOnlyList<string>> ViolationsAsync<TResolver>()
        where TResolver : class, IIapSelfGrantingResolver
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await StartAsync<TResolver>();
        });
        return ex.Violations;
    }

    private sealed class NoopProvisioner : IStoreProvisioner
    {
        public Task ProvisionAsync(IProgress<ProvisioningItem> progress, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
