using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Config;
using GameServer.Platform.Registry;
using GameServer.Platform.Tests.Infrastructure;
using Sample.Counter;
using Shouldly;

namespace GameServer.Platform.Tests.Registry;

/// <summary>Registration rules enforced before traffic (ARC-06, ARC-07, DAT-09, API-11, SEC-07).</summary>
public sealed class ModuleRegistryTests
{
    private static readonly GameServerOptions ValidOptions = new() { GameId = "test", EnvironmentId = "dev" };

    private static readonly GameConfig EmptyConfig = new("t", new Dictionary<string, byte[]>(), []);

    private static ModuleRegistry Registry(params IGameModule[] modules)
    {
        var registry = new ModuleRegistry();
        foreach (var module in modules)
        {
            registry.Add(module, serviceOnly: false);
        }

        return registry;
    }

    private static DescriptorModule Module(string name, Func<ModuleDescriptor, ModuleDescriptor>? edit = null)
    {
        var descriptor = new ModuleDescriptor { Name = name };
        return new DescriptorModule(edit?.Invoke(descriptor) ?? descriptor);
    }

    private static IReadOnlyList<string> Validate(ModuleRegistry registry, GameServerOptions? options = null) =>
        registry.Validate(options ?? ValidOptions, null);

    [Fact]
    public void Valid_registration_has_no_violations()
    {
        Validate(Registry(TestModules.Identity(), TestModules.Counter(), TestModules.Probe())).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("", "dev")]
    [InlineData("test", "")]
    [InlineData("Bad-Id", "dev")]
    public void Missing_or_invalid_deployment_ids_fail(string gameId, string environmentId)
    {
        var errors = Validate(Registry(TestModules.Identity()), new GameServerOptions { GameId = gameId, EnvironmentId = environmentId });

        errors.ShouldContain(e => e.Contains("[deployment]") && e.Contains("ARC-10"));
    }

    [Fact]
    public void Missing_profile_aggregate_fails()
    {
        Validate(Registry(Module("x"))).ShouldContain(e => e.Contains("'profile'"));
    }

    [Fact]
    public void Missing_dependency_names_module_and_fix()
    {
        var errors = Validate(Registry(TestModules.Counter()));

        errors.ShouldContain(e => e.Contains("[module sample.counter]") && e.Contains("'identity'") && e.Contains("Fix:"));
    }

    [Fact]
    public void Duplicate_module_fails()
    {
        Validate(Registry(TestModules.Identity(), TestModules.Identity())).ShouldContain(e => e.Contains("registered twice"));
    }

    [Fact]
    public void Duplicate_command_handler_fails()
    {
        var dup = Module("dup", d => new ModuleDescriptor
        {
            Name = d.Name,
            Commands = [Command.Define<IncrementCommand, IncrementResult>(IncrementHandler.Descriptor).HandledBy<IncrementHandler>()],
        });

        Validate(Registry(TestModules.Identity(), TestModules.Counter(), dup))
            .ShouldContain(e => e.Contains("'counter.increment' is already registered"));
    }

    [Fact]
    public void Too_many_touches_or_unknown_aggregate_fails()
    {
        var bad = Module("bad", d => new ModuleDescriptor
        {
            Name = d.Name,
            Commands =
            [
                Command.Define<IncrementCommand, IncrementResult>(
                    new CommandDescriptor("bad.five", ["profile", "counter", "a", "b", "c"])).HandledBy<IncrementHandler>(),
            ],
        });

        var errors = Validate(Registry(TestModules.Identity(), TestModules.Counter(), bad));

        errors.ShouldContain(e => e.Contains("touches 5 aggregates"));
        errors.ShouldContain(e => e.Contains("unknown aggregate 'a'"));
    }

    [Fact]
    public void More_than_sixteen_aggregates_fails()
    {
        var many = Module("many", d => new ModuleDescriptor
        {
            Name = d.Name,
            Aggregates = Enumerable.Range(0, 16)
                .Select(i => (PlayerAggregateDescriptor)new PlayerAggregateDescriptor<CounterState>($"agg{i:00}", 1, false, () => new CounterState()))
                .ToArray(),
        });

        Validate(Registry(TestModules.Identity(), many)).ShouldContain(e => e.Contains("17 player aggregates"));
    }

