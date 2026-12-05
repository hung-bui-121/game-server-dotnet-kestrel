using System.Text.Json.Nodes;
using GameServer.Accounts;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>
/// Slice 026 T022, T023 (FR-013): the snapshot reader, the single-aggregate writer and the account creation load a split target with its
/// source; the hidden source is never returned.
/// </summary>
public sealed class SplitReadersTests : IDisposable
{
    private const string Other = "p_other";
    private static readonly DocumentKey Anchor = new(IdentityCollections.Identities, "test:split");

    private readonly RunnerHarness _h = new(null, SeedModules.Anchors(), new DescriptorModule(SplitProbe.Describe()), InitModule());
    private readonly RecordingStore _store;
    private readonly PlayerSnapshotReader _reader;

    public SplitReadersTests()
    {
        _h.Registry.Validate(_h.Options, null).ShouldBeEmpty();
        _store = new RecordingStore(_h.Store);
        _reader = new PlayerSnapshotReader(_h.Registry, _store, _h.Serializer, _h.Clock);
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));
        SplitDocs.Put(_h, SplitProbe.Stats, SplitDocs.Doc(2, 2, SplitProbe.StatsV2(1, 1, ["z"], 1, 1)), Other);
    }

    public void Dispose() => _h.Dispose();

    [Fact]
    public async Task The_full_snapshot_shows_the_split_targets_at_rev_0_and_the_source_without_the_moved_part()
    {
        var snapshot = await _reader.ReadAvailableAsync(SplitDocs.Player, null, CancellationToken.None);

        snapshot.Unavailable.ShouldBeEmpty();
        var sections = snapshot.Sections.ToDictionary(s => s.Descriptor.AggregateId);
        sections[SplitProbe.Stats].State.ShouldBe(new SplitStatsState { Level = 3, Xp = 40 });
        sections[SplitProbe.Stats].Rev.ShouldBe(6);
        ((SplitBadgesState)sections[SplitProbe.Badges].State).Items.ShouldBe(["a", "b"]);
        sections[SplitProbe.Badges].Rev.ShouldBe(0);
        sections[SplitProbe.Streak].State.ShouldBe(new SplitStreakState { Current = 5, Best = 9 });
        _store.KeyValueReads.ShouldHaveSingleItem();
    }

    [Fact]
    public async Task A_section_list_never_contains_the_hidden_source()
    {
        var snapshot = await _reader.ReadAvailableAsync(SplitDocs.Player, [SplitProbe.Badges], CancellationToken.None);

        snapshot.Sections.Select(s => s.Descriptor.AggregateId).ShouldBe([SplitProbe.Badges]);
        _store.KeyValueReads.ShouldBe(["getMany pa_badges/p1,pa_stats/p1"]);
        (await _reader.ReadAsync(SplitDocs.Player, [SplitProbe.Streak], CancellationToken.None)).ShouldHaveSingleItem().Descriptor.AggregateId.ShouldBe(SplitProbe.Streak);
    }

    [Fact]
    public async Task Single_reads_load_the_source_in_the_same_call_for_any_player()
    {
        var own = await _reader.ReadOneAsync(SplitDocs.Player, SplitProbe.Badges, CancellationToken.None);
        var other = await _reader.ReadClientVisibleAsync(Other, SplitProbe.Badges, CancellationToken.None);

        ((SplitBadgesState)own.State).Items.ShouldBe(["a", "b"]);
        ((SplitBadgesState)other.State).Items.ShouldBe(["z"]);
        other.FromSplit.ShouldBeTrue();
        _store.KeyValueReads.ShouldBe(["getMany pa_badges/p1,pa_stats/p1", "getMany pa_badges/p_other,pa_stats/p_other"]);

        (await _reader.ReadOneAsync(SplitDocs.Player, SplitProbe.Stats, CancellationToken.None)).Rev.ShouldBe(6);
        _store.KeyValueReads[^1].ShouldBe("get pa_stats/p1");
    }

    [Fact]
    public async Task A_target_that_cannot_be_split_is_listed_as_split_failed_and_thrown_by_the_throwing_reads()
    {
        var broken = SplitDocs.Doc(2, 6, new JsonObject());
        broken["state"] = 7;
        SplitDocs.Put(_h, SplitProbe.Stats, broken);

        var snapshot = await _reader.ReadAvailableAsync(SplitDocs.Player, [SplitProbe.Badges], CancellationToken.None);
        var ex = await Should.ThrowAsync<GameServerException>(() => _reader.ReadOneAsync(SplitDocs.Player, SplitProbe.Badges, CancellationToken.None));

        snapshot.Sections.ShouldBeEmpty();
        var failure = snapshot.Unavailable.ShouldHaveSingleItem();
        failure.AggregateId.ShouldBe(SplitProbe.Badges);
        failure.Reason.ShouldBe(AggregateReadFailureReason.SplitFailed);
        ex.Code.ShouldBe(CoreErrorCodes.AggregateUnreadable);
    }

    [Fact]
    public async Task The_single_aggregate_writer_starts_an_absent_target_from_its_split_state()
    {
        var writer = new PlayerAggregateWriter(_h.Registry, _h.Store, _h.Serializer, _h.Clock, _h.Options, _h.Metrics);

        var (state, rev) = await writer.UpdateAsync<SplitBadgesState>(SplitDocs.Player, SplitProbe.Badges, b => b with { Items = [.. b.Items, "w"] }, CancellationToken.None);

        state.Items.ShouldBe(["a", "b", "w"]);
        rev.ShouldBe(1);
        SplitDocs.Peek(_h, SplitProbe.Badges)!["state"]!.ToJsonString().ShouldBe("""{"items":["a","b","w"]}""");
    }

    [Fact]
    public async Task An_initializer_touching_a_split_target_reads_its_default_on_a_new_account_and_its_split_state_otherwise()
    {
        _h.Store.Seed(Anchor, new JsonObject { ["playerId"] = "p_new" });
        _h.Store.Seed(Anchor with { Key = "test:old" }, new JsonObject { ["playerId"] = SplitDocs.Player });
        var writer = _h.CreateAccountWriter();

        await writer.WriteLoginAsync(new AccountLoginWrite<ProfileState>("p_new", p => p with { SessionEpoch = 1 }, Anchor, "corr"), CancellationToken.None);
        await writer.WriteLoginAsync(
            new AccountLoginWrite<ProfileState>(SplitDocs.Player, p => p with { SessionEpoch = 1 }, Anchor with { Key = "test:old" }, "corr"),
            CancellationToken.None);

        SplitDocs.Peek(_h, SplitProbe.Badges, "p_new")!["state"]!.ToJsonString().ShouldBe("""{"items":["init:0"]}""");
        SplitDocs.Peek(_h, SplitProbe.Badges)!["state"]!.ToJsonString().ShouldBe("""{"items":["a","b","init:2"]}""");
    }

    private static DescriptorModule InitModule() => new(new ModuleDescriptor
    {
        Name = "split.init",
        DependsOn = [SplitProbe.ModuleName],
        AccountInitializers = [AccountInitializerRegistration.Of<SplitBadgesInitializer>("split.badges_init", [SplitProbe.Badges], 0)],
    });

    /// <summary>Appends <c>init:{count before}</c> to <c>badges</c>.</summary>
    private sealed class SplitBadgesInitializer : IAccountInitializer
    {
        public ValueTask<ErrorCode?> InitializeAsync(GameServer.Commands.ICommandContext context)
        {
            var badges = context.Get<SplitBadgesState>(SplitProbe.Badges);
            context.Set(SplitProbe.Badges, badges with { Items = [.. badges.Items, "init:" + badges.Items.Count] });
            return ValueTask.FromResult<ErrorCode?>(null);
        }
    }
}
