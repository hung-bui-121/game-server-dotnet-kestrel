using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Modules.Gm;
using GameServer.Modules.Iap;
using GameServer.Modules.Identity;
using GameServer.Platform.Registry;
using Microsoft.Extensions.DependencyInjection;
using Sample.Counter.Adapters;
using SampleGame.Adapters;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>Deletion treatments of the framework's built-in modules (PRIV-01, FR-019, data-model.md).</summary>
public sealed class DeletionPlanTests
{
    private static ModuleRegistry SampleHostRegistry()
    {
        var registry = new ModuleRegistry();
        IGameModule[] modules = [new IdentityModule(), new EconomyModule(), new IapModule(), new SampleGameModule(), new CounterModule(), new GmModule()];
        foreach (var module in modules)
        {
            registry.Add(module, serviceOnly: false);
        }

        return registry;
    }

    [Fact]
    public void Built_in_modules_declare_a_treatment_for_every_collection()
    {
        var registry = SampleHostRegistry();

        registry.Validate(new GameServerOptions { GameId = "test", EnvironmentId = "dev" }, null).ShouldBeEmpty();

        var plan = registry.DeletionPlan().Where(d => !d.IsPlayerAggregate).ToDictionary(d => d.Collection, d => d.Treatment);
        plan.ShouldBe(new Dictionary<string, DeletionTreatment>
        {
            ["receipts"] = DeletionTreatment.Anonymize,
            ["gm_audit"] = DeletionTreatment.Anonymize,
            ["dataprotection"] = DeletionTreatment.NoPlayerData,
            ["gate"] = DeletionTreatment.NoPlayerData,
            ["leases"] = DeletionTreatment.NoPlayerData,
            ["identities"] = DeletionTreatment.Remove,
            ["sessions"] = DeletionTreatment.Remove,
            ["extref_claims"] = DeletionTreatment.Anonymize,
            ["counter_log"] = DeletionTreatment.Anonymize,
            ["gm_staff"] = DeletionTreatment.NoPlayerData,
            ["gm_staff_identities"] = DeletionTreatment.NoPlayerData,
            ["gm_sessions"] = DeletionTreatment.NoPlayerData,
        });
        registry.DeletionPlan().Where(d => d.IsPlayerAggregate).ShouldAllBe(d => d.Treatment == DeletionTreatment.Remove);
    }

    /// <summary>
    /// Slice 019 review r1 M4: the <c>v0.7.0</c> ledger stays in the purge as a retired collection (anonymized where it still
    /// exists) without being provisioned: it is neither a required collection nor in the deletion plan the provisioner reads for
    /// its reference indexes. A module that declares a collection of the same name owns it again.
    /// </summary>
    [Fact]
    public void The_retired_ledger_is_anonymized_by_the_purge_but_never_provisioned()
    {
        var registry = SampleHostRegistry();

        var retired = registry.RetiredDeletionPlan().ShouldHaveSingleItem();
        retired.ShouldBe(new CollectionDeletion("ledger", DeletionTreatment.Anonymize, "playerId", ModuleRegistry.PlatformOwner, Retired: true));
        registry.RequiredCollections().ShouldNotContain("ledger");
        registry.DeletionPlan().ShouldNotContain(d => d.Collection == "ledger");

        var owner = new ModuleRegistry();
        owner.Add(new IdentityModule(), serviceOnly: false);
        owner.Add(
            new DescriptorModule(new ModuleDescriptor { Name = "books", Collections = [new CollectionSpec("ledger", Deletion: DeletionTreatment.Remove)] }),
            serviceOnly: false);
        owner.RetiredDeletionPlan().ShouldBeEmpty();
    }

    [Fact]
    public void The_gm_module_no_longer_provisions_the_receipts_player_index()
    {
        // ix_receipts_player is platform-provisioned so the purge has it without the gm module (research R5).
        new GmModule().Describe().Collections.ShouldNotContain(c => c.Name == "receipts");
    }

    private sealed class DescriptorModule(ModuleDescriptor descriptor) : IGameModule
    {
        public ModuleDescriptor Describe() => descriptor;

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }
    }
}