    /// <summary>Slice 019 FR-032: a compact aggregate with a required member (also below a collection) cannot start.</summary>
    [Fact]
    public void Compact_aggregate_with_a_required_member_fails()
    {
        var compact = Module("compact", d => new ModuleDescriptor
        {
            Name = d.Name,
            Aggregates =
            [
                new PlayerAggregateDescriptor<RequiredState>("compact_required", 1, false, () => new RequiredState { Id = "x" }) { StateFormat = StateFormat.Compact },
                new PlayerAggregateDescriptor<RequiredState>("standard_required", 1, false, () => new RequiredState { Id = "x" }),
            ],
        });

        var errors = Validate(Registry(TestModules.Identity(), compact));

        errors.ShouldHaveSingleItem().ShouldBe(
            "[module compact] aggregate 'compact_required' is stored compact but RequiredState has required member(s) Id, Items.Name: compact " +
            "storage leaves a default value out and reading it back would fail. Fix: drop 'required' (give the member its type's default) or keep " +
            "StateFormat.Standard (FR-032).");
    }

    /// <summary>
    /// Slice 019 review r1 M6: the startup check runs the compact round trip of every member, so the initializer trap (a stored
    /// default read back as the initializer's value) fails startup with one line per member; a standard aggregate is not checked.
    /// </summary>
    [Fact]
    public void Compact_aggregate_whose_members_do_not_survive_the_round_trip_fails_with_a_line_per_member()
    {
        var compact = Module("compact", d => new ModuleDescriptor
        {
            Name = d.Name,
            Aggregates =
            [
                new PlayerAggregateDescriptor<InitializedState>("compact_level", 1, false, () => new InitializedState()) { StateFormat = StateFormat.Compact },
                new PlayerAggregateDescriptor<InitializedState>("standard_level", 1, false, () => new InitializedState()),
            ],
        });

        var errors = Validate(Registry(TestModules.Identity(), compact));

        errors.ShouldBe(
        [
            "[module compact] aggregate 'compact_level' is stored compact but InitializedState.Level does not survive it: set to its default (0), " +
            "the member is left out of the compact document and reads back as 1. Fix: remove the member initializer or constructor default (the " +
            "type's default must be the member's default), or keep StateFormat.Standard (FR-032).",
            "[module compact] aggregate 'compact_level' is stored compact but InitializedState.Slots.Count does not survive it: set to its default " +
            "(0), the member is left out of the compact document and reads back as 1. Fix: remove the member initializer or constructor default " +
            "(the type's default must be the member's default), or keep StateFormat.Standard (FR-032).",
        ]);
    }

    /// <summary>
    /// Review r1 M6: a state type the check cannot build a sample of is reported (startup fails), never an exception; review r2 m2:
    /// the line names the way out (<see cref="PlayerAggregateDescriptor.CompactSample"/>).
    /// </summary>
    [Fact]
    public void Compact_aggregate_the_check_cannot_sample_fails_with_a_clear_line()
    {
        var line = Validate(Registry(TestModules.Identity(), RatioModule<RatioState>(sample: null))).ShouldHaveSingleItem();

        line.ShouldStartWith("[module compact] aggregate 'compact_ratio' is stored compact but the startup check cannot build a sample of RatioState (");
        line.ShouldEndWith(
            "), so its compact round trip is unverified. Fix: set CompactSample on the descriptor (a state with every member set), keep " +
            "StateFormat.Standard, or use member types StorageConformance.Check<TState>() can fill (FR-032).");
    }

    /// <summary>Review r2 m2: with a <see cref="PlayerAggregateDescriptor.CompactSample"/> the round trip runs from it and startup passes.</summary>
    [Fact]
    public void Compact_aggregate_with_a_compact_sample_passes_the_check()
    {
        Validate(Registry(TestModules.Identity(), RatioModule<RatioState>(() => new RatioState { Ratio = (Half)1.5, Count = 4 }))).ShouldBeEmpty();
    }

