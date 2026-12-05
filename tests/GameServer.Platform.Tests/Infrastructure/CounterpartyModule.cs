using GameServer.Aggregates;
using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Tests.Infrastructure;

/// <summary>
/// What a <see cref="GiveHandler"/> run does (slice 028 tests): the counterparty, the actions on it and the claim operations. Plain
/// strings keep the request JSON stable (the body hash of a replay).
/// </summary>
/// <param name="To">The counterparty the resolver names; <c>throw</c> makes it throw, <c>game</c> throw a GameServerException, <c>none</c> answer null.</param>
/// <param name="Amount">Moved from the actor's <c>cp_purse</c> to the counterparty's <c>cp_bank</c>.</param>
/// <param name="Mode">
/// <c>give</c> (default), <c>get-only</c>, <c>set-missing</c>, <c>set-undeclared</c>, <c>reassign</c>, <c>reassign-third</c>,
/// <c>claim-reassign</c>, <c>outbox-other</c>, <c>events</c>.
/// </param>
public sealed record GiveRequest(string To, long Amount, string Mode = "give", string Claim = "c1");

public sealed record GiveResult(long CounterpartyBank, string? Seen, string? Reassignment);

public sealed record CpState
{
    public long Value { get; init; }
}

/// <summary>Names <see cref="GiveRequest.To"/> as the counterparty; counts its calls.</summary>
public sealed class GiveCounterparty : ICounterpartyResolver<GiveRequest>
{
    private static int _calls;

    public static int Calls => Volatile.Read(ref _calls);

    public static void Reset() => Interlocked.Exchange(ref _calls, 0);

    public string? Resolve(GiveRequest request)
    {
        Interlocked.Increment(ref _calls);
        return request.To switch
        {
            "none" => null,
            "throw" => throw new FormatException("resolver bug"),
            "game" => throw new GameServerException(CoreErrorCodes.BadRequest, "Bad counterparty."),
            _ => request.To,
        };
    }
}

/// <summary>The counterparty command of the slice 028 runner tests.</summary>
public sealed class GiveHandler : ICommandHandler<GiveRequest, GiveResult>
{
    public const string Operation = "cp.give";

    public static AnalyticsEventType Event { get; } = new("cp_given", 1, "eventTime");

    public static CommandDescriptor Descriptor { get; } = new(
        Operation,
        touches: [CounterpartyModule.Purse],
        reads: [CounterpartyModule.Note],
        maxClaimMarkers: 1,
        counterpartyTouches: [CounterpartyModule.Bank]);

    public async ValueTask<CommandOutcome<GiveResult>> HandleAsync(GiveRequest request, ICommandContext context)
    {
        var other = context.CounterpartyPlayerId;
        var bank = other is null ? null : context.GetCounterparty<CpState>(CounterpartyModule.Bank);
        string? reassignment = null;
        switch (request.Mode)
        {
            case "get-only":
                return CommandOutcome<GiveResult>.Ok(new GiveResult(bank?.Value ?? -1, other, null));
            case "set-missing":
                context.SetCounterparty(CounterpartyModule.Bank, new CpState { Value = request.Amount });
                break;
            case "set-undeclared":
                context.SetCounterparty(CounterpartyModule.Note, new CpState { Value = 1 });
                break;
            case "reassign":
                reassignment = (await context.ReassignClaimAsync(CounterpartyModule.Claims, request.Claim, other!, context.Actor.PlayerId!)).ToString();
                break;
            case "reassign-third":
                await context.ReassignClaimAsync(CounterpartyModule.Claims, request.Claim, "p_third", context.Actor.PlayerId!);
                break;
            case "claim-reassign":
                await context.TryClaimAsync(CounterpartyModule.Claims, request.Claim);
                await context.ReassignClaimAsync(CounterpartyModule.Claims, request.Claim, other!, context.Actor.PlayerId!);
                break;
            case "claim-then-reassign":
                // A reassign counts toward MaxClaimMarkers (1) like an insert.
                await context.TryClaimAsync(CounterpartyModule.Claims, request.Claim);
                await context.ReassignClaimAsync(CounterpartyModule.Claims, request.Claim + "-moved", other!, context.Actor.PlayerId!);
                break;
            case "outbox-other":
                context.AddAnalyticsEvent(Event, new { amount = request.Amount }, forPlayerId: "p_third");
                break;
        }

        if (bank is not null && request.Mode is "give" or "events" or "reassign")
        {
            var purse = context.Get<CpState>(CounterpartyModule.Purse);
            context.Set(CounterpartyModule.Purse, purse with { Value = purse.Value - request.Amount });
            context.SetCounterparty(CounterpartyModule.Bank, bank with { Value = bank.Value + request.Amount });
            bank = context.GetCounterparty<CpState>(CounterpartyModule.Bank);
        }

        if (request.Mode == "events")
        {
            context.AddAnalyticsEvent(Event, new { amount = request.Amount, role = "giver" });
            context.AddAnalyticsEvent(Event, new { amount = request.Amount, role = "receiver" }, forPlayerId: other!);
        }

        return CommandOutcome<GiveResult>.Ok(new GiveResult(bank?.Value ?? -1, other, reassignment));
    }
}

