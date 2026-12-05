using System.Text.Json.Nodes;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 026 T034 (SC-002 second half): every sequence of 1 to 4 steps over the five writers of the split fixture, from a v2 and from a v1
/// source, on the in-memory and the file store. After each step <c>badges</c> and <c>streak</c> read as the model (their split state until
/// their first write, then the written state), <c>stats</c> reads without a moved member and with the model's xp: a moved member is never
/// lost and never shown twice. One player per sequence; 780 sequences per source version.
/// </summary>
public sealed class AggregateSplitSequenceTests
{
    private const int MaxLength = 4;

    private enum Step
    {
        /// <summary><c>split.stats</c>: stats-only change.</summary>
        Stats,

        /// <summary><c>split.badges</c>: badges-only change.</summary>
        Badges,

        /// <summary><c>split.stats_noop</c>: stats touched, nothing set (write-back on).</summary>
        StatsNoop,

        /// <summary><c>split.both</c>: stats and badges changed.</summary>
        Both,

        /// <summary><c>PlayerAggregateWriter.UpdateAsync("stats")</c>: the non-probing writer.</summary>
        Writer,
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task No_sequence_of_writers_loses_or_duplicates_a_moved_member(int sourceVersion, bool file)
    {
        using var split = SplitDocs.Open(file);
        var h = split.Harness;
        var writer = new PlayerAggregateWriter(h.Registry, split.Store, h.Serializer, h.Clock, h.Options, h.Metrics);
        var sequences = Sequences().ToArray();
        sequences.Length.ShouldBe(780);

        for (var n = 0; n < sequences.Length; n++)
        {
            var player = "p_" + n;
            var source = sourceVersion == 2 ? SplitProbe.StatsV2(3, 40, ["a", "b"], 5, 9) : SplitProbe.StatsV1(3, 40, ["a", "b"], 5);
            await split.PutAsync(SplitProbe.Stats, SplitDocs.Doc(sourceVersion, 6, source), player);

            // v1 has streakDays only: its 1→2 upgrader sets best = days.
            var model = new Model(["a", "b"], 40, 5, sourceVersion == 2 ? 9 : 5);

            for (var i = 0; i < sequences[n].Length; i++)
            {
                var step = sequences[n][i];
                var badge = "b" + i;
                await RunAsync(h, writer, step, player, badge);
                model = model.After(step, badge);
                var where = $"sequence {n} [{string.Join(", ", sequences[n])}] after step {i + 1} (v{sourceVersion}, {(file ? "file" : "in-memory")})";
                await AssertReadsAsync(h, player, model, where);
            }
        }
    }

    /// <summary>Every sequence of length 1..<see cref="MaxLength"/> over the five steps.</summary>
    private static IEnumerable<Step[]> Sequences()
    {
        var steps = Enum.GetValues<Step>();
        IEnumerable<Step[]> level = [[]];
        for (var length = 1; length <= MaxLength; length++)
        {
            level = level.SelectMany(prefix => steps.Select(step => (Step[])[.. prefix, step])).ToArray();
            foreach (var sequence in level)
            {
                yield return sequence;
            }
        }
    }

    private static async Task RunAsync(RunnerHarness h, PlayerAggregateWriter writer, Step step, string player, string badge)
    {
        if (step == Step.Writer)
        {
            await writer.UpdateAsync<SplitStatsState>(player, SplitProbe.Stats, s => s with { Xp = s.Xp + 1 }, CancellationToken.None);
            return;
        }

        var execution = step switch
        {
            Step.Stats => await h.RunAsync("split.stats", new SplitStatsRequest(1), player),
            Step.Badges => await h.RunAsync("split.badges", new SplitBadgeRequest(badge), player),
            Step.StatsNoop => await h.RunAsync("split.stats_noop", new SplitEmpty(), player),
            _ => await h.RunAsync("split.both", new SplitBothRequest(1, badge), player),
        };
        execution.Code.ShouldBe(CoreErrorCodes.Ok);
    }

    private static async Task AssertReadsAsync(RunnerHarness h, string player, Model model, string where)
    {
        var read = await h.Snapshots.ReadAsync(player, [SplitProbe.Stats, SplitProbe.Badges, SplitProbe.Streak], CancellationToken.None);
        var byId = read.ToDictionary(a => a.Descriptor.AggregateId);

        ((SplitBadgesState)byId[SplitProbe.Badges].State).Items.ShouldBe(model.Badges, where);
        byId[SplitProbe.Streak].State.ShouldBe(new SplitStreakState { Current = model.Days, Best = model.Best }, where);
        var stats = JsonNode.Parse(byId[SplitProbe.Stats].StateJson)!.AsObject();
        string.Join(',', stats.Select(p => p.Key).Order(StringComparer.Ordinal)).ShouldBe("level,xp", where);
        stats["xp"]!.GetValue<long>().ShouldBe(model.Xp, where);
    }

    /// <summary>What a player must read: badges and xp change with the steps; streak keeps its split state (no step writes it).</summary>
    private sealed record Model(IReadOnlyList<string> Badges, long Xp, int Days, int Best)
    {
        public Model After(Step step, string badge) => step switch
        {
            Step.Stats or Step.Writer => this with { Xp = Xp + 1 },
            Step.Badges => this with { Badges = [.. Badges, badge] },
            Step.Both => this with { Xp = Xp + 1, Badges = [.. Badges, badge] },
            _ => this,
        };
    }
}