    /// <summary>Review r2 m2: the round trip from the given sample still finds an initializer default.</summary>
    [Fact]
    public void A_compact_sample_does_not_hide_an_initializer_default()
    {
        var line = Validate(Registry(TestModules.Identity(), RatioModule<LeveledRatioState>(() => new LeveledRatioState { Ratio = (Half)1.5, Level = 7 })))
            .ShouldHaveSingleItem();

        line.ShouldStartWith("[module compact] aggregate 'compact_ratio' is stored compact but LeveledRatioState.Level does not survive it:");
    }

    /// <summary>Review r2 m2: a sample factory that throws or returns another type is a line, never a crash.</summary>
    [Fact]
    public void A_compact_sample_that_throws_or_has_another_type_fails_with_a_clear_line()
    {
        Validate(Registry(TestModules.Identity(), RatioModule<RatioState>(() => throw new InvalidOperationException("no sample"))))
            .ShouldBe(["[module compact] aggregate 'compact_ratio' is stored compact but its CompactSample threw InvalidOperationException: no sample. " +
                       "Fix: make CompactSample return a state with every member set (FR-032)."]);
        Validate(Registry(TestModules.Identity(), RatioModule<RatioState>(() => new DatedState())))
            .ShouldBe(["[module compact] aggregate 'compact_ratio' is stored compact but its CompactSample returned DatedState, not a RatioState. " +
                       "Fix: make CompactSample return a state of the aggregate's type with every member set (FR-032)."]);
    }

    /// <summary>Review r2 m2: the common BCL member types have built-in sample values, so a state of them passes without a sample.</summary>
    [Fact]
    public void Compact_aggregate_of_common_bcl_types_passes_without_a_sample()
    {
        var compact = Module("compact", d => new ModuleDescriptor
        {
            Name = d.Name,
            Aggregates = [new PlayerAggregateDescriptor<DatedState>("compact_dated", 1, false, () => new DatedState()) { StateFormat = StateFormat.Compact }],
        });

        Validate(Registry(TestModules.Identity(), compact)).ShouldBeEmpty();
    }

    private static DescriptorModule RatioModule<TState>(Func<object>? sample)
        where TState : class, new()
    {
        return Module("compact", d => new ModuleDescriptor
        {
            Name = d.Name,
            Aggregates =
            [
                new PlayerAggregateDescriptor<TState>("compact_ratio", 1, false, () => new TState())
                {
                    StateFormat = StateFormat.Compact,
                    CompactSample = sample,
                },
            ],
        });
    }

    [Fact]
    public void Missing_upgrader_fails()
    {
        var noUpgrader = Module("v3", d => new ModuleDescriptor
        {
            Name = d.Name,
            Aggregates = [new PlayerAggregateDescriptor<CounterState>("vthree", 3, false, () => new CounterState())],
        });

        Validate(Registry(TestModules.Identity(), noUpgrader)).ShouldContain(e => e.Contains("upgrader from v1"));
    }

    [Fact]
    public void Error_code_range_overlap_and_duplicates_fail()
    {
        var clash = Module("clash", d => new ModuleDescriptor
        {
            Name = d.Name,
            ErrorCodes = new ErrorCodeSet(10050, 10150, new ErrorCode(10060, "COUNTER_LIMIT_EXCEEDED", 200, false, "dup")),
        });
        var core = Module("core-clash", d => new ModuleDescriptor
        {
            Name = d.Name,
            ErrorCodes = new ErrorCodeSet(500, 600, new ErrorCode(500, "bad name", 200, false, "x")),
        });

        var errors = Validate(Registry(TestModules.Identity(), TestModules.Counter(), clash, core));

        errors.ShouldContain(e => e.Contains("[module clash]") && e.Contains("overlaps 'sample.counter'"));
        errors.ShouldContain(e => e.Contains("'COUNTER_LIMIT_EXCEEDED' duplicates"));
        errors.ShouldContain(e => e.Contains("[module core-clash]") && e.Contains("overlaps 'core'"));
        errors.ShouldContain(e => e.Contains("'bad name' is invalid"));
    }

