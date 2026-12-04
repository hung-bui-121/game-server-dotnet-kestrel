using GameServer.Commands;
using GameServer.Platform;
using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 024 T041 (FR-021, FR-022, FR-024): <c>UseSelfGrantingResolver</c> and the bound of <c>iap.purchase</c>. Without the option the
/// registration is exactly 023's; with it the command is scoped per request inside a bound the registry validates like any command's.
/// </summary>
public sealed class IapSelfGrantingRegistrationTests
{
    [Fact]
    public void The_bound_adds_the_new_touches_in_order_and_the_reads_of_both_resolvers()
    {
        var purchase = Purchase(new IapModule(o => o
            .UseGrantResolver<StageGrantResolver>([SampleGameAggregates.Progression])
            .UseSelfGrantingResolver<ProbeSelfGrantingResolver>(
                mayTouch: [EconomyAggregates.Inventory, SampleGameAggregates.Battle],
                mayRead: ["counter"])));

        purchase.ScopeResolverType.ShouldBe(typeof(IapPurchaseScope));
        purchase.Descriptor.Operation.ShouldBe(IapPurchaseHandler.Operation);
        purchase.Descriptor.Touches.ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap, SampleGameAggregates.Battle]);
        purchase.Descriptor.Reads.ShouldBe([SampleGameAggregates.Progression, "counter"]);
        purchase.Descriptor.MaxClaimMarkers.ShouldBe(1);
        new IapModule(o => o.UseSelfGrantingResolver<ProbeSelfGrantingResolver>([EconomyAggregates.Wallet])).Describe().Version.ShouldBe("0.3.0");
    }

    [Fact]
    public void A_read_only_resolver_read_the_self_granting_resolver_may_touch_is_loaded_once_as_a_touch()
    {
        var bound = IapPurchaseHandler.Bound([SampleGameAggregates.Progression], [SampleGameAggregates.Progression], []);

        bound.Touches.ShouldBe([EconomyAggregates.Wallet, EconomyAggregates.Inventory, IapAggregates.Iap, SampleGameAggregates.Progression]);
        bound.Reads.ShouldBeEmpty();
    }

    [Fact]
    public void Without_a_self_granting_resolver_the_registration_is_the_023_one()
    {
        var plain = Purchase(new IapModule());
        plain.ScopeResolverType.ShouldBeNull();
        Same(plain.Descriptor, IapPurchaseHandler.Descriptor);

        var reading = Purchase(new IapModule(o => o.UseGrantResolver<StageGrantResolver>([SampleGameAggregates.Progression])));
        reading.ScopeResolverType.ShouldBeNull();
        Same(reading.Descriptor, IapPurchaseHandler.Reading([SampleGameAggregates.Progression]));
        new IapModule().Describe().Version.ShouldBe("0.3.0");
    }

    [Fact]
    public void A_deployment_has_one_self_granting_resolver_with_a_valid_bound()
    {
        var options = new IapModuleOptions().UseSelfGrantingResolver<ProbeSelfGrantingResolver>([EconomyAggregates.Wallet]);

        Should.Throw<ArgumentException>(() => options.UseSelfGrantingResolver<BrokenSelfGrantingResolver>([EconomyAggregates.Wallet]))
            .Message.ShouldContain("UseSelfGrantingResolver called twice");
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseSelfGrantingResolver<ProbeSelfGrantingResolver>([])).ParamName.ShouldBe("mayTouch");
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseSelfGrantingResolver<ProbeSelfGrantingResolver>([" "]));
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseSelfGrantingResolver<ProbeSelfGrantingResolver>([EconomyAggregates.Wallet], [""]))
            .ParamName.ShouldBe("mayRead");
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseSelfGrantingResolver<ProbeSelfGrantingResolver>([IapAggregates.Iap]))
            .Message.ShouldContain("belongs to the framework");
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseSelfGrantingResolver<ProbeSelfGrantingResolver>([EconomyAggregates.Wallet], [IapAggregates.Iap]))
            .ParamName.ShouldBe("mayRead");
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseSelfGrantingResolver<ProbeSelfGrantingResolver>([EconomyAggregates.Wallet, EconomyAggregates.Wallet]))
            .Message.ShouldContain("declared twice");
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseSelfGrantingResolver<ProbeSelfGrantingResolver>(
            [SampleGameAggregates.Battle], [SampleGameAggregates.Battle])).Message.ShouldContain("declared twice");
        Should.Throw<ArgumentException>(() => new IapModuleOptions().UseSelfGrantingResolver<ProbeSelfGrantingResolver>(
            [SampleGameAggregates.Battle], [EconomyAggregates.Inventory])).ParamName.ShouldBe("mayRead");

        var both = new IapModuleOptions()
            .UseGrantResolver<StageGrantResolver>([SampleGameAggregates.Progression])
            .UseSelfGrantingResolver<ProbeSelfGrantingResolver>([EconomyAggregates.Wallet], [SampleGameAggregates.Progression]);
        both.GrantResolverType.ShouldBe(typeof(StageGrantResolver));
        both.SelfGrantingResolverType.ShouldBe(typeof(ProbeSelfGrantingResolver));
        both.SelfGrantingMayTouch.ShouldBe([EconomyAggregates.Wallet]);
        both.SelfGrantingMayRead.ShouldBe([SampleGameAggregates.Progression]);
    }

    [Fact]
    public void The_module_registers_the_resolver_once_with_its_scope_settings_and_the_startup_check()
    {
        var module = new IapModule(o => o
            .UseGrantResolver<StageGrantResolver>([SampleGameAggregates.Progression])
            .UseSelfGrantingResolver<ProbeSelfGrantingResolver>([EconomyAggregates.Wallet], [SampleGameAggregates.Battle]));
        var services = new ServiceCollection();

        module.ConfigureServices(services, new ModuleContext("sample", "dev", "Development"));

        var resolver = services.Where(d => d.ServiceType == typeof(IIapSelfGrantingResolver)).ShouldHaveSingleItem();
        resolver.Lifetime.ShouldBe(ServiceLifetime.Transient);
        resolver.ImplementationType.ShouldBe(typeof(ProbeSelfGrantingResolver));
        var settings = services.Where(d => d.ServiceType == typeof(IapPurchaseScopeSettings)).ShouldHaveSingleItem();
        ((IapPurchaseScopeSettings)settings.ImplementationInstance!).ReadOnlyResolverReads.ShouldBe([SampleGameAggregates.Progression]);
        services.Count(d => d.ServiceType == typeof(IStartupCheck))
            .ShouldBe(3, "the 023 secret-sources check, the per-product check and the resolver's constructor check (024 review N2)");

        var plain = new ServiceCollection();
        new IapModule().ConfigureServices(plain, new ModuleContext("sample", "dev", "Development"));
        plain.ShouldNotContain(d => d.ServiceType == typeof(IIapSelfGrantingResolver) || d.ServiceType == typeof(IapPurchaseScopeSettings));
        plain.Count(d => d.ServiceType == typeof(IStartupCheck)).ShouldBe(1);
    }

    [Fact]
    public async Task A_fifth_touch_fails_the_start_with_the_registry_line()
    {
        var ex = await StartFailsAsync(o => o.UseSelfGrantingResolver<ProbeSelfGrantingResolver>([SampleGameAggregates.Progression, SampleGameAggregates.Battle]));

        ex.Violations.ShouldContain(
            "[module iap] command 'iap.purchase' touches 5 aggregates. Fix: declare 1..4 distinct aggregates in Touches (DAT-09).");
    }

    [Fact]
    public async Task An_unknown_aggregate_fails_the_start_with_the_registry_line()
    {
        var ex = await StartFailsAsync(o => o.UseSelfGrantingResolver<ProbeSelfGrantingResolver>([EconomyAggregates.Wallet], ["chapter"]));

        ex.Violations.ShouldContain(
            "[module iap] command 'iap.purchase' references unknown aggregate 'chapter'. Fix: register the aggregate or fix Touches/Reads.");
    }

    private static async Task<GameServerStartupException> StartFailsAsync(Action<IapModuleOptions> iap) =>
        await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                modules: GoogleServiceAccountTests.Game(iap),
                services: s => s.AddSingleton(new SelfGrantProbe()));
        });

    private static CommandRegistration Purchase(IapModule module) =>
        module.Describe().Commands.Single(c => c.Descriptor.Operation == IapPurchaseHandler.Operation);

    private static void Same(CommandDescriptor actual, CommandDescriptor expected)
    {
        actual.Operation.ShouldBe(expected.Operation);
        actual.Touches.ShouldBe(expected.Touches);
        actual.Reads.ShouldBe(expected.Reads);
        actual.MaxClaimMarkers.ShouldBe(expected.MaxClaimMarkers);
    }
}
