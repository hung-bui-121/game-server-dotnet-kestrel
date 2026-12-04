using GameServer.Commands;
using GameServer.Modules;
using GameServer.Platform.Registry;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Registry;

/// <summary>Slice 024 T012 (FR-009, FR-010): startup lines of a command's scope resolver type.</summary>
public sealed class ScopeResolverValidationTests
{
    private static readonly GameServerOptions Options = new() { GameId = "test", EnvironmentId = "dev" };

    [Fact]
    public void A_valid_scope_resolver_adds_no_line()
    {
        Validate(ScopeModule.Registration).ShouldBeEmpty();
    }

    [Fact]
    public void A_resolver_of_another_request_type_is_one_line()
    {
        var registration = new CommandRegistration<ScopeRequest, ScopeResult>(ScopeModule.Bound, typeof(ScopeHandler), typeof(WrongRequestScope));

        Validate(registration).ShouldHaveSingleItem().ShouldBe(
            $"[module scope] command 'scope.run' is scoped by {typeof(WrongRequestScope).FullName}, which does not implement " +
            "ICommandScopeResolver<ScopeRequest> as a non-abstract class. Fix: scope the command with a class implementing " +
            "ICommandScopeResolver<ScopeRequest> (.ScopedBy<T>(), slice 024).");
    }

    [Fact]
    public void An_abstract_resolver_is_one_line()
    {
        var registration = new CommandRegistration<ScopeRequest, ScopeResult>(ScopeModule.Bound, typeof(ScopeHandler), typeof(AbstractScope));

        Validate(registration).ShouldHaveSingleItem().ShouldContain($"is scoped by {typeof(AbstractScope).FullName}, which does not implement");
    }

    [Fact]
    public void A_resolver_taking_a_store_is_one_line_per_refused_parameter()
    {
        var registration = Command.Define<ScopeRequest, ScopeResult>(ScopeModule.Bound).HandledBy<ScopeHandler>().ScopedBy<StoreScope>();

        Validate(registration).ShouldHaveSingleItem().ShouldBe(
            "[module scope] command 'scope.run' scope resolver StoreScope takes ITransactionalDocumentStore 'store': a scope is computed from " +
            "the request and the game config only, before the transaction. Fix: inject only services that never reach the store (slice 024 FR-009).");
    }

    [Fact]
    public void ReplaceHandler_keeps_the_scope_resolver_of_a_scoped_command()
    {
        var registry = Registry(ScopeModule.Registration);

        registry.ReplaceHandler(ScopeModule.Operation, typeof(ReplacementScopeHandler));

        registry.Validate(Options, null).ShouldBeEmpty();
        var replaced = registry.Commands[ScopeModule.Operation];
        replaced.HandlerType.ShouldBe(typeof(ReplacementScopeHandler));
        replaced.ScopeResolverType.ShouldBe(typeof(ScopeProbeResolver));
    }

    private static IReadOnlyList<string> Validate(CommandRegistration registration) => Registry(registration).Validate(Options, null);

    private static ModuleRegistry Registry(CommandRegistration registration)
    {
        var registry = new ModuleRegistry();
        registry.Add(TestModules.Identity(), serviceOnly: false);
        registry.Add(ScopeModule.Create(new ScopeCalls(), registration), serviceOnly: false);
        return registry;
    }

    private sealed class ReplacementScopeHandler : ICommandHandler<ScopeRequest, ScopeResult>
    {
        public ValueTask<CommandOutcome<ScopeResult>> HandleAsync(ScopeRequest request, ICommandContext context) =>
            ValueTask.FromResult(CommandOutcome<ScopeResult>.Ok(new ScopeResult(0)));
    }
}