    [Fact]
    public void Gm_command_permission_must_be_in_catalog()
    {
        var gm = Module("gmmod", d => new ModuleDescriptor
        {
            Name = d.Name,
            Commands =
            [
                Command.Define<IncrementCommand, IncrementResult>(
                    new CommandDescriptor("gmmod.adjust", ["counter"], profile: SecurityProfile.Gm, permission: "nope")).HandledBy<IncrementHandler>(),
            ],
        });

        Validate(Registry(TestModules.Identity(), TestModules.Counter(), gm)).ShouldContain(e => e.Contains("permission 'nope'"));
    }

    [Fact]
    public void Required_config_file_must_exist()
    {
        var needsConfig = Module("needs", d => new ModuleDescriptor { Name = d.Name, RequiredConfigFiles = ["shop.json"] });
        var config = new GameConfig("t", new Dictionary<string, byte[]>(), []);

        Registry(TestModules.Identity(), needsConfig).Validate(ValidOptions, config)
            .ShouldContain(e => e.Contains("required config file 'shop.json'") && e.Contains("CFG-01"));
    }

    [Theory]
    [InlineData("list")]
    [InlineData("declaration")]
    [InlineData("catalog")]
    public void Each_source_of_a_required_file_gives_the_existing_line(string source)
    {
        var needsConfig = Module("needs", d => source switch
        {
            "list" => new ModuleDescriptor { Name = d.Name, RequiredConfigFiles = ["shop.json"] },
            "declaration" => new ModuleDescriptor { Name = d.Name, ConfigFiles = [GameServer.Config.ConfigFileDeclaration.Required("shop.json")] },
            _ => new ModuleDescriptor { Name = d.Name, ConfigCatalogs = [GameServer.Config.ConfigCatalogDeclaration.Of<object>(_ => null, "shop.json")] },
        });

        Registry(TestModules.Identity(), needsConfig).ValidateConfig(EmptyConfig).ShouldBe(
            ["[module needs] required config file 'shop.json' is missing. Fix: add it to config/base/manifest.json 'files' and to config/base (CFG-01)."]);
    }

    [Fact]
    public void A_file_named_by_every_source_is_one_line_and_an_optional_catalog_file_is_none()
    {
        var both = Module("both", d => new ModuleDescriptor
        {
            Name = d.Name,
            RequiredConfigFiles = ["shop.json"],
            ConfigFiles = [GameServer.Config.ConfigFileDeclaration.Required("shop.json"), GameServer.Config.ConfigFileDeclaration.Optional("extra.json")],
            ConfigCatalogs = [GameServer.Config.ConfigCatalogDeclaration.Of<object>(_ => null, "shop.json", "extra.json")],
        });

        ModuleRegistry.RequiredConfigFiles(both.Describe()).ShouldBe(["shop.json"]);
        Registry(TestModules.Identity(), both).ValidateConfig(EmptyConfig).Count.ShouldBe(1);
    }

    [Fact]
    public void ReplaceHandler_of_unknown_command_is_reported()
    {
        var registry = Registry(TestModules.Identity());
        registry.ReplaceHandler("nope.cmd", typeof(IncrementHandler));

        Validate(registry).ShouldContain(e => e.Contains("ReplaceHandler('nope.cmd')"));
    }

    [Fact]
    public void ReplaceHandler_swaps_the_handler_type()
    {
        var registry = Registry(TestModules.Identity(), TestModules.Counter());
        registry.ReplaceHandler(IncrementHandler.Operation, typeof(DoubleIncrementHandler));

        registry.GetCommand(IncrementHandler.Operation).HandlerType.ShouldBe(typeof(DoubleIncrementHandler));
        Validate(registry).ShouldBeEmpty();
    }

    private static IReadOnlyList<string> ValidateWith(params IGameModule[] extra) =>
        Validate(Registry([TestModules.Identity(), TestModules.Counter(), .. extra]));

