using GameServer.Actors;
using GameServer.Commands;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// 024 review N4: <see cref="ICommandContext.Scope"/> is the effective scope of a scoped command (the descriptor the context runs on, in
/// the bound's order) and null for an unscoped one, so a handler that plans again can compare its plan with the request's scope.
/// </summary>
public sealed class CommandContextScopeTests
{
    private static readonly ActorContext Actor = new("p_ctx", ActorType.Player, "p_ctx", "test", "dev", new HashSet<string>(), "corr");

    [Fact]
    public void An_unscoped_context_has_no_scope()
    {
        Create(ScopeModule.Bound, bound: null).Scope.ShouldBeNull();
        Create(ScopeModule.Bound, bound: ScopeModule.Bound).Scope.ShouldBeNull("the runner passes the registration's descriptor as both");
    }

    [Fact]
    public void A_scoped_context_exposes_the_effective_scope_in_bound_order()
    {
        var effective = CommandScopes.TryApply(ScopeModule.Bound, new CommandScope([ScopeModule.C, ScopeModule.A], [ScopeModule.S, ScopeModule.B]), out _)!;

        var scope = Create(effective, ScopeModule.Bound).Scope.ShouldNotBeNull();

        scope.Touches.ShouldBe([ScopeModule.A, ScopeModule.C]);
        scope.Reads.ShouldBe([ScopeModule.B, ScopeModule.S]);
    }

    [Fact]
    public void A_context_that_does_not_know_its_scope_answers_null_by_default()
    {
        ICommandContext context = new MinimalContext();

        context.Scope.ShouldBeNull();
    }

    // The scope is fixed at construction; the transaction and the config are not used by it.
    private static CommandContext Create(CommandDescriptor descriptor, CommandDescriptor? bound) =>
        new(Actor, DateTimeOffset.UnixEpoch, null!, new Dictionary<string, LoadedAggregate>(), descriptor, null!, "receipt-1", bound: bound);

    /// <summary>A hand-written context of a game: it implements no scope member and still compiles.</summary>
    private sealed class MinimalContext : ICommandContext
    {
        public ActorContext Actor => throw new NotSupportedException();

        public DateTimeOffset Now => DateTimeOffset.UnixEpoch;

        public string ConfigVersion => "test";

        public GameServer.Config.IGameConfig Config => throw new NotSupportedException();

        public TState Get<TState>(string aggregateId)
            where TState : class => throw new NotSupportedException();

        public void Set<TState>(string aggregateId, TState state)
            where TState : class => throw new NotSupportedException();

        public ValueTask<bool> TryClaimAsync(string collection, string claimKey) => throw new NotSupportedException();

        public void AddOutbox(string kind, object payload) => throw new NotSupportedException();

        public string NewId(string purpose) => throw new NotSupportedException();

        public long NewSeed(string purpose) => throw new NotSupportedException();
    }
}
