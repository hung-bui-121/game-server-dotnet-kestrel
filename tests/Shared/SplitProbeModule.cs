using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Queries;

namespace GameServer.Tests.Shared;

// Slice 026 split fixture (tasks T003, T012): aggregate `stats` (code v3) lost `badges` and `streak` at its 2→3 upgrader; both are split
// targets of `stats` v2 (SplitFrom). Business half only (Core types): the web tests add routes and wire mappers around SplitProbe.Describe().
// Internal: Platform.Tests links this file and is referenced by test projects that link every tests/Shared file too.

/// <summary>
/// <c>stats</c> at v3. v1 = <c>{level, xp, badges: [string], streakDays}</c>; v2 = <c>{level, xp, badges, streak: {days, best}}</c>; v3 drops
/// <c>badges</c> and <c>streak</c> (moved to the split targets).
/// </summary>
internal sealed record SplitStatsState
{
    public int Level { get; init; }

    public long Xp { get; init; }
}

/// <summary><c>badges</c> v1, split from <c>stats</c> v2 (<c>items</c> = the v2 <c>badges</c> list).</summary>
internal sealed record SplitBadgesState
{
    public List<string> Items { get; init; } = [];
}

/// <summary><c>streak</c> v2 (<c>{current, best}</c>); v1 = <c>{days, best}</c>, the state the split from <c>stats</c> v2 builds.</summary>
internal sealed record SplitStreakState
{
    public int Current { get; init; }

    public int Best { get; init; }
}

/// <summary>A plain aggregate the read-only command touches (Touches needs at least one id).</summary>
internal sealed record SplitNoteState
{
    public string Text { get; init; } = string.Empty;
}

internal sealed record SplitStatsRequest(long Xp);

internal sealed record SplitBadgeRequest(string Badge);

internal sealed record SplitBothRequest(long Xp, string Badge);

internal sealed record SplitEmpty;

/// <summary>Query request: the player whose <c>badges</c> are read.</summary>
internal sealed record SplitTargetQuery(string PlayerId);

internal sealed record SplitCountResult(int Badges, int StreakBest);

internal static class SplitProbe
{
    public const string ModuleName = "test.split_probe";
    public const string Stats = "stats";
    public const string Badges = "badges";
    public const string Streak = "streak";
    public const string Note = "split_note";

    /// <summary>The last <c>stats</c> version that still holds <c>badges</c> and <c>streak</c>.</summary>
    public const int SourceSchemaVersion = 2;

    /// <summary>Query answer when a read player is unavailable (business code, HTTP 200).</summary>
    public static readonly ErrorCode Unavailable = new(21201, "TEST_SPLIT_UNAVAILABLE", 200, false, "A read player is unavailable.");

    public static ErrorCodeSet Errors { get; } = new(21200, 21299, Unavailable);

    public static PlayerAggregateDescriptor<SplitStatsState> StatsDescriptor { get; } =
        new(Stats, 3, clientVisible: true, () => new SplitStatsState(), [new DelegateAggregateUpgrader(1, StatsV1ToV2), new DelegateAggregateUpgrader(2, StatsV2ToV3)]);

    public static PlayerAggregateDescriptor<SplitBadgesState> BadgesDescriptor { get; } = new(Badges, 1, clientVisible: true, () => new SplitBadgesState())
    {
        SplitFrom = new AggregateSplit(Stats, SourceSchemaVersion, BadgesFromStatsV2),
    };

    public static PlayerAggregateDescriptor<SplitStreakState> StreakDescriptor { get; } =
        new(Streak, 2, clientVisible: true, () => new SplitStreakState(), [new DelegateAggregateUpgrader(1, StreakV1ToV2)])
        {
            SplitFrom = new AggregateSplit(Stats, SourceSchemaVersion, StreakFromStatsV2, initialSchemaVersion: 1),
        };

    public static PlayerAggregateDescriptor<SplitNoteState> NoteDescriptor { get; } = new(Note, 1, clientVisible: false, () => new SplitNoteState());