    [Fact]
    public void Module_collection_without_deletion_treatment_fails_naming_module_and_collection()
    {
        var bad = Module("bag", d => new ModuleDescriptor { Name = d.Name, Collections = [new CollectionSpec("bag_items")] });

        ValidateWith(bad).ShouldContain(e => e.Contains("[module bag]") && e.Contains("'bag_items'") && e.Contains("no deletion treatment"));
    }

    [Fact]
    public void Projection_target_without_collection_spec_or_treatment_fails()
    {
        var noSpec = Module("feed", d => new ModuleDescriptor { Name = d.Name, OutboxProjections = [new OutboxProjection("feed.kind", "feed_log")] });
        var noTreatment = Module("feed2", d => new ModuleDescriptor
        {
            Name = d.Name,
            Collections = [new CollectionSpec("feed2_log")],
            OutboxProjections = [new OutboxProjection("feed2.kind", "feed2_log")],
        });

        var errors = ValidateWith(noSpec, noTreatment);

        errors.ShouldContain(e => e.Contains("[module feed]") && e.Contains("'feed_log'") && e.Contains("no CollectionSpec"));
        errors.ShouldContain(e => e.Contains("[module feed2]") && e.Contains("'feed2_log'") && e.Contains("no deletion treatment"));
    }

    [Fact]
    public void Conflicting_treatments_fail_and_an_index_only_redeclaration_is_allowed()
    {
        var a = Module("a", d => new ModuleDescriptor { Name = d.Name, Collections = [new CollectionSpec("shared_log", Deletion: DeletionTreatment.Anonymize)] });
        var b = Module("b", d => new ModuleDescriptor { Name = d.Name, Collections = [new CollectionSpec("shared_log", Deletion: DeletionTreatment.Remove)] });
        var indexOnly = Module("c", d => new ModuleDescriptor
        {
            Name = d.Name,
            Collections = [new CollectionSpec("shared_log", [new IndexSpec("ix_shared_log_at", "at")])],
        });

        ValidateWith(a, b).ShouldContain(e => e.Contains("[module b]") && e.Contains("'shared_log'") && e.Contains("module 'a' declares Anonymize"));
        ValidateWith(a, indexOnly).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("receipts", DeletionTreatment.Remove)]
    [InlineData("gm_audit", DeletionTreatment.NoPlayerData)]
    [InlineData("pa_profile", DeletionTreatment.Anonymize)]
    [InlineData("account_deletions", DeletionTreatment.NoPlayerData)]
    [InlineData("leases", DeletionTreatment.Remove)]
    public void Platform_collection_redeclared_with_another_treatment_fails(string collection, DeletionTreatment treatment)
    {
        var bad = Module("bad", d => new ModuleDescriptor { Name = d.Name, Collections = [new CollectionSpec(collection, Deletion: treatment)] });

        ValidateWith(bad).ShouldContain(e => e.Contains("[module bad]") && e.Contains($"'{collection}' is owned by the platform"));
    }

    [Fact]
    public void Platform_collection_redeclared_with_its_own_treatment_is_allowed()
    {
        var same = Module("same", d => new ModuleDescriptor
        {
            Name = d.Name,
            Collections = [new CollectionSpec("receipts", Deletion: DeletionTreatment.Anonymize), new CollectionSpec("gm_audit")],
        });

        ValidateWith(same).ShouldBeEmpty();
    }

    [Fact]
    public void Module_step_treatment_without_a_step_fails()
    {
        var bad = Module("stepless", d => new ModuleDescriptor
        {
            Name = d.Name,
            Collections = [new CollectionSpec("stepless_data", Deletion: DeletionTreatment.ModuleStep)],
        });
        var good = Module("stepped", d => new ModuleDescriptor
        {
            Name = d.Name,
            Collections = [new CollectionSpec("stepped_data", Deletion: DeletionTreatment.ModuleStep)],
            DeletionSteps = [new DeletionStepRegistration("stepped.erase", typeof(NoOpDeletionStep))],
        });

        ValidateWith(bad).ShouldContain(e => e.Contains("[module stepless]") && e.Contains("'stepless_data'") && e.Contains("no deletion step"));
        ValidateWith(good).ShouldBeEmpty();
    }