public sealed record DepositRequest(long Amount, string? Claim = null);

/// <summary>A player's own command on its bank (and a claim it holds): the counterparty's documents exist only through it.</summary>
public sealed class DepositHandler : ICommandHandler<DepositRequest, GiveResult>
{
    public const string Operation = "cp.deposit";

    public static CommandDescriptor Descriptor { get; } =
        new(Operation, touches: [CounterpartyModule.Bank, CounterpartyModule.Purse], maxClaimMarkers: 1);

    public async ValueTask<CommandOutcome<GiveResult>> HandleAsync(DepositRequest request, ICommandContext context)
    {
        if (request.Claim is { } claim)
        {
            await context.TryClaimAsync(CounterpartyModule.Claims, claim, new Dictionary<string, string> { ["kept"] = "yes" });
        }

        var bank = context.Get<CpState>(CounterpartyModule.Bank);
        context.Set(CounterpartyModule.Bank, bank with { Value = bank.Value + request.Amount });
        var purse = context.Get<CpState>(CounterpartyModule.Purse);
        context.Set(CounterpartyModule.Purse, purse with { Value = purse.Value + 100 });
        return CommandOutcome<GiveResult>.Ok(new GiveResult(bank.Value + request.Amount, null, null));
    }
}

public static class CounterpartyModule
{
    public const string Purse = "cp_purse";
    public const string Bank = "cp_bank";
    public const string Note = "cp_note";
    public const string Claims = "cp_claims";

    public static CommandRegistration Give { get; } =
        Command.Define<GiveRequest, GiveResult>(GiveHandler.Descriptor).HandledBy<GiveHandler>().WithCounterparty<GiveCounterparty>();

    public static DescriptorModule Create(params CommandRegistration[] commands) => new(new ModuleDescriptor
    {
        Name = "cp",
        DependsOn = ["identity"],
        Aggregates =
        [
            new PlayerAggregateDescriptor<CpState>(Purse, 1, clientVisible: true, () => new CpState()),
            new PlayerAggregateDescriptor<CpState>(Bank, 1, clientVisible: true, () => new CpState()),
            new PlayerAggregateDescriptor<CpState>(Note, 1, clientVisible: false, () => new CpState()),
        ],
        Commands = commands.Length == 0
            ? [Give, Command.Define<DepositRequest, GiveResult>(DepositHandler.Descriptor).HandledBy<DepositHandler>()]
            : commands,
        Collections = [new CollectionSpec(Claims, Deletion: DeletionTreatment.Anonymize)],
    });

    /// <summary>The key of a player's aggregate document.</summary>
    public static DocumentKey Key(string aggregateId, string playerId) => new("pa_" + aggregateId, playerId);
}
