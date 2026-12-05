using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T015 (FR-016): the kit double's counterparty — <c>WithCounterparty</c>, <c>SeedCounterparty</c>, <c>WrittenCounterparty</c>,
/// <c>ReassignedClaims</c>, entries' <c>PlayerId</c> — enforces the runner's rules with the runner's messages, and a handler run on the
/// double and on a host writes, reassigns and measures the same.
/// </summary>
public sealed class CommandContextDoubleCounterpartyTests
{
    private const string Actor = "p_kit_actor";
    private const string Other = "p_kit_other";
    private const string RequestId = "00000000-0000-4000-8000-000000000280";

    [Fact]
    public async Task A_seeded_counterparty_is_read_and_written_and_the_entry_for_it_names_it()
    {
        var context = Gift().AsPlayer(Actor).WithCounterparty(Other).SeedCounterparty(KitGiftModule.Bank, new KitCoins { Value = 5 });

        var outcome = await new KitGiftHandler().HandleAsync(new KitGift(Other, 2), context);

        outcome.IsOk.ShouldBeTrue();
        context.CounterpartyPlayerId.ShouldBe(Other);
        context.WrittenCounterparty<KitCoins>(KitGiftModule.Bank)!.Value.ShouldBe(7);
        context.Written<KitCoins>(KitGiftModule.Purse)!.Value.ShouldBe(-2);
        context.Outbox.Select(e => e.PlayerId).ShouldBe([null, Other]);
        context.PreviewCommit(outcome).Aggregates.Select(a => a.AggregateId).ShouldBe([KitGiftModule.Purse, KitGiftModule.Bank]);
    }

    [Fact]
    public void An_unseeded_counterparty_document_reads_null_and_may_not_be_written_with_the_runners_message()
    {
        var context = Gift().AsPlayer(Actor).WithCounterparty(Other);

        context.GetCounterparty<KitCoins>(KitGiftModule.Bank).ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => context.SetCounterparty(KitGiftModule.Bank, new KitCoins { Value = 1 }))
            .Message.ShouldContain("never creates another player's data");
        Should.Throw<InvalidOperationException>(() => context.GetCounterparty<KitCoins>(KitGiftModule.Purse))
            .Message.ShouldBe("Command 'kit.gift' accessed counterparty aggregate 'kit_purse' which is not declared in CounterpartyTouches (DAT-11).");
    }

    [Fact]
    public async Task A_reassign_follows_the_runners_owner_rules_and_is_recorded()
    {
        var context = Gift().AsPlayer(Actor).WithCounterparty(Other)
            .SeedClaim(KitGiftModule.Claims, "k1", Other)
            .SeedClaim(KitGiftModule.Claims, "k2", "p_third")
            .SeedClaim(KitGiftModule.Claims, "k4", Actor);

        (await context.ReassignClaimAsync(KitGiftModule.Claims, "k1", Other, Actor)).ShouldBe(ClaimReassignment.Reassigned);
        (await context.ReassignClaimAsync(KitGiftModule.Claims, "k2", Other, Actor)).ShouldBe(ClaimReassignment.OtherOwner);
        (await context.ReassignClaimAsync(KitGiftModule.Claims, "k4", Other, Actor)).ShouldBe(ClaimReassignment.AlreadyNewOwner);

        context.ReassignedClaims.ShouldBe([new RecordedReassignment(KitGiftModule.Claims, "k1", Other, Actor)]);
        (await Should.ThrowAsync<InvalidOperationException>(async () => await context.ReassignClaimAsync(KitGiftModule.Claims, "k3", "p_third", Actor)))
            .Message.ShouldContain("must be the actor's player and the counterparty");
    }

    [Fact]
    public void Without_a_counterparty_the_double_runs_like_a_null_resolver_answer_and_refuses_misuse()
    {
        var context = Gift().AsPlayer(Actor);

        context.CounterpartyPlayerId.ShouldBeNull();
        Should.Throw<InvalidOperationException>(() => context.GetCounterparty<KitCoins>(KitGiftModule.Bank)).Message.ShouldContain("without a counterparty");
        Should.Throw<InvalidOperationException>(() => context.AddOutbox("analytics", new { }, Other)).Message.ShouldContain("neither the actor's player");
        Should.Throw<ArgumentException>(() => Gift().SeedCounterparty(KitGiftModule.Purse, new KitCoins())).Message.ShouldContain("not declared in counterpartyTouches");
        Should.Throw<InvalidOperationException>(() => Gift().AsPlayer(Actor).WithCounterparty(Actor).GetCounterparty<KitCoins>(KitGiftModule.Bank))
            .Message.ShouldContain("is the actor's own player");
    }

    [Fact]
    public async Task A_handler_writes_reassigns_and_measures_the_same_on_the_double_and_on_a_host()
    {
        await using var host = await SampleTestHost.StartAsync(
            modules: b => b.AddModule<IdentityModule>().AddModule(new KitGiftModule()),
            settings: s => s["GameServer:Outbox:InlineRelayEnabled"] = "false");
        var runner = host.Services.GetRequiredService<ICommandRunner>();
        (await runner.ExecuteAsync(Invocation(KitGiftModule.DepositOperation, Other, new KitDeposit(5, "k1"), Guid.NewGuid().ToString("D")), CancellationToken.None))
            .Code.Name.ShouldBe("OK");
        var request = new KitGift(Other, 2, Reassign: true);

        var execution = await runner.ExecuteAsync(Invocation(KitGiftModule.Operation, Actor, request, RequestId), CancellationToken.None);

        var key = ReceiptDocument.KeyFor(execution.ReceiptId!);
        var json = host.Store.Peek(key).ShouldNotBeNull();
        var receipt = ReceiptDocument.FromJson(key, json);
        var options = host.Services.GetRequiredService<GameServerOptions>();
        var context = Gift()
            .WithActor(new ActorContext(Actor, ActorType.Player, Actor, options.GameId, options.EnvironmentId, new HashSet<string>(), receipt.EffectiveCorrelationId))
            .WithRequestId(RequestId)
            .WithReceiptId(receipt.ReceiptId)
            .WithConfig(host.Services.GetRequiredService<IGameConfig>())
            .At(receipt.CommittedAt)
            .WithCounterparty(Other)
            .SeedCounterparty(KitGiftModule.Bank, new KitCoins { Value = 5 })
            .SeedClaim(KitGiftModule.Claims, "k1", Other);
        var registration = host.Services.GetRequiredService<ModuleRegistry>().GetCommand(KitGiftModule.Operation);
        var outcome = await registration.InvokeAsync(new KitGiftHandler(), request, context);
        var preview = context.PreviewCommit(outcome, _ => [1]);

        preview.ReceiptBytes.ShouldBe(ReceiptDocument.SizeOf(json), "0 bytes difference");
        context.WrittenCounterparty<KitCoins>(KitGiftModule.Bank)!.Value.ShouldBe(
            host.Store.Peek(new DocumentKey("pa_" + KitGiftModule.Bank, Other))!["state"]!["value"]!.GetValue<long>());
        context.ReassignedClaims.ShouldHaveSingleItem().Key.ShouldBe("k1");
        host.Store.Peek(new DocumentKey(KitGiftModule.Claims, "k1"))!["playerId"]!.GetValue<string>().ShouldBe(Actor);
    }

    private static CommandContextDouble Gift() => CommandContextDouble.Create(KitGiftModule.Operation, new KitGiftModule());

    private static CommandInvocation Invocation(string operation, string playerId, object request, string requestId) =>
        new(operation, new ActorContext(playerId, ActorType.Player, playerId, "test", "test", new HashSet<string>(), "corr-" + playerId), requestId, new string('a', 64), request, _ => [1]);
}

