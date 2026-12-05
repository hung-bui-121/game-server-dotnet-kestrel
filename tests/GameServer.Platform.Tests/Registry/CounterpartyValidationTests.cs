using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Modules;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Registry;

/// <summary>
/// Slice 028 T010, T011 (FR-001, FR-002, FR-005, FR-014): the counterparty registration (fluent API, ReplaceHandler, default members of
/// <see cref="ICommandContext"/>) and one startup line per counterparty fault.
/// </summary>
public sealed class CounterpartyValidationTests
{
    private const string Prefix = "[module cp] command 'cp.give'";
    private static readonly GameServerOptions Options = new() { GameId = "test", EnvironmentId = "dev" };

    [Fact]
    public void WithCounterparty_keeps_the_descriptor_and_handler_and_WithHandler_keeps_the_resolver()
    {
        var registration = CounterpartyModule.Give;

        registration.Descriptor.ShouldBeSameAs(GiveHandler.Descriptor);
        registration.HandlerType.ShouldBe(typeof(GiveHandler));
        registration.CounterpartyResolverType.ShouldBe(typeof(GiveCounterparty));
        registration.WithHandler(typeof(OtherGiveHandler)).CounterpartyResolverType.ShouldBe(typeof(GiveCounterparty));
        new CommandRegistration<GiveRequest, GiveResult>(GiveHandler.Descriptor, typeof(GiveHandler)).CounterpartyResolverType.ShouldBeNull();
        new CommandRegistration<GiveRequest, GiveResult>(GiveHandler.Descriptor, typeof(GiveHandler), null).CounterpartyResolverType.ShouldBeNull();
        new CommandDescriptor("x.y", ["a"]).CounterpartyTouches.ShouldBeEmpty();
    }

    [Fact]
    public async Task Default_members_refuse_the_counterparty_and_forward_the_actors_own_outbox_entry()
    {
        var context = new MinimalContext();

        context.AsInterface.CounterpartyPlayerId.ShouldBeNull();
        Should.Throw<NotSupportedException>(() => context.AsInterface.GetCounterparty<CpState>("a"));
        Should.Throw<NotSupportedException>(() => context.AsInterface.SetCounterparty("a", new CpState()));
        await Should.ThrowAsync<NotSupportedException>(async () => await context.AsInterface.ReassignClaimAsync("c", "k", "p1", "p2"));
        Should.Throw<NotSupportedException>(() => context.AsInterface.AddOutbox("kind", new { }, "p_other"));
        context.AsInterface.AddOutbox("kind", new { }, MinimalContext.PlayerId);
        context.Added.ShouldBe(["kind"]);
    }

    [Fact]
    public void A_valid_counterparty_command_adds_no_line()
    {
        Validate(CounterpartyModule.Give).ShouldBeEmpty();
    }

    [Fact]
    public void ReplaceHandler_keeps_the_counterparty_resolver()
    {
        var registry = Registry(CounterpartyModule.Give);

        registry.ReplaceHandler(GiveHandler.Operation, typeof(OtherGiveHandler));

        registry.Validate(Options, null).ShouldBeEmpty();
        registry.Commands[GiveHandler.Operation].CounterpartyResolverType.ShouldBe(typeof(GiveCounterparty));
    }

    [Fact]
    public void Three_counterparty_touches_are_one_line()
    {
        var lines = Validate(Give(Descriptor(counterparty: [CounterpartyModule.Bank, CounterpartyModule.Note, CounterpartyModule.Purse])));

        lines.ShouldHaveSingleItem().ShouldBe(
            $"{Prefix} declares 3 counterparty touches. Fix: declare 0..2 distinct aggregates in counterpartyTouches (slice 028 FR-001).");
    }

    [Fact]
    public void Touches_and_counterparty_touches_over_four_are_one_line()
    {
        var lines = Validate(Give(Descriptor(touches: [CounterpartyModule.Purse, CounterpartyModule.Note, "profile"], counterparty: [CounterpartyModule.Bank, CounterpartyModule.Purse])));

        lines.ShouldHaveSingleItem().ShouldBe(
            $"{Prefix} touches 3 aggregates and 2 of its counterparty. Fix: keep Touches + counterpartyTouches within 4 (DAT-04, slice 028 FR-001).");
    }

    [Fact]
    public void An_unknown_counterparty_aggregate_is_one_line()
    {
        Validate(Give(Descriptor(counterparty: ["cp_missing"]))).ShouldHaveSingleItem().ShouldBe(
            $"{Prefix} references unknown counterparty aggregate 'cp_missing'. Fix: register the aggregate or fix counterpartyTouches.");
    }

    [Fact]
    public void Counterparty_touches_without_a_resolver_are_one_line()
    {
        var registration = Command.Define<GiveRequest, GiveResult>(GiveHandler.Descriptor).HandledBy<GiveHandler>();

        Validate(registration).ShouldHaveSingleItem().ShouldBe(
            $"{Prefix} declares counterpartyTouches without a counterparty resolver. Fix: register it with .WithCounterparty<TResolver>() or remove " +
            "counterpartyTouches (slice 028 FR-001).");
    }

    [Fact]
    public void A_resolver_without_counterparty_touches_is_one_line()
    {
        Validate(Give(Descriptor(counterparty: []))).ShouldHaveSingleItem().ShouldBe(
            $"{Prefix} has counterparty resolver GiveCounterparty but no counterpartyTouches. Fix: declare the counterparty's aggregates in the " +
            "descriptor or remove .WithCounterparty (slice 028 FR-001).");
    }

