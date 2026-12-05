using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Errors;
using GameServer.Modules.Identity;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 026 T050 (FR-070, FR-051): <c>CommandContextDouble.SeedDocument</c> seeds a stored envelope (an older version, a split source) and
/// the double loads through the runner's read set and serializer: an absent split target reads its split state, <c>Presence</c> answers
/// like the runner, a document the runner cannot read throws the runner's exception, and only the documents the runner reads are accepted.
/// </summary>
public sealed class CommandContextDoubleSplitTests
{
    [Fact]
    public void An_absent_target_reads_the_split_state_of_its_seeded_source_as_the_host_does()
    {
        var context = Double("split.badges_read").SeedDocument(SplitProbe.Stats, 2, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9), rev: 6);

        context.Get<SplitBadgesState>(SplitProbe.Badges).Items.ShouldBe(["a", "b"]);
        context.Presence(SplitProbe.Badges).ShouldBe(new AggregatePresence(false, 0, true));
        context.Presence(SplitProbe.Note).ShouldBe(new AggregatePresence(false, 0, false));
        Should.Throw<InvalidOperationException>(() => context.Presence(SplitProbe.Stats)).Message.ShouldBe(
            "Command 'split.badges_read' accessed aggregate 'stats' which is not declared in Touches or Reads (DAT-11).");
    }

    [Fact]
    public void A_v1_document_is_upgraded_and_a_carried_entry_is_read_like_the_host()
    {
        var old = Double("split.stats").SeedDocument(SplitProbe.Stats, 1, SplitProbe.StatsV1(2, 5, ["x"], 4), rev: 3);
        old.Get<SplitStatsState>(SplitProbe.Stats).ShouldBe(new SplitStatsState { Level = 2, Xp = 5 });
        old.Presence(SplitProbe.Stats).ShouldBe(new AggregatePresence(true, 3, false));

        var splits = new JsonObject { [SplitProbe.Streak] = new JsonObject { ["schemaVersion"] = 1, ["state"] = new JsonObject { ["days"] = 7, ["best"] = 8 } } };
        var carried = Double("split.targets_noop").SeedDocument(SplitProbe.Stats, 3, new JsonObject { ["level"] = 1, ["xp"] = 1 }, rev: 9, splits: splits);
        carried.Get<SplitStreakState>(SplitProbe.Streak).ShouldBe(new SplitStreakState { Current = 7, Best = 8 });
        carried.Get<SplitBadgesState>(SplitProbe.Badges).Items.ShouldBeEmpty("no entry: the default");
    }

    [Fact]
    public void A_source_ahead_of_the_code_throws_the_hosts_version_ahead_at_the_first_call()
    {
        var context = Double("split.badges").SeedDocument(SplitProbe.Stats, 9, new JsonObject());

        Should.Throw<GameServerException>(() => context.Get<SplitBadgesState>(SplitProbe.Badges)).Code.ShouldBe(CoreErrorCodes.AggregateVersionAhead);
    }

    [Fact]
    public void Only_the_documents_the_runner_reads_can_be_seeded()
    {
        // split.badges_read: Touches split_note, Reads badges → the hidden source stats; streak is neither.
        var ex = Should.Throw<ArgumentException>(() => Double("split.badges_read").SeedDocument(SplitProbe.Streak, 2, new JsonObject()));

        ex.Message.ShouldStartWith(
            "Aggregate 'streak' is not read by 'split.badges_read'. SeedDocument takes an aggregate of Touches or Reads, the split source of one of " +
            "them or a split target of a Touches source (split_note, badges, stats).");

        // split.stats: the targets of its Touches source are probed, so a stored target can be seeded.
        Double("split.stats").SeedDocument(SplitProbe.Badges, 1, new JsonObject { ["items"] = new JsonArray("k") }).ShouldNotBeNull();
    }

    [Fact]
    public void A_probed_target_seeded_as_stored_is_not_carried_by_the_preview()
    {
        var context = Double("split.stats")
            .SeedDocument(SplitProbe.Stats, 2, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9), rev: 6)
            .SeedDocument(SplitProbe.Badges, 1, new JsonObject { ["items"] = new JsonArray("k") });
        var stats = context.Get<SplitStatsState>(SplitProbe.Stats);
        context.Set(SplitProbe.Stats, stats with { Xp = stats.Xp + 1 });

        var preview = context.PreviewCommit(CommandOutcome<SplitCountResult>.Ok(new SplitCountResult(0, 0)), _ => [1]);

        preview.Commits.ShouldBeTrue(string.Join(" | ", preview.Violations));
        preview.Aggregates.ShouldHaveSingleItem().AggregateId.ShouldBe(SplitProbe.Stats);
        var withCarry = Double("split.stats").SeedDocument(SplitProbe.Stats, 2, SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9), rev: 6);
        var again = withCarry.Get<SplitStatsState>(SplitProbe.Stats);
        withCarry.Set(SplitProbe.Stats, again with { Xp = again.Xp + 1 });
        withCarry.PreviewCommit(CommandOutcome<SplitCountResult>.Ok(new SplitCountResult(0, 0)), _ => [1]).Aggregates.Single().DocumentBytes
            .ShouldBeGreaterThan(preview.Aggregates.Single().DocumentBytes, "the badges entry is carried only when badges is absent");
    }

    private static CommandContextDouble Double(string operation) => CommandContextDouble.Create(operation, new IdentityModule(), new SplitHttpModule());
}