    [Fact]
    public void Invalid_player_field_fails()
    {
        var bad = Module("pf", d => new ModuleDescriptor
        {
            Name = d.Name,
            Collections = [new CollectionSpec("pf_log", Deletion: DeletionTreatment.Remove, PlayerField: "player id")],
        });

        ValidateWith(bad).ShouldContain(e => e.Contains("[module pf]") && e.Contains("'pf_log'") && e.Contains("invalid player field"));
    }

    [Fact]
    public void Duplicate_step_name_and_step_type_without_the_contract_fail()
    {
        var a = Module("sa", d => new ModuleDescriptor { Name = d.Name, DeletionSteps = [new DeletionStepRegistration("shared.erase", typeof(NoOpDeletionStep))] });
        var b = Module("sb", d => new ModuleDescriptor
        {
            Name = d.Name,
            DeletionSteps = [new DeletionStepRegistration("shared.erase", typeof(NoOpDeletionStep)), new DeletionStepRegistration("sb.bad", typeof(string))],
        });

        var errors = ValidateWith(a, b);

        errors.ShouldContain(e => e.Contains("[module sb]") && e.Contains("'shared.erase' is already registered by module 'sa'"));
        errors.ShouldContain(e => e.Contains("[module sb]") && e.Contains("'sb.bad'") && e.Contains("does not implement IAccountDeletionStep"));
    }

    [Fact]
    public void Duplicate_bad_or_untyped_jobs_fail_naming_module_and_job()
    {
        var a = Module("ja", d => new ModuleDescriptor { Name = d.Name, Jobs = [new JobDescriptor("shared.job", typeof(NoOpJob), 60)] });
        var b = Module("jb", d => new ModuleDescriptor
        {
            Name = d.Name,
            Jobs =
            [
                new JobDescriptor("shared.job", typeof(NoOpJob), 60),
                new JobDescriptor("Bad Name", typeof(NoOpJob), 60),
                new JobDescriptor("jb.untyped", typeof(string), 60),
                new JobDescriptor("jb.fast", typeof(NoOpJob), 1),
            ],
        });

        var errors = ValidateWith(a, b);

        errors.ShouldContain(e => e.Contains("[module jb]") && e.Contains("job 'shared.job' is already registered by module 'ja'"));
        errors.ShouldContain(e => e.Contains("[module jb]") && e.Contains("job name 'Bad Name' is invalid"));
        errors.ShouldContain(e => e.Contains("[module jb]") && e.Contains("'jb.untyped'") && e.Contains("does not implement ILeaseJob"));
        errors.ShouldContain(e => e.Contains("[module jb]") && e.Contains("'jb.fast'") && e.Contains("default interval"));
        ValidateWith(a).ShouldBeEmpty();
    }

    [Fact]
    public void A_job_override_must_name_a_registered_job()
    {
        var registry = Registry(TestModules.Identity(), TestModules.Counter(), Module("ja", d => new ModuleDescriptor { Name = d.Name, Jobs = [new JobDescriptor("ja.job", typeof(NoOpJob), 60)] }));
        var options = new GameServerOptions { GameId = "test", EnvironmentId = "dev" };
        options.Jobs.Settings["ja.job"] = new GameServer.Platform.Jobs.JobOverride { IntervalSeconds = 60 };

        Validate(registry, options).ShouldBeEmpty();

        options.Jobs.Settings["ja.jbo"] = new GameServer.Platform.Jobs.JobOverride { Enabled = false };
        Validate(registry, options).ShouldHaveSingleItem().ShouldBe("[jobs] GameServer:Jobs:Settings:ja.jbo names no registered job. Fix: use one of: ja.job.");
    }

