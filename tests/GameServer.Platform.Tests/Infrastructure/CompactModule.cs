using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Modules;

namespace GameServer.Platform.Tests.Infrastructure;

/// <summary>State of the compact test aggregates (slice 019 US4): a nullable string, a number, both kinds of time and a list.</summary>
public sealed record CompactState
{
    public string? Note { get; init; }

    public int Count { get; init; }

    public DateTimeOffset StartedAtUtc { get; init; }

    public DateTimeOffset? SeenAtUtc { get; init; }

    public IReadOnlyList<string> Tags { get; init; } = [];
}

public static class CompactAggregates
{
    /// <summary>Stored compact.</summary>
    public const string Compact = "compact";

    /// <summary>Same state type, stored standard (the v0.7.0 bytes, FR-033).</summary>
    public const string Standard = "compact_standard";

    public static PlayerAggregateDescriptor<CompactState> CompactDescriptor { get; } =
        new(Compact, 1, clientVisible: false, () => new CompactState()) { StateFormat = StateFormat.Compact };

    public static PlayerAggregateDescriptor<CompactState> StandardDescriptor { get; } = new(Standard, 1, clientVisible: false, () => new CompactState());

    public static DescriptorModule Module() => new(new ModuleDescriptor
    {
        Name = "compact",
        Aggregates = [CompactDescriptor, StandardDescriptor],
        Commands = [Command.Define<SetCompact, Unit>(SetCompactHandler.Descriptor).HandledBy<SetCompactHandler>()],
    });
}

/// <summary>Sets <see cref="State"/> on the aggregate named by <see cref="AggregateId"/>.</summary>
public sealed record SetCompact(string AggregateId, CompactState State);

public sealed class SetCompactHandler : ICommandHandler<SetCompact, Unit>
{
    public static CommandDescriptor Descriptor { get; } = new("compact.set", touches: [CompactAggregates.Compact, CompactAggregates.Standard]);

    public ValueTask<CommandOutcome<Unit>> HandleAsync(SetCompact request, ICommandContext context)
    {
        context.Set(request.AggregateId, request.State);
        return ValueTask.FromResult(CommandOutcome<Unit>.Ok(Unit.Value));
    }
}
