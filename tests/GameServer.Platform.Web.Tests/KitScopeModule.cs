using GameServer.Aggregates;
using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Modules;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.Platform.Web.Tests;

/// <summary>Request of <c>kitscope.pack</c>: the pack's coins, and its gems when it has some (then it also touches <c>kitscope_gems</c>).</summary>
public sealed record KitPack(long Coins, long Gems = 0);

public sealed record KitPackState
{
    public long Amount { get; init; }
}

/// <summary>
/// Module of the slice 024 kit tests (T020, T021): <c>kitscope.pack</c> with the bound Touches <c>kitscope_coins</c>,
/// <c>kitscope_gems</c>, Reads <c>kitscope_level</c>, scoped by <see cref="KitPackScope"/> (a coin-only pack does not load the gems).
/// No route: tests run it through the runner.
/// </summary>
public sealed class KitScopeModule : IGameModule
{
    public const string Operation = "kitscope.pack";
    public const string Coins = "kitscope_coins";
    public const string Gems = "kitscope_gems";
    public const string Level = "kitscope_level";

    public static readonly AnalyticsEventType Opened = new("kitscope_opened", 1, "openedTime");

    public static CommandDescriptor Bound { get; } = new(Operation, touches: [Coins, Gems], reads: [Level]);

    public ModuleDescriptor Describe() => new()
    {
        Name = "kitscope",
        Aggregates =
        [
            new PlayerAggregateDescriptor<KitPackState>(Coins, 1, clientVisible: false, () => new KitPackState()),
            new PlayerAggregateDescriptor<KitPackState>(Gems, 1, clientVisible: false, () => new KitPackState()),
            new PlayerAggregateDescriptor<KitPackState>(Level, 1, clientVisible: false, () => new KitPackState { Amount = 2 }),
        ],
        Commands = [Command.Define<KitPack, long>(Bound).HandledBy<KitPackHandler>().ScopedBy<KitPackScope>()],
    };

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
    }
}

/// <summary>Coins (and gems) times the player's level; one analytics entry.</summary>
public sealed class KitPackHandler : ICommandHandler<KitPack, long>
{
    public ValueTask<CommandOutcome<long>> HandleAsync(KitPack request, ICommandContext context)
    {
        var level = context.Get<KitPackState>(KitScopeModule.Level).Amount;
        var coins = context.Get<KitPackState>(KitScopeModule.Coins);
        context.Set(KitScopeModule.Coins, coins with { Amount = coins.Amount + (request.Coins * level) });
        if (request.Gems > 0)
        {
            var gems = context.Get<KitPackState>(KitScopeModule.Gems);
            context.Set(KitScopeModule.Gems, gems with { Amount = gems.Amount + (request.Gems * level) });
        }

        context.AddAnalyticsEvent(KitScopeModule.Opened, new { coins = request.Coins, gems = request.Gems });
        return ValueTask.FromResult(CommandOutcome<long>.Ok(level));
    }
}

/// <summary>A coin-only pack touches the coins; a pack with gems touches both; both read the level.</summary>
public sealed class KitPackScope : ICommandScopeResolver<KitPack>
{
    public CommandScope Resolve(KitPack request, IGameConfig config) =>
        request.Gems > 0
            ? new CommandScope([KitScopeModule.Gems, KitScopeModule.Coins], [KitScopeModule.Level])
            : new CommandScope([KitScopeModule.Coins], [KitScopeModule.Level]);
}