    /// <summary>The module: the four aggregates, the commands of every Touches combination and the query reading <c>badges</c>.</summary>
    public static ModuleDescriptor Describe(IReadOnlyList<PlayerAggregateDescriptor>? aggregates = null) => new()
    {
        Name = ModuleName,
        DependsOn = ["identity"],
        Aggregates = aggregates ?? [StatsDescriptor, BadgesDescriptor, StreakDescriptor, NoteDescriptor],
        ErrorCodes = Errors,
        Commands =
        [
            Command.Define<SplitStatsRequest, SplitCountResult>(SplitStatsHandler.Descriptor).HandledBy<SplitStatsHandler>(),
            Command.Define<SplitBadgeRequest, SplitCountResult>(SplitBadgesHandler.Descriptor).HandledBy<SplitBadgesHandler>(),
            Command.Define<SplitEmpty, SplitCountResult>(SplitBadgesReadHandler.Descriptor).HandledBy<SplitBadgesReadHandler>(),
            Command.Define<SplitBothRequest, SplitCountResult>(SplitBothHandler.Descriptor).HandledBy<SplitBothHandler>(),
            Command.Define<SplitEmpty, SplitCountResult>(SplitStatsNoopHandler.Descriptor).HandledBy<SplitStatsNoopHandler>(),
            Command.Define<SplitEmpty, SplitCountResult>(SplitTargetsNoopHandler.Descriptor).HandledBy<SplitTargetsNoopHandler>(),
        ],
        Queries = [Query.Define<SplitTargetQuery, SplitCountResult>(SplitBadgesQueryHandler.Descriptor).HandledBy<SplitBadgesQueryHandler>()],
    };

    /// <summary>A v1 <c>stats</c> state.</summary>
    public static JsonObject StatsV1(int level, long xp, string[] badges, int streakDays) => new()
    {
        ["level"] = level,
        ["xp"] = xp,
        ["badges"] = new JsonArray(badges.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray()),
        ["streakDays"] = streakDays,
    };

    /// <summary>A v2 <c>stats</c> state.</summary>
    public static JsonObject StatsV2(int level, long xp, string[] badges, int days, int best) => new()
    {
        ["level"] = level,
        ["xp"] = xp,
        ["badges"] = new JsonArray(badges.Select(b => (JsonNode?)JsonValue.Create(b)).ToArray()),
        ["streak"] = new JsonObject { ["days"] = days, ["best"] = best },
    };

    /// <summary>The split function of <c>badges</c>: the v2 <c>badges</c> list, null (the default) when the player had none.</summary>
    public static JsonObject? BadgesFromStatsV2(JsonObject stats) =>
        stats["badges"] is JsonArray { Count: > 0 } badges ? new JsonObject { ["items"] = badges.DeepClone() } : null;

    /// <summary>The split function of <c>streak</c>: <c>streak</c> v1 (<c>{days, best}</c>) from the v2 <c>streak</c> block.</summary>
    public static JsonObject? StreakFromStatsV2(JsonObject stats) =>
        stats["streak"] is JsonObject streak ? new JsonObject { ["days"] = streak["days"]?.DeepClone(), ["best"] = streak["best"]?.DeepClone() } : null;

    private static JsonObject StatsV1ToV2(JsonObject state)
    {
        var days = state["streakDays"]?.GetValue<int>() ?? 0;
        state.Remove("streakDays");
        state["streak"] = new JsonObject { ["days"] = days, ["best"] = days };
        return state;
    }

    private static JsonObject StatsV2ToV3(JsonObject state)
    {
        state.Remove("badges");
        state.Remove("streak");
        return state;
    }

    private static JsonObject StreakV1ToV2(JsonObject state)
    {
        var days = state["days"]?.DeepClone();
        state.Remove("days");
        state["current"] = days;
        return state;
    }

    internal static SplitCountResult Count(ICommandContext context, SplitBadgesState? badges = null) =>
        new((badges ?? context.Get<SplitBadgesState>(Badges)).Items.Count, 0);
}

/// <summary><c>split.stats</c>: touches <c>stats</c> only and adds xp (0 = leaves it unchanged).</summary>
internal sealed class SplitStatsHandler : ICommandHandler<SplitStatsRequest, SplitCountResult>
{
    public static CommandDescriptor Descriptor { get; } = new("split.stats", [SplitProbe.Stats]);

    public ValueTask<CommandOutcome<SplitCountResult>> HandleAsync(SplitStatsRequest request, ICommandContext context)
    {
        var stats = context.Get<SplitStatsState>(SplitProbe.Stats);
        context.Set(SplitProbe.Stats, stats with { Xp = stats.Xp + request.Xp });
        return ValueTask.FromResult(CommandOutcome<SplitCountResult>.Ok(new SplitCountResult(0, 0)));
    }
}

/// <summary><c>split.badges</c>: touches <c>badges</c> only and adds a badge.</summary>
internal sealed class SplitBadgesHandler : ICommandHandler<SplitBadgeRequest, SplitCountResult>
{
    public static CommandDescriptor Descriptor { get; } = new("split.badges", [SplitProbe.Badges]);

