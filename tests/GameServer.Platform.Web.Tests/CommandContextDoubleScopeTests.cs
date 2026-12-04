using GameServer.Actors;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Modules.Identity;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 024 T020, T021 (FR-015..FR-017, US5): the command-context double of a scoped command — <c>WithScope</c> and <c>WithScopeOf</c>
/// load only the scope, refuse a scope outside the bound with the runner's line, and <c>CheckCommit</c>/<c>PreviewCommit</c> and the
/// receipt measure follow the effective Touches; the receipt measures the same as the host's.
/// </summary>
public sealed class CommandContextDoubleScopeTests
{
    private const string RequestId = "6a0e2f6b-24aa-4d36-9c1f-0b2d9e7f0024";

    private static readonly CommandScope CoinsOnly = new([KitScopeModule.Coins], [KitScopeModule.Level]);

    private static CommandContextDouble Pack() => CommandContextDouble.Create(KitScopeModule.Operation, new KitScopeModule());

    [Fact]
    public async Task Without_a_scope_the_double_runs_on_the_bound()
    {
        var context = Pack();

        context.Descriptor.ShouldBeSameAs(context.BoundDescriptor);
        context.BoundDescriptor.ShouldBeSameAs(KitScopeModule.Bound);
        var outcome = await new KitPackHandler().HandleAsync(new KitPack(10, Gems: 1), context);

        context.PreviewCommit(outcome).Writes.Select(w => w.AggregateId).ShouldBe([KitScopeModule.Coins, KitScopeModule.Gems]);
    }

    [Fact]
    public void WithScope_loads_only_the_scope_and_names_the_scope_and_the_bound_outside_it()
    {
        var context = Pack().WithScope(CoinsOnly);

        context.Descriptor.Touches.ShouldBe([KitScopeModule.Coins]);
        context.Descriptor.Reads.ShouldBe([KitScopeModule.Level]);
        context.BoundDescriptor.ShouldBeSameAs(KitScopeModule.Bound);
        Should.Throw<InvalidOperationException>(() => context.Get<KitPackState>(KitScopeModule.Gems)).Message.ShouldBe(
            "Command 'kitscope.pack' accessed aggregate 'kitscope_gems' which is not declared in Touches or Reads (DAT-11). It is outside this " +
            "request's scope (Touches [kitscope_coins], Reads [kitscope_level]); the command's bound is Touches [kitscope_coins, kitscope_gems], " +
            "Reads [kitscope_level].");
        Should.Throw<InvalidOperationException>(() => context.Set(KitScopeModule.Level, new KitPackState())).Message.ShouldBe(
            "Command 'kitscope.pack' wrote aggregate 'kitscope_level' which is not declared in Touches (DAT-09). It is outside this request's " +
            "scope (Touches [kitscope_coins], Reads [kitscope_level]); the command's bound is Touches [kitscope_coins, kitscope_gems], " +
            "Reads [kitscope_level].");
    }

    [Fact]
    public void A_scope_outside_the_bound_throws_the_runners_line()
    {
        var ex = Should.Throw<InvalidOperationException>(() => Pack().WithScope(new CommandScope([KitScopeModule.Level], [])));

        CommandScopes.TryApply(KitScopeModule.Bound, new CommandScope([KitScopeModule.Level], []), out var problem).ShouldBeNull();
        ex.Message.ShouldBe(CommandScopes.Violation(KitScopeModule.Operation, typeof(KitPackScope), problem!));
        ex.Message.ShouldStartWith(
            $"Command kitscope.pack scope from {typeof(KitPackScope).FullName} is outside its declared bound: Touches 'kitscope_level' not in " +
            "the bound's Touches");
    }

    [Fact]
    public async Task WithScopeOf_resolves_at_freeze_and_the_commit_follows_the_effective_touches()
    {
        var context = Pack().Seed(KitScopeModule.Gems, new KitPackState { Amount = 5 }).WithScopeOf(new KitPackScope(), new KitPack(10));

        context.Descriptor.ShouldBeSameAs(context.BoundDescriptor, "resolved when the double freezes");
        var outcome = await new KitPackHandler().HandleAsync(new KitPack(10), context);

        context.Descriptor.Touches.ShouldBe([KitScopeModule.Coins]);
        var preview = context.PreviewCommit(outcome, _ => [1]);
        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        preview.Aggregates.Select(a => a.AggregateId).ShouldBe([KitScopeModule.Coins]);
        context.CheckCommit(outcome).ShouldBeEmpty();
        Should.Throw<InvalidOperationException>(() => context.Get<KitPackState>(KitScopeModule.Gems), "a seed outside the scope is not loaded");
    }

    [Fact]
    public async Task WithScopeOf_uses_the_config_set_before_the_freeze()
    {
        var resolver = new ConfigRecordingScope();
        var config = TestGameConfig.Empty;
        var context = Pack().WithScopeOf(resolver, new KitPack(1)).WithConfig(config);

        await new KitPackHandler().HandleAsync(new KitPack(1), context);

        resolver.Seen.ShouldHaveSingleItem().ShouldBeSameAs(config);
    }

