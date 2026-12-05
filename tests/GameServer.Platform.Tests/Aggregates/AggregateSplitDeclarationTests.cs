using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Actors;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Platform.Registry;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>Slice 026 T010-T012 (FR-001..FR-005, FR-050): the split declaration, its startup lines, the resolved plan and the presence default.</summary>
public sealed class AggregateSplitDeclarationTests
{
    private static readonly Func<JsonObject, JsonObject?> Copy = s => s;

    [Fact]
    public void SplitFrom_defaults_to_null_and_round_trips_on_the_typed_descriptor()
    {
        new PlayerAggregateDescriptor<SplitNoteState>("plain", 1, false, () => new SplitNoteState()).SplitFrom.ShouldBeNull();

        var split = new AggregateSplit("stats", 2, Copy);
        var descriptor = new PlayerAggregateDescriptor<SplitNoteState>("target", 1, false, () => new SplitNoteState()) { SplitFrom = split };

        descriptor.SplitFrom.ShouldBeSameAs(split);
        split.InitialSchemaVersion.ShouldBe(1);
        split.SourceAggregateId.ShouldBe("stats");
        split.SourceSchemaVersion.ShouldBe(2);
        split.InitialState.ShouldBeSameAs(Copy);
    }

    [Fact]
    public void The_fixture_declarations_are_valid_and_resolve_to_the_plan()
    {
        var registry = Registry(SplitProbe.Describe());

        Validate(registry).ShouldBeEmpty();
        registry.Splits.IsEmpty.ShouldBeFalse();
        registry.Splits.SourceOf(SplitProbe.Badges).ShouldBeSameAs(SplitProbe.StatsDescriptor);
        registry.Splits.SourceOf(SplitProbe.Streak).ShouldBeSameAs(SplitProbe.StatsDescriptor);
        registry.Splits.SourceOf(SplitProbe.Stats).ShouldBeNull();
        registry.Splits.TargetsOf(SplitProbe.Stats).Select(t => t.AggregateId).ShouldBe([SplitProbe.Badges, SplitProbe.Streak]);
        registry.Splits.TargetsOf(SplitProbe.Badges).ShouldBeEmpty();
    }

    [Fact]
    public void A_game_without_SplitFrom_has_an_empty_plan()
    {
        var registry = Registry(Aggregates([Plain("alpha"), Plain("beta")]));

        Validate(registry).ShouldBeEmpty();
        registry.Splits.IsEmpty.ShouldBeTrue();
        registry.Splits.TargetsOf("alpha").ShouldBeEmpty();
    }

    public static TheoryData<string, string, string> Invalid() => new()
    {
        { "unknown source", "missing", "names a source that is not registered" },
        { "source = target", "target", "is split from itself" },
        { "SourceSchemaVersion 0", "source", "has SourceSchemaVersion 0" },
        { "SourceSchemaVersion = source version", "source", "has SourceSchemaVersion 3" },
        { "InitialSchemaVersion 0", "source", "has InitialSchemaVersion 0" },
        { "InitialSchemaVersion > target version", "source", "has InitialSchemaVersion 3" },
        { "null function", "source", "has no InitialState" },
    };

    [Theory]
    [MemberData(nameof(Invalid))]
    public void Each_invalid_declaration_gives_exactly_one_line(string problem, string source, string expected)
    {
        var split = problem switch
        {
            "SourceSchemaVersion 0" => new AggregateSplit(source, 0, Copy),
            "SourceSchemaVersion = source version" => new AggregateSplit(source, 3, Copy),
            "InitialSchemaVersion 0" => new AggregateSplit(source, 2, Copy, initialSchemaVersion: 0),
            "InitialSchemaVersion > target version" => new AggregateSplit(source, 2, Copy, initialSchemaVersion: 3),
            "null function" => new AggregateSplit(source, 2, null!),
            _ => new AggregateSplit(source, 2, Copy),
        };
        var registry = Registry(Aggregates([Plain("source", 3), Plain("target", 2, split)]));

        var line = Validate(registry).ShouldHaveSingleItem();
        line.ShouldStartWith($"[module {SplitProbe.ModuleName}] aggregate 'target' split from '{source}' ");
        line.ShouldContain(expected);
        line.ShouldContain("Fix:");
        line.ShouldEndWith("(FG-062).");
    }

