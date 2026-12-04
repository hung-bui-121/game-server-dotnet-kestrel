using GameServer.Commands;
using GameServer.Platform.Config;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>Slice 024 T010 (FR-001, FR-002): the scope resolver of a command registration.</summary>
public sealed class CommandScopeRegistrationTests
{
    private static readonly GameConfig Config = new("t", new Dictionary<string, byte[]>(), []);

    [Fact]
    public void ScopedBy_returns_a_new_registration_with_the_type_and_the_same_descriptor_and_handler()
    {
        var unscoped = Command.Define<ScopeRequest, ScopeResult>(ScopeModule.Bound).HandledBy<ScopeHandler>();

        var scoped = unscoped.ScopedBy<ScopeProbeResolver>();

        scoped.ShouldNotBeSameAs(unscoped);
        scoped.ScopeResolverType.ShouldBe(typeof(ScopeProbeResolver));
        scoped.Descriptor.ShouldBeSameAs(ScopeModule.Bound);
        scoped.HandlerType.ShouldBe(typeof(ScopeHandler));
        unscoped.ScopeResolverType.ShouldBeNull();
    }

    [Fact]
    public void The_two_argument_constructor_registers_an_unscoped_command()
    {
        new CommandRegistration<ScopeRequest, ScopeResult>(ScopeModule.Bound, typeof(ScopeHandler)).ScopeResolverType.ShouldBeNull();
        new CommandRegistration<ScopeRequest, ScopeResult>(ScopeModule.Bound, typeof(ScopeHandler), null).ScopeResolverType.ShouldBeNull();
    }

    [Fact]
    public void WithHandler_keeps_the_scope_resolver()
    {
        var replaced = ScopeModule.Registration.WithHandler(typeof(ScopeHandler));

        replaced.ScopeResolverType.ShouldBe(typeof(ScopeProbeResolver));
        replaced.Descriptor.ShouldBeSameAs(ScopeModule.Bound);
    }

    [Fact]
    public void The_constructor_does_not_validate_the_scope_type()
    {
        // FR-002: a wrong type is one startup line (FR-009), not an exception while the module describes itself.
        var registration = new CommandRegistration<ScopeRequest, ScopeResult>(ScopeModule.Bound, typeof(ScopeHandler), typeof(WrongRequestScope));

        registration.ScopeResolverType.ShouldBe(typeof(WrongRequestScope));
    }

    [Fact]
    public void ResolveScope_calls_the_resolver_with_the_typed_request()
    {
        var calls = new ScopeCalls();
        var request = ScopeModule.Request([ScopeModule.A], [ScopeModule.R]);

        var scope = ScopeModule.Registration.ResolveScope(new ScopeProbeResolver(calls), request, Config);

        scope.Touches.ShouldBe([ScopeModule.A]);
        scope.Reads.ShouldBe([ScopeModule.R]);
        calls.Count.ShouldBe(1);
    }

    [Fact]
    public void The_base_registration_cannot_resolve_a_scope()
    {
        var registration = new UntypedRegistration();

        Should.Throw<NotSupportedException>(() => registration.ResolveScope(new object(), new object(), Config))
            .Message.ShouldContain("'scope.run'");
    }

    private sealed class UntypedRegistration()
        : CommandRegistration(ScopeModule.Bound, typeof(ScopeRequest), typeof(ScopeResult), typeof(ScopeHandler))
    {
        public override ValueTask<ICommandOutcome> InvokeAsync(object handler, object request, ICommandContext context) =>
            throw new NotSupportedException();

        public override CommandRegistration WithHandler(Type handlerType) => this;
    }
}
