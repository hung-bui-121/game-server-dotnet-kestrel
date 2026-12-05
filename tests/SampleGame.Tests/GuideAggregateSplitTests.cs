using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace SampleGame.Tests.GuideSplit;

/// <summary>
/// Slice 026 T071: the consumer guide §19.2 example ("Split an aggregate"), compiled and run as written — the module moving <c>guideSeen</c>
/// out of <c>progress</c> into the new aggregate <c>guide</c>, the handler that touches only <c>guide</c>, and the two kit tests of the guide.
/// </summary>
public sealed class GuideAggregateSplitTests
{
    [Fact]
    public async Task The_guide_tests_pass_as_written()
    {
        // 1. Every member of the old document lands exactly once: in the source at its new version or in a target.
        var old = new JsonObject { ["stage"] = 4, ["guideSeen"] = new JsonArray("intro", "shop") };
        var preview = AggregateEvolutionCheck.Split("progress", 1, old, new IdentityModule(), new GuideProgressModule());
        preview.Source.ToJsonString().ShouldBe("""{"stage":4}""");
        preview.Targets["guide"]!.ToJsonString().ShouldBe("""{"seen":["intro","shop"]}""");

        // 2. A player stored before the split: the handler sees the moved data; its first write stores "guide" (rev 0 → 1).
        var context = CommandContextDouble.Create("guide.mark_seen", new IdentityModule(), new GuideProgressModule())
            .AsPlayer("p1")
            .SeedDocument("progress", 1, old);
        var outcome = await new MarkSeenHandler().HandleAsync(new MarkSeen("battle"), context);
        outcome.Result!.Seen.ShouldBe(["intro", "shop", "battle"]);
        context.Presence("guide").ShouldBe(new AggregatePresence(Exists: false, Rev: 0, FromSplit: true));
        context.PreviewCommit(outcome, _ => [1]).Commits.ShouldBeTrue();
    }

    [Fact]
    public void A_player_without_guide_steps_gets_the_default_and_progress_loses_nothing_else()
    {
        var preview = AggregateEvolutionCheck.Split(
            "progress",
            1,
            new JsonObject { ["stage"] = 2, ["guideSeen"] = new JsonArray() },
            new IdentityModule(),
            new GuideProgressModule());

        preview.Source.ToJsonString().ShouldBe("""{"stage":2}""");
        preview.Targets["guide"].ShouldBeNull("nothing to move: the target's default");
    }
}

// The guide example, as written.

// v1 of "progress" was { stage, guideSeen: [string] }; v2 moves guideSeen to the new aggregate "guide".
public sealed record ProgressState
{
    public int Stage { get; init; }
}

public sealed record GuideState
{
    public List<string> Seen { get; init; } = [];
}

public sealed record MarkSeen(string Step);

public sealed class GuideProgressModule : IGameModule
{
    public static readonly PlayerAggregateDescriptor<ProgressState> Progress = new(
        "progress", 2, clientVisible: true, () => new ProgressState(), [new DelegateAggregateUpgrader(1, DropGuide)]);

    public static readonly PlayerAggregateDescriptor<GuideState> Guide = new("guide", 1, clientVisible: true, () => new GuideState())
    {
        // Built from "progress" as stored at v1 (the last version holding guideSeen) while "guide" has no document of its own.
        SplitFrom = new AggregateSplit("progress", sourceSchemaVersion: 1, initialState: GuideFromProgressV1),
    };

    public ModuleDescriptor Describe() => new()
    {
        Name = "guide_progress",
        DependsOn = ["identity"],
        Aggregates = [Progress, Guide],
        Commands = [Command.Define<MarkSeen, GuideState>(MarkSeenHandler.Descriptor).HandledBy<MarkSeenHandler>()],
    };

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
    }

    // The source's upgrader from SourceSchemaVersion drops the moved part.
    private static JsonObject DropGuide(JsonObject v1)
    {
        v1.Remove("guideSeen");
        return v1;
    }

    // Pure: the source state at v1 in, the target state at its InitialSchemaVersion (1) out; null = the target's default.
    private static JsonObject? GuideFromProgressV1(JsonObject v1) =>
        v1["guideSeen"] is JsonArray { Count: > 0 } seen ? new JsonObject { ["seen"] = seen.DeepClone() } : null;
}

// Touches "guide" only: no Touch or Read of "progress" is needed to see the moved data.
public sealed class MarkSeenHandler : ICommandHandler<MarkSeen, GuideState>
{
    public static CommandDescriptor Descriptor { get; } = new("guide.mark_seen", ["guide"]);

    public ValueTask<CommandOutcome<GuideState>> HandleAsync(MarkSeen request, ICommandContext context)
    {
        var guide = context.Get<GuideState>("guide");
        var next = guide with { Seen = [.. guide.Seen, request.Step] };
        context.Set("guide", next);
        return ValueTask.FromResult(CommandOutcome<GuideState>.Ok(next));
    }
}