    [Fact]
    public void A_chain_gives_one_line_on_the_downstream_declaration()
    {
        var registry = Registry(Aggregates(
        [
            Plain("source", 3),
            Plain("middle", 3, new AggregateSplit("source", 2, Copy)),
            Plain("leaf", 1, new AggregateSplit("middle", 2, Copy)),
        ]));

        var line = Validate(registry).ShouldHaveSingleItem();
        line.ShouldBe(
            $"[module {SplitProbe.ModuleName}] aggregate 'leaf' split from 'middle' is chained: 'middle' is itself split from 'source'. " +
            "Fix: split from the original aggregate; chained splits are not supported (FG-062).");
    }

    [Fact]
    public void Profile_is_never_a_split_target()
    {
        var profile = new PlayerAggregateDescriptor<ProfileState>(ModuleRegistry.RequiredProfileAggregate, 1, true, () => new ProfileState())
        {
            SplitFrom = new AggregateSplit("source", 2, Copy),
        };
        var registry = new ModuleRegistry();
        registry.Add(new DescriptorModule(new ModuleDescriptor { Name = "identity", Aggregates = [profile] }), serviceOnly: false);
        registry.Add(new DescriptorModule(Aggregates([Plain("source", 3)])), serviceOnly: false);

        var line = Validate(registry).ShouldHaveSingleItem();
        line.ShouldStartWith("[module identity] aggregate 'profile' split from 'source' is on the required 'profile' aggregate");
        line.ShouldEndWith("(FG-062).");
    }

    [Fact]
    public void Profile_is_never_a_split_source()
    {
        var registry = Registry(Aggregates([Plain("target", 1, new AggregateSplit(ModuleRegistry.RequiredProfileAggregate, 1, Copy))]));

        var line = Validate(registry).ShouldHaveSingleItem();
        line.ShouldStartWith($"[module {SplitProbe.ModuleName}] aggregate 'target' split from 'profile' uses the required 'profile' aggregate as source");
        line.ShouldEndWith("(FG-062).");
    }

    [Fact]
    public void A_context_without_presence_support_throws_NotSupportedException()
    {
        ICommandContext context = new MinimalContext();

        Should.Throw<NotSupportedException>(() => context.Presence("stats")).Message.ShouldBe("This command context cannot report aggregate presence.");
    }

    private static PlayerAggregateDescriptor Plain(string id, int version = 1, AggregateSplit? split = null) =>
        new PlayerAggregateDescriptor<SplitNoteState>(
            id,
            version,
            false,
            () => new SplitNoteState(),
            Enumerable.Range(1, version - 1).Select(v => (IAggregateUpgrader)new DelegateAggregateUpgrader(v, s => s)).ToArray())
        {
            SplitFrom = split,
        };

    private static ModuleRegistry Registry(ModuleDescriptor module)
    {
        var registry = new ModuleRegistry();
        registry.Add(TestModules.Identity(), serviceOnly: false);
        registry.Add(new DescriptorModule(module), serviceOnly: false);
        return registry;
    }

    private static ModuleDescriptor Aggregates(PlayerAggregateDescriptor[] aggregates) =>
        new() { Name = SplitProbe.ModuleName, DependsOn = ["identity"], Aggregates = aggregates };

    private static IReadOnlyList<string> Validate(ModuleRegistry registry) =>
        registry.Validate(new GameServerOptions { GameId = "test", EnvironmentId = "dev" }, null);

    /// <summary>Implements only the required members of <see cref="ICommandContext"/>.</summary>
    private sealed class MinimalContext : ICommandContext
    {
        public ActorContext Actor => throw new NotSupportedException();

        public DateTimeOffset Now => DateTimeOffset.UnixEpoch;

        public string ConfigVersion => string.Empty;

        public IGameConfig Config => throw new NotSupportedException();

        public TState Get<TState>(string aggregateId)
            where TState : class => throw new NotSupportedException();

        public void Set<TState>(string aggregateId, TState state)
            where TState : class => throw new NotSupportedException();

        public ValueTask<bool> TryClaimAsync(string collection, string claimKey) => ValueTask.FromResult(false);

        public void AddOutbox(string kind, object payload)
        {
        }

        public string NewId(string purpose) => purpose;

        public long NewSeed(string purpose) => 0;
    }
}