    [Fact]
    public async Task Reading_Scope_before_the_freeze_does_not_freeze_the_double()
    {
        // 024 review r2: a test may read Scope, then keep configuring the double.
        var unscoped = Pack();
        unscoped.Scope.ShouldBeNull();
        unscoped.WithConfig(TestGameConfig.Empty).Seed(KitScopeModule.Coins, new KitPackState { Amount = 1 });

        var scoped = Pack().WithScope(CoinsOnly);
        var scope = scoped.Scope.ShouldNotBeNull();
        scope.Touches.ShouldBe([KitScopeModule.Coins]);
        scope.Reads.ShouldBe([KitScopeModule.Level]);
        scoped.WithConfig(TestGameConfig.Empty).Seed(KitScopeModule.Coins, new KitPackState { Amount = 1 });

        await new KitPackHandler().HandleAsync(new KitPack(1), scoped);
        var frozen = scoped.Scope.ShouldNotBeNull();
        frozen.Touches.ShouldBe(scope.Touches, "the frozen double exposes the same scope");
        frozen.Reads.ShouldBe(scope.Reads);
    }

    [Fact]
    public void Reading_Scope_resolves_a_pending_WithScopeOf_and_freezes_the_double()
    {
        var resolver = new ConfigRecordingScope();
        var context = Pack().WithScopeOf(resolver, new KitPack(1));

        context.Scope.ShouldNotBeNull().Touches.ShouldBe([KitScopeModule.Coins]);

        resolver.Seen.ShouldHaveSingleItem();
        Should.Throw<InvalidOperationException>(() => context.WithConfig(TestGameConfig.Empty)).Message.ShouldContain("is already in use");
    }

    [Fact]
    public async Task A_scope_cannot_be_set_after_the_freeze_nor_for_an_account_initializer()
    {
        var context = Pack();
        await new KitPackHandler().HandleAsync(new KitPack(1), context);

        Should.Throw<InvalidOperationException>(() => context.WithScope(CoinsOnly)).Message.ShouldContain("is already in use");
        Should.Throw<InvalidOperationException>(
                () => CommandContextDouble.ForAccountInitializer(StartingStateModule.InitializerName, new StartingStateModule(), new GameServer.Modules.Economy.EconomyModule())
                    .WithScope(CoinsOnly))
            .Message.ShouldContain("has no request scope");
    }

    [Fact]
    public async Task A_scoped_command_receipt_measures_the_same_in_the_host_and_the_double()
    {
        await using var host = await SampleTestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule(new KitScopeModule()),
            settings: s => s["GameServer:Outbox:InlineRelayEnabled"] = "false");
        var request = new KitPack(7);
        var actor = new ActorContext("p-kitscope", ActorType.Player, "p-kitscope", "test", "test", new HashSet<string>(), "corr-kitscope");
        var execution = await host.Services.GetRequiredService<ICommandRunner>().ExecuteAsync(
            new CommandInvocation(KitScopeModule.Operation, actor, RequestId, new string('a', 64), request, _ => [1]),
            CancellationToken.None);
        var key = ReceiptDocument.KeyFor(execution.ReceiptId!);
        var json = host.Store.Peek(key).ShouldNotBeNull();
        json["schemaVersions"]!.AsObject().Select(p => p.Key).ShouldBe([KitScopeModule.Coins, KitScopeModule.Level], "the host loaded the scope");
        var receipt = ReceiptDocument.FromJson(key, json);
        var options = host.Services.GetRequiredService<GameServerOptions>();

        var context = Pack()
            .WithActor(new ActorContext(receipt.PlayerId, ActorType.Player, receipt.PlayerId, options.GameId, options.EnvironmentId, new HashSet<string>(), receipt.EffectiveCorrelationId))
            .WithRequestId(receipt.RequestId)
            .WithReceiptId(receipt.ReceiptId)
            .WithConfig(host.Services.GetRequiredService<IGameConfig>())
            .At(receipt.CommittedAt)
            .WithScopeOf(new KitPackScope(), request);
        var registration = host.Services.GetRequiredService<ModuleRegistry>().GetCommand(KitScopeModule.Operation);
        var outcome = await registration.InvokeAsync(new KitPackHandler(), request, context);
        var preview = context.PreviewCommit(outcome, _ => [1]);

        preview.ReceiptBytes.ShouldBe(ReceiptDocument.SizeOf(json), "0 bytes difference");
    }

    private sealed class ConfigRecordingScope : ICommandScopeResolver<KitPack>
    {
        public List<IGameConfig> Seen { get; } = [];

        public CommandScope Resolve(KitPack request, IGameConfig config)
        {
            Seen.Add(config);
            return CoinsOnly;
        }
    }
}