    /// <summary>
    /// Round 2 E1: an override set by an environment variable carries the job name in upper case
    /// (<c>GAMESERVER_JOBS_SETTINGS_SWEEP_ENABLED</c>); it names the registered job whatever its case.
    /// </summary>
    [Fact]
    public void A_job_override_names_its_job_whatever_the_case()
    {
        var registry = Registry(TestModules.Identity(), TestModules.Counter(), Module("ja", d => new ModuleDescriptor { Name = d.Name, Jobs = [new JobDescriptor("sweep", typeof(NoOpJob), 60)] }));
        var options = new GameServerOptions { GameId = "test", EnvironmentId = "dev" };
        options.Jobs.Settings["SWEEP"] = new GameServer.Platform.Jobs.JobOverride { Enabled = false };

        Validate(registry, options).ShouldBeEmpty();
        options.Jobs.IsJobEnabled("sweep").ShouldBeFalse();
    }

    [Fact]
    public void Two_jobs_whose_names_differ_only_by_case_fail_the_start()
    {
        var a = Module("ja", d => new ModuleDescriptor { Name = d.Name, Jobs = [new JobDescriptor("shared.job", typeof(NoOpJob), 60)] });
        var b = Module("jb", d => new ModuleDescriptor { Name = d.Name, Jobs = [new JobDescriptor("Shared.Job", typeof(NoOpJob), 60)] });

        var errors = ValidateWith(a, b);

        errors.ShouldContain(
            "[module jb] job 'Shared.Job' differs only by case from job 'shared.job' of module 'ja'. " +
            "Fix: job names must be unique ignoring case; an override of GameServer:Jobs:Settings names its job ignoring case (JOB-01).");
    }

    [Fact]
    public void Job_and_purge_settings_outside_their_bounds_fail()
    {
        var options = new GameServerOptions { GameId = "test", EnvironmentId = "dev" };
        options.Jobs.LeaseSeconds = 20;
        options.Jobs.RenewSeconds = 30;
        options.Jobs.PollSeconds = 1;
        options.Jobs.Settings["x.job"] = new GameServer.Platform.Jobs.JobOverride { IntervalSeconds = 5 };
        options.Purge.BatchSize = 101;
        options.Purge.MaxRetryDelayMinutes = 5;

        var errors = Validate(Registry(TestModules.Identity()), options);

        errors.ShouldContain(e => e.Contains("GameServer:Jobs:LeaseSeconds (20)"));
        errors.ShouldContain(e => e.Contains("GameServer:Jobs:RenewSeconds (30)"));
        errors.ShouldContain(e => e.Contains("GameServer:Jobs:PollSeconds (1)"));
        errors.ShouldContain(e => e.Contains("GameServer:Jobs:Settings:x.job:IntervalSeconds (5)"));
        errors.ShouldContain(e => e.Contains("[jobs] GameServer:Jobs:Settings:x.job names no registered job"));
        errors.ShouldContain(e => e.Contains("GameServer:Purge:BatchSize (101)"));
        errors.ShouldContain(e => e.Contains("GameServer:Purge:MaxRetryDelayMinutes (5)"));
    }

    [Fact]
    public void Lease_must_outlive_three_transaction_expirations()
    {
        var options = new GameServerOptions { GameId = "test", EnvironmentId = "dev" };
        options.Transactions.ExpirationSeconds = 25;

        Validate(Registry(TestModules.Identity()), options).ShouldContain(e => e.Contains("GameServer:Jobs:LeaseSeconds (60)"));
    }

    [Fact]
    public void Transaction_expiration_above_sixty_seconds_is_refused()
    {
        var options = new GameServerOptions { GameId = "test", EnvironmentId = "dev" };
        options.Transactions.ExpirationSeconds = 61;
        options.Jobs.LeaseSeconds = 600;

        Validate(Registry(TestModules.Identity()), options)
            .ShouldContain(e => e.Contains("GameServer:Transactions:ExpirationSeconds is 61; it must be at most 60"));

        options.Transactions.ExpirationSeconds = 60;
        Validate(Registry(TestModules.Identity()), options).ShouldNotContain(e => e.Contains("ExpirationSeconds is"));
    }

