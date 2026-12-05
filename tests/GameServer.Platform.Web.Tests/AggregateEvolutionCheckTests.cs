using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 026 T052 (FR-072): <c>AggregateEvolutionCheck.Split</c> shows what one stored source document becomes — the source at its code
/// version and each target's split state — so a game test proves every member of the old document lands exactly once.
/// </summary>
public sealed class AggregateEvolutionCheckTests
{
    [Fact]
    public void A_v2_source_splits_into_the_v3_source_and_the_targets_at_their_code_versions()
    {
        var preview = AggregateEvolutionCheck.Split(SplitProbe.Stats, 2, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9), new IdentityModule(), new SplitHttpModule());

        preview.Source.ToJsonString().ShouldBe("""{"level":3,"xp":40}""");
        preview.Targets.Keys.ShouldBe([SplitProbe.Badges, SplitProbe.Streak]);
        preview.Targets[SplitProbe.Badges]!.ToJsonString().ShouldBe("""{"items":["a","b"]}""");
        preview.Targets[SplitProbe.Streak]!.ToJsonString().ShouldBe("""{"current":5,"best":9}""", "streak v1 from the split, upgraded to v2");
    }

    [Fact]
    public void A_v1_source_is_upgraded_before_the_split_and_a_target_with_nothing_to_move_is_null()
    {
        var preview = AggregateEvolutionCheck.Split(SplitProbe.Stats, 1, SplitProbe.StatsV1(1, 2, [], 4), new IdentityModule(), new SplitHttpModule());

        preview.Source.ToJsonString().ShouldBe("""{"level":1,"xp":2}""");
        preview.Targets[SplitProbe.Badges].ShouldBeNull("no badges: the target's default");
        preview.Targets[SplitProbe.Streak]!.ToJsonString().ShouldBe("""{"current":4,"best":4}""");
    }

    [Fact]
    public void Every_member_of_the_old_document_lands_exactly_once()
    {
        // The recipe of the consumer guide: list the leaf members of the old state and of the split result, compare as multisets.
        var old = SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9);
        var preview = AggregateEvolutionCheck.Split(SplitProbe.Stats, 2, old, new IdentityModule(), new SplitHttpModule());

        var landed = Leaves(preview.Source)
            .Concat(Leaves(preview.Targets[SplitProbe.Badges]!))
            .Concat(Leaves(preview.Targets[SplitProbe.Streak]!))
            .Order(StringComparer.Ordinal);
        landed.ShouldBe(new[] { "3", "40", "\"a\"", "\"b\"", "5", "9" }.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void An_invalid_declaration_throws_the_startup_line()
    {
        var chained = new PlayerAggregateDescriptor<SplitBadgesState>("badge_icons", 1, clientVisible: false, () => new SplitBadgesState())
        {
            SplitFrom = new AggregateSplit(SplitProbe.Badges, 1, s => s),
        };
        var modules = new IGameModule[] { new IdentityModule(), new SplitHttpModule(), new ExtraAggregateModule(chained) };

        Should.Throw<InvalidOperationException>(() => AggregateEvolutionCheck.Split(SplitProbe.Stats, 2, new JsonObject(), modules)).Message.ShouldContain(
            "aggregate 'badge_icons' split from 'badges' has SourceSchemaVersion 1; it must be at least 1 and below the source's schemaVersion 1.");
        Should.Throw<ArgumentException>(() => AggregateEvolutionCheck.Split(SplitProbe.Note, 1, new JsonObject(), new IdentityModule(), new SplitHttpModule()))
            .Message.ShouldStartWith("Aggregate 'split_note' is not the source of a split");
    }

    private static IEnumerable<string> Leaves(JsonNode node) => node switch
    {
        JsonObject o => o.SelectMany(p => Leaves(p.Value!)),
        JsonArray a => a.SelectMany(i => Leaves(i!)),
        _ => [node.ToJsonString()],
    };

    private sealed class ExtraAggregateModule(PlayerAggregateDescriptor aggregate) : IGameModule
    {
        public ModuleDescriptor Describe() => new() { Name = "test.extra_split", Aggregates = [aggregate] };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }
    }
}