    public ValueTask<CommandOutcome<SplitCountResult>> HandleAsync(SplitBadgeRequest request, ICommandContext context)
    {
        var badges = context.Get<SplitBadgesState>(SplitProbe.Badges);
        var next = badges with { Items = [.. badges.Items, request.Badge] };
        context.Set(SplitProbe.Badges, next);
        return ValueTask.FromResult(CommandOutcome<SplitCountResult>.Ok(SplitProbe.Count(context, next)));
    }
}

/// <summary><c>split.badges_read</c>: reads <c>badges</c> (Reads), touches the unrelated <c>split_note</c> without changing it.</summary>
internal sealed class SplitBadgesReadHandler : ICommandHandler<SplitEmpty, SplitCountResult>
{
    public static CommandDescriptor Descriptor { get; } = new("split.badges_read", [SplitProbe.Note], reads: [SplitProbe.Badges]);

    public ValueTask<CommandOutcome<SplitCountResult>> HandleAsync(SplitEmpty request, ICommandContext context) =>
        ValueTask.FromResult(CommandOutcome<SplitCountResult>.Ok(SplitProbe.Count(context)));
}

/// <summary><c>split.both</c>: touches <c>stats</c> and <c>badges</c> and changes both.</summary>
internal sealed class SplitBothHandler : ICommandHandler<SplitBothRequest, SplitCountResult>
{
    public static CommandDescriptor Descriptor { get; } = new("split.both", [SplitProbe.Stats, SplitProbe.Badges]);

    public ValueTask<CommandOutcome<SplitCountResult>> HandleAsync(SplitBothRequest request, ICommandContext context)
    {
        var stats = context.Get<SplitStatsState>(SplitProbe.Stats);
        context.Set(SplitProbe.Stats, stats with { Xp = stats.Xp + request.Xp });
        var badges = context.Get<SplitBadgesState>(SplitProbe.Badges);
        var next = badges with { Items = [.. badges.Items, request.Badge] };
        context.Set(SplitProbe.Badges, next);
        return ValueTask.FromResult(CommandOutcome<SplitCountResult>.Ok(SplitProbe.Count(context, next)));
    }
}

/// <summary><c>split.stats_noop</c>: touches <c>stats</c> and sets nothing.</summary>
internal sealed class SplitStatsNoopHandler : ICommandHandler<SplitEmpty, SplitCountResult>
{
    public static CommandDescriptor Descriptor { get; } = new("split.stats_noop", [SplitProbe.Stats]);

    public ValueTask<CommandOutcome<SplitCountResult>> HandleAsync(SplitEmpty request, ICommandContext context) =>
        ValueTask.FromResult(CommandOutcome<SplitCountResult>.Ok(new SplitCountResult(0, 0)));
}

/// <summary><c>split.targets_noop</c>: touches <c>badges</c> and <c>streak</c> and sets nothing.</summary>
internal sealed class SplitTargetsNoopHandler : ICommandHandler<SplitEmpty, SplitCountResult>
{
    public static CommandDescriptor Descriptor { get; } = new("split.targets_noop", [SplitProbe.Badges, SplitProbe.Streak]);

    public ValueTask<CommandOutcome<SplitCountResult>> HandleAsync(SplitEmpty request, ICommandContext context)
    {
        var streak = context.Get<SplitStreakState>(SplitProbe.Streak);
        return ValueTask.FromResult(CommandOutcome<SplitCountResult>.Ok(new SplitCountResult(context.Get<SplitBadgesState>(SplitProbe.Badges).Items.Count, streak.Best)));
    }
}

/// <summary><c>split.badges_of</c>: any player's <c>badges</c> (own or another), and its <c>streak</c> best.</summary>
internal sealed class SplitBadgesQueryHandler : IQueryHandler<SplitTargetQuery, SplitCountResult>
{
    public static QueryDescriptor Descriptor { get; } = new("split.badges_of", [SplitProbe.Badges, SplitProbe.Streak], QueryTarget.AnyPlayer);

    public async ValueTask<QueryOutcome<SplitCountResult>> HandleAsync(IQueryContext context, SplitTargetQuery request, CancellationToken cancellationToken)
    {
        var target = request.PlayerId;
        var badges = await context.ReadAsync<SplitBadgesState>(target, SplitProbe.Badges, cancellationToken);
        var streak = await context.ReadAsync<SplitStreakState>(target, SplitProbe.Streak, cancellationToken);
        return badges.IsAvailable && streak.IsAvailable
            ? QueryOutcome<SplitCountResult>.Ok(new SplitCountResult(badges.State.Items.Count, streak.State.Best))
            : QueryOutcome<SplitCountResult>.Reject(SplitProbe.Unavailable);
    }
}