    [Fact]
    public void Deletion_plan_lists_platform_collections_first_then_modules_in_registration_order()
    {
        var registry = Registry(TestModules.Identity(), TestModules.Counter(), TestModules.Probe());

        var plan = registry.DeletionPlan().Select(d => (d.Collection, d.Treatment, d.Owner)).ToArray();

        plan.ShouldBe(
        [
            ("receipts", DeletionTreatment.Anonymize, "platform"),
            ("gm_audit", DeletionTreatment.Anonymize, "platform"),
            ("dataprotection", DeletionTreatment.NoPlayerData, "platform"),
            ("gate", DeletionTreatment.NoPlayerData, "platform"),
            ("leases", DeletionTreatment.NoPlayerData, "platform"),
            ("pa_profile", DeletionTreatment.Remove, "platform"),
            ("pa_counter", DeletionTreatment.Remove, "platform"),
            ("pa_probe", DeletionTreatment.Remove, "platform"),
            ("pa_probe_hidden", DeletionTreatment.Remove, "platform"),
            ("counter_log", DeletionTreatment.Anonymize, "sample.counter"),
            ("probe_claims", DeletionTreatment.Anonymize, "probe"),
        ]);
        registry.DeletionPlan().Where(d => d.IsPlayerAggregate).Select(d => d.Collection).ShouldAllBe(c => c.StartsWith("pa_"));
        registry.DeletionPlan().ShouldNotContain(d => d.Collection == "account_deletions");
        registry.RequiredCollections().ShouldContain("leases");
        registry.RequiredCollections().ShouldContain("account_deletions");
        registry.TransactionOnlyCollections().ShouldContain("account_deletions");
        registry.TransactionOnlyCollections().ShouldNotContain("leases");
    }

    private sealed class NoOpDeletionStep : GameServer.Privacy.IAccountDeletionStep
    {
        public ValueTask RunAsync(GameServer.Privacy.IPlayerDataEraser eraser, CancellationToken cancellationToken) => ValueTask.CompletedTask;
    }

    private sealed class NoOpJob : GameServer.Jobs.ILeaseJob
    {
        public Task RunAsync(GameServer.Jobs.IJobContext context) => Task.CompletedTask;
    }

    private sealed class DoubleIncrementHandler : ICommandHandler<IncrementCommand, IncrementResult>
    {
        public ValueTask<CommandOutcome<IncrementResult>> HandleAsync(IncrementCommand request, ICommandContext context) =>
            ValueTask.FromResult(CommandOutcome<IncrementResult>.Ok(new IncrementResult(request.By * 2)));
    }

    public sealed record RequiredState
    {
        public required string Id { get; init; }

        public IReadOnlyList<RequiredItem> Items { get; init; } = [];
    }

    public sealed record RequiredItem
    {
        public required string Name { get; init; }
    }

    /// <summary>The initializer trap: a stored 0 would read back as 1 (also in a list element's constructor default).</summary>
    public sealed record InitializedState
    {
        public int Level { get; init; } = 1;

        public long Xp { get; init; }

        public IReadOnlyList<InitializedSlot> Slots { get; init; } = [];
    }

    public sealed record InitializedSlot(string Item, int Count = 1);

    /// <summary>Member types with built-in sample values since review r2 m2.</summary>
    public sealed record DatedState
    {
        public DateOnly Day { get; init; }

        public TimeOnly At { get; init; }

        public char Grade { get; init; }

        public Int128 Big { get; init; }

        public UInt128 Huge { get; init; }

        public Uri? Link { get; init; }

        public IReadOnlyList<DateOnly> Days { get; init; } = [];
    }

    /// <summary>A value-type member the check has no sample value for (<see cref="Half"/>).</summary>
    public sealed record RatioState
    {
        public Half Ratio { get; init; }

        public int Count { get; init; }
    }

    /// <summary><see cref="RatioState"/> with an initializer default the compact round trip must still catch.</summary>
    public sealed record LeveledRatioState
    {
        public Half Ratio { get; init; }

        public int Level { get; init; } = 1;
    }
}