public sealed record KitGift(string To, long Amount, bool Reassign = false);

public sealed record KitDeposit(long Amount, string Claim);

public sealed record KitCoins
{
    public long Value { get; init; }
}

public sealed class KitGiftResolver : ICounterpartyResolver<KitGift>
{
    public string? Resolve(KitGift request) => request.To;
}

public sealed class KitGiftHandler : ICommandHandler<KitGift, object>
{
    public static AnalyticsEventType Event { get; } = new("kit_gift", 1, "eventTime");

    public async ValueTask<CommandOutcome<object>> HandleAsync(KitGift request, ICommandContext context)
    {
        var other = context.CounterpartyPlayerId!;
        var bank = context.GetCounterparty<KitCoins>(KitGiftModule.Bank)!;
        if (request.Reassign)
        {
            await context.ReassignClaimAsync(KitGiftModule.Claims, "k1", other, context.Actor.PlayerId!);
        }

        var purse = context.Get<KitCoins>(KitGiftModule.Purse);
        context.Set(KitGiftModule.Purse, purse with { Value = purse.Value - request.Amount });
        context.SetCounterparty(KitGiftModule.Bank, bank with { Value = bank.Value + request.Amount });
        context.AddAnalyticsEvent(Event, new { amount = request.Amount });
        context.AddAnalyticsEvent(Event, new { amount = request.Amount }, forPlayerId: other);
        return CommandOutcome<object>.Ok(new object());
    }
}

public sealed class KitDepositHandler : ICommandHandler<KitDeposit, object>
{
    public async ValueTask<CommandOutcome<object>> HandleAsync(KitDeposit request, ICommandContext context)
    {
        await context.TryClaimAsync(KitGiftModule.Claims, request.Claim);
        context.Set(KitGiftModule.Bank, new KitCoins { Value = request.Amount });
        return CommandOutcome<object>.Ok(new object());
    }
}

/// <summary>The counterparty command of the kit double tests: a gift from the actor's purse to the counterparty's bank.</summary>
public sealed class KitGiftModule : IGameModule
{
    public const string Operation = "kit.gift";
    public const string DepositOperation = "kit.deposit";
    public const string Purse = "kit_purse";
    public const string Bank = "kit_bank";
    public const string Claims = "kit_claims";

    public ModuleDescriptor Describe() => new()
    {
        Name = "kit",
        DependsOn = ["identity"],
        Aggregates =
        [
            new PlayerAggregateDescriptor<KitCoins>(Purse, 1, clientVisible: false, () => new KitCoins()),
            new PlayerAggregateDescriptor<KitCoins>(Bank, 1, clientVisible: false, () => new KitCoins()),
        ],
        Commands =
        [
            Command.Define<KitGift, object>(new CommandDescriptor(Operation, [Purse], maxClaimMarkers: 2, counterpartyTouches: [Bank]))
                .HandledBy<KitGiftHandler>()
                .WithCounterparty<KitGiftResolver>(),
            Command.Define<KitDeposit, object>(new CommandDescriptor(DepositOperation, [Bank], maxClaimMarkers: 1)).HandledBy<KitDepositHandler>(),
        ],
        Collections = [new CollectionSpec(Claims, Deletion: DeletionTreatment.Anonymize)],
    };

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
    }
}