    [Fact]
    public void A_scoped_counterparty_command_is_one_line()
    {
        var registration = new CommandRegistration<GiveRequest, GiveResult>(GiveHandler.Descriptor, typeof(GiveHandler), typeof(GiveScope), typeof(GiveCounterparty));

        Validate(registration).ShouldHaveSingleItem().ShouldBe(
            $"{Prefix} is scoped by GiveScope and has counterparty resolver GiveCounterparty. Fix: a command is scoped (.ScopedBy) or has a " +
            "counterparty (.WithCounterparty), not both (slice 028 FR-001).");
    }

    [Fact]
    public void A_split_target_as_counterparty_touch_is_one_line()
    {
        var registry = new ModuleRegistry();
        registry.Add(TestModules.Identity(), serviceOnly: false);
        registry.Add(CounterpartyModule.Create(Give(Descriptor(counterparty: [SplitTarget]))), serviceOnly: false);
        registry.Add(SplitModule(), serviceOnly: false);

        // The split itself is invalid here (a version-1 source); only the counterparty line matters.
        registry.Validate(Options, null).Where(l => l.StartsWith(Prefix, StringComparison.Ordinal)).ShouldHaveSingleItem().ShouldBe(
            $"{Prefix} declares counterparty aggregate '{SplitTarget}', which is split from '{CounterpartyModule.Bank}': a counterparty is never " +
            "seeded from another aggregate. Fix: declare an aggregate that is not a split target (slice 028 FR-001).");
    }

    [Fact]
    public void A_resolver_of_another_request_type_is_one_line()
    {
        var registration = new CommandRegistration<GiveRequest, GiveResult>(GiveHandler.Descriptor, typeof(GiveHandler), null, typeof(WrongResolver));

        Validate(registration).ShouldHaveSingleItem().ShouldBe(
            $"{Prefix} has counterparty resolver {typeof(WrongResolver).FullName}, which does not implement ICounterpartyResolver<GiveRequest> as " +
            "a non-abstract class. Fix: register a class implementing ICounterpartyResolver<GiveRequest> (.WithCounterparty<T>(), slice 028 FR-002).");
    }

    [Fact]
    public void A_resolver_taking_a_store_is_one_line()
    {
        var registration = Command.Define<GiveRequest, GiveResult>(GiveHandler.Descriptor).HandledBy<GiveHandler>().WithCounterparty<StoreResolver>();

        Validate(registration).ShouldHaveSingleItem().ShouldBe(
            $"{Prefix} counterparty resolver StoreResolver takes ITransactionalDocumentStore 'store': a counterparty is named from the request " +
            "only, before the transaction. Fix: inject only services that never reach the store (slice 028 FR-002).");
    }

    private const string SplitTarget = "cp_split";

    private static CommandDescriptor Descriptor(IReadOnlyList<string>? touches = null, IReadOnlyList<string>? counterparty = null) =>
        new(GiveHandler.Operation, touches ?? [CounterpartyModule.Purse], maxClaimMarkers: 1, counterpartyTouches: counterparty);

    private static CommandRegistration Give(CommandDescriptor descriptor) =>
        Command.Define<GiveRequest, GiveResult>(descriptor).HandledBy<GiveHandler>().WithCounterparty<GiveCounterparty>();

    private static IReadOnlyList<string> Validate(CommandRegistration registration) => Registry(registration).Validate(Options, null);

    private static ModuleRegistry Registry(CommandRegistration registration)
    {
        var registry = new ModuleRegistry();
        registry.Add(TestModules.Identity(), serviceOnly: false);
        registry.Add(CounterpartyModule.Create(registration), serviceOnly: false);
        return registry;
    }

    private static DescriptorModule SplitModule() => new(new ModuleDescriptor
    {
        Name = "cpsplit",
        DependsOn = ["cp"],
        Aggregates =
        [
            new PlayerAggregateDescriptor<CpState>(SplitTarget, 1, clientVisible: true, () => new CpState())
            {
                SplitFrom = new AggregateSplit(CounterpartyModule.Bank, 1, _ => null),
            },
        ],
    });

    private sealed class OtherGiveHandler : ICommandHandler<GiveRequest, GiveResult>
    {
        public ValueTask<CommandOutcome<GiveResult>> HandleAsync(GiveRequest request, ICommandContext context) =>
            ValueTask.FromResult(CommandOutcome<GiveResult>.Ok(new GiveResult(0, null, null)));
    }

    private sealed class GiveScope : ICommandScopeResolver<GiveRequest>
    {
        public CommandScope Resolve(GiveRequest request, GameServer.Config.IGameConfig config) => new([CounterpartyModule.Purse], []);
    }

    private sealed class WrongResolver : ICounterpartyResolver<string>
    {
        public string? Resolve(string request) => null;
    }

    private sealed class StoreResolver(ITransactionalDocumentStore store) : ICounterpartyResolver<GiveRequest>
    {
        public string? Resolve(GiveRequest request) => store is null ? null : request.To;
    }

    /// <summary>A context implementing only the required members: the counterparty members are the interface defaults.</summary>
    private sealed class MinimalContext : ICommandContext
    {
        public const string PlayerId = "p_me";

        public List<string> Added { get; } = [];

        public ICommandContext AsInterface => this;

        public ActorContext Actor { get; } = RunnerHarness.Player(PlayerId);

        public DateTimeOffset Now => DateTimeOffset.UnixEpoch;

        public string ConfigVersion => "v";

        public GameServer.Config.IGameConfig Config => throw new NotSupportedException();

        public TState Get<TState>(string aggregateId)
            where TState : class => throw new NotSupportedException();

        public void Set<TState>(string aggregateId, TState state)
            where TState : class => throw new NotSupportedException();

        public ValueTask<bool> TryClaimAsync(string collection, string claimKey) => throw new NotSupportedException();

        public void AddOutbox(string kind, object payload) => Added.Add(kind);

        public string NewId(string purpose) => purpose;

        public long NewSeed(string purpose) => 0;
    }
}
