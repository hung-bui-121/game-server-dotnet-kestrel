using System.Text;
using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Tests.Aggregates;

/// <summary>Slice 026 T020, T021, T026 (FR-010..FR-017): the split state of a target without a document, the guard and the read set.</summary>
public sealed class AggregateSplitReadTests : IDisposable
{
    private readonly RunnerHarness _h = SplitDocs.Harness();
    private readonly MetricCollector _metrics;
    private readonly AggregateDocumentSerializer _serializer;

    public AggregateSplitReadTests()
    {
        _metrics = new MetricCollector(_h.Metrics);
        _serializer = new AggregateDocumentSerializer(_h.Metrics, new AggregateReadFailures(_h.Metrics, _h.Logs));
    }

    public void Dispose()
    {
        _metrics.Dispose();
        _h.Dispose();
    }

    [Fact]
    public void Source_absent_reads_the_default_not_from_split()
    {
        var badges = LoadTarget(SplitProbe.BadgesDescriptor, source: null);

        ((SplitBadgesState)badges.State).Items.ShouldBeEmpty();
        badges.FromSplit.ShouldBeFalse();
        badges.Exists.ShouldBeFalse();
        badges.Rev.ShouldBe(0);
        SplitReads().ShouldBe(0);
    }

    [Fact]
    public void Source_below_SourceSchemaVersion_is_upgraded_to_it_then_split()
    {
        var source = SplitProbe.StatsV1(2, 10, ["x"], 4);

        var badges = LoadTarget(SplitProbe.BadgesDescriptor, SplitDocs.Doc(1, 6, source));
        var streak = LoadTarget(SplitProbe.StreakDescriptor, SplitDocs.Doc(1, 6, source));

        ((SplitBadgesState)badges.State).Items.ShouldBe(["x"]);
        badges.FromSplit.ShouldBeTrue();
        streak.State.ShouldBe(new SplitStreakState { Current = 4, Best = 4 });
        streak.StoredSchemaVersion.ShouldBe(2);
        SplitReads().ShouldBe(2);
    }

    [Fact]
    public void Source_at_SourceSchemaVersion_is_split()
    {
        var badges = LoadTarget(SplitProbe.BadgesDescriptor, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));
        var streak = LoadTarget(SplitProbe.StreakDescriptor, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        ((SplitBadgesState)badges.State).Items.ShouldBe(["a", "b"]);
        streak.State.ShouldBe(new SplitStreakState { Current = 5, Best = 9 });
        badges.Rev.ShouldBe(0);
        badges.Document.ShouldBeNull();
        Encoding.UTF8.GetString(badges.StateJson).ShouldBe("""{"items":["a","b"]}""");
    }

    [Fact]
    public void Source_past_the_split_reads_its_carried_entry_upgraded_by_the_target()
    {
        var splits = new JsonObject
        {
            [SplitProbe.Badges] = SplitDocs.Entry(1, new JsonObject { ["items"] = new JsonArray("c") }),
            [SplitProbe.Streak] = SplitDocs.Entry(1, new JsonObject { ["days"] = 2, ["best"] = 7 }),
        };
        var document = SplitDocs.Doc(3, 8, new JsonObject { ["level"] = 3, ["xp"] = 50 }, splits);

        var badges = LoadTarget(SplitProbe.BadgesDescriptor, document);
        var streak = LoadTarget(SplitProbe.StreakDescriptor, document);

        ((SplitBadgesState)badges.State).Items.ShouldBe(["c"]);
        streak.State.ShouldBe(new SplitStreakState { Current = 2, Best = 7 });
        streak.FromSplit.ShouldBeTrue();
        SplitReads().ShouldBe(2);
    }

    [Fact]
    public void Source_past_the_split_without_an_entry_reads_the_default()
    {
        var badges = LoadTarget(SplitProbe.BadgesDescriptor, SplitDocs.Doc(3, 8, new JsonObject { ["level"] = 3, ["xp"] = 50 }));

        ((SplitBadgesState)badges.State).Items.ShouldBeEmpty();
        badges.FromSplit.ShouldBeFalse();
        SplitReads().ShouldBe(0);
    }

    [Fact]
    public void A_stored_target_is_read_from_its_document_and_never_from_its_source()
    {
        var stored = SplitDocs.Stored(SplitProbe.Badges, SplitDocs.Doc(1, 4, new JsonObject { ["items"] = new JsonArray("own") }));
        var preSplit = SplitDocs.Stored(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()));

        var badges = _serializer.Load(SplitProbe.BadgesDescriptor, SplitDocs.Player, stored, new AggregateSplitInput(SplitProbe.StatsDescriptor, preSplit));
        var guardless = _serializer.Load(SplitProbe.BadgesDescriptor, SplitDocs.Player, stored);

        ((SplitBadgesState)badges.State).Items.ShouldBe(["own"]);
        badges.Rev.ShouldBe(4);
        badges.FromSplit.ShouldBeFalse();
        guardless.Rev.ShouldBe(4);
        SplitReads().ShouldBe(0);
    }

    [Fact]
    public void InitialState_returning_null_reads_the_default()
    {
        var badges = LoadTarget(SplitProbe.BadgesDescriptor, SplitDocs.Doc(2, 6, SplitProbe.StatsV2(1, 0, [], 0, 0)));

        ((SplitBadgesState)badges.State).Items.ShouldBeEmpty();
        badges.FromSplit.ShouldBeFalse();
    }

    [Fact]
    public void InitialState_throwing_is_split_failed_reported_once()
    {
        var target = new PlayerAggregateDescriptor<SplitBadgesState>(SplitProbe.Badges, 1, true, () => new SplitBadgesState())
        {
            SplitFrom = new AggregateSplit(SplitProbe.Stats, 2, _ => throw new FormatException("test marker")),
        };

        var ok = _serializer.TryLoad(target, SplitDocs.Player, null, Input(SplitDocs.Doc(2, 6, SplitDocs.StatsV2())), out _, out var failure);

        ok.ShouldBeFalse();
        failure!.Reason.ShouldBe(AggregateReadFailureReason.SplitFailed);
        failure.ReasonName.ShouldBe("split_failed");
        failure.Code.ShouldBe(CoreErrorCodes.AggregateUnreadable);
        failure.ExceptionType.ShouldBe(typeof(FormatException).FullName);
        failure.AggregateId.ShouldBe(SplitProbe.Badges);
        _metrics.SumTagged("aggregate_read_failures_total", ("aggregateId", SplitProbe.Badges), ("reason", "split_failed")).ShouldBe(1);
        _h.Logs.Messages(AggregateReadFailures.LogCategory).ShouldHaveSingleItem().ShouldContain("badges of player p1 is unavailable: split_failed");
    }

    [Fact]
    public void A_damaged_source_makes_the_absent_target_split_failed_without_reporting_the_source()
    {
        var notAnObject = SplitDocs.Doc(2, 6, new JsonObject());
        notAnObject["state"] = "broken";
        var badEnvelope = SplitDocs.Doc(2, 6, SplitDocs.StatsV2());
        badEnvelope["schemaVersion"] = "two";

        Fails(SplitProbe.BadgesDescriptor, notAnObject).Reason.ShouldBe(AggregateReadFailureReason.SplitFailed);
        Fails(SplitProbe.BadgesDescriptor, badEnvelope).Reason.ShouldBe(AggregateReadFailureReason.SplitFailed);
        _metrics.SumTagged("aggregate_read_failures_total", ("aggregateId", SplitProbe.Stats)).ShouldBe(0);
    }

    [Fact]
    public void A_damaged_carried_entry_is_split_failed_for_the_target_and_unreadable_for_the_source()
    {
        var document = SplitDocs.Doc(3, 8, new JsonObject { ["level"] = 3, ["xp"] = 50 }, new JsonObject { [SplitProbe.Badges] = "nope" });

        Fails(SplitProbe.BadgesDescriptor, document).Reason.ShouldBe(AggregateReadFailureReason.SplitFailed);
        _serializer.TryLoad(SplitProbe.StatsDescriptor, SplitDocs.Player, SplitDocs.Stored(SplitProbe.Stats, document), out _, out var failure).ShouldBeFalse();
        failure!.Reason.ShouldBe(AggregateReadFailureReason.Unreadable);
    }

    [Fact]
    public void A_source_ahead_makes_the_absent_target_version_ahead()
    {
        var failure = Fails(SplitProbe.BadgesDescriptor, SplitDocs.Doc(4, 9, new JsonObject()));

        failure.Reason.ShouldBe(AggregateReadFailureReason.VersionAhead);
        failure.Code.ShouldBe(CoreErrorCodes.AggregateVersionAhead);
        failure.ToException().RetryAfterMs.ShouldBe(AggregateReadFailure.VersionAheadRetryAfterMs);
        failure.AggregateId.ShouldBe(SplitProbe.Badges);
    }

    [Fact]
    public void A_compact_target_reads_its_entry_and_canonicalizes_in_compact_form()
    {
        var compact = new PlayerAggregateDescriptor<SplitStreakState>(SplitProbe.Streak, 1, true, () => new SplitStreakState())
        {
            StateFormat = StateFormat.Compact,
            SplitFrom = new AggregateSplit(SplitProbe.Stats, 2, s => new JsonObject { ["current"] = 0, ["best"] = s["streak"]!["best"]!.DeepClone() }),
        };
        var carried = SplitDocs.Doc(3, 8, new JsonObject(), new JsonObject { [SplitProbe.Streak] = SplitDocs.Entry(1, new JsonObject { ["best"] = 4 }) });

        var fromSource = _serializer.Load(compact, SplitDocs.Player, null, Input(SplitDocs.Doc(2, 6, SplitDocs.StatsV2())));
        var fromEntry = _serializer.Load(compact, SplitDocs.Player, null, Input(carried));

        Encoding.UTF8.GetString(fromSource.StateJson).ShouldBe("""{"best":9}""");
        fromEntry.State.ShouldBe(new SplitStreakState { Best = 4 });
    }

    [Fact]
    public void The_guard_throws_for_an_absent_split_target_without_its_source_only()
    {
        var ex = Should.Throw<InvalidOperationException>(() => _serializer.Load(SplitProbe.BadgesDescriptor, SplitDocs.Player, null));
        ex.Message.ShouldStartWith("Aggregate 'badges' is split from 'stats': read it with its source (AggregateReadSet).");
        Should.Throw<InvalidOperationException>(() => _serializer.TryLoad(SplitProbe.BadgesDescriptor, SplitDocs.Player, null, out _, out _));

        _serializer.Load(SplitProbe.StatsDescriptor, SplitDocs.Player, null).Exists.ShouldBeFalse();
        _serializer.Load(SplitProbe.NoteDescriptor, SplitDocs.Player, null).State.ShouldBe(new SplitNoteState());
    }

    [Fact]
    public void A_read_set_without_split_targets_reads_exactly_the_requested_keys_in_order()
    {
        var set = AggregateReadSet.Create(_h.Registry.Splits, [SplitProbe.NoteDescriptor, SplitProbe.StatsDescriptor], SplitDocs.Player);

        set.Keys.ShouldBe([SplitDocs.Key(SplitProbe.Note), SplitDocs.Key(SplitProbe.Stats)]);
        set.Probes.ShouldBeEmpty();
    }

    [Fact]
    public void A_read_set_adds_the_hidden_source_once_at_the_end_and_never_returns_it()
    {
        var set = AggregateReadSet.Create(_h.Registry.Splits, [SplitProbe.BadgesDescriptor, SplitProbe.NoteDescriptor, SplitProbe.StreakDescriptor], SplitDocs.Player);
        set.Keys.ShouldBe([SplitDocs.Key(SplitProbe.Badges), SplitDocs.Key(SplitProbe.Note), SplitDocs.Key(SplitProbe.Streak), SplitDocs.Key(SplitProbe.Stats)]);

        var loaded = set.Load(_serializer, [null, null, null, SplitDocs.Stored(SplitProbe.Stats, SplitDocs.Doc(2, 6, SplitDocs.StatsV2()))]);

        loaded.Select(l => l.Descriptor.AggregateId).ShouldBe([SplitProbe.Badges, SplitProbe.Note, SplitProbe.Streak]);
        ((SplitBadgesState)loaded[0].State).Items.ShouldBe(["a", "b"]);
    }

    [Fact]
    public void A_read_set_with_the_source_requested_adds_nothing()
    {
        var set = AggregateReadSet.Create(_h.Registry.Splits, [SplitProbe.StatsDescriptor, SplitProbe.BadgesDescriptor], SplitDocs.Player);

        set.Keys.ShouldBe([SplitDocs.Key(SplitProbe.Stats), SplitDocs.Key(SplitProbe.Badges)]);
    }

    [Fact]
    public void A_read_set_probes_the_targets_of_the_given_sources_that_are_not_requested()
    {
        var set = AggregateReadSet.Create(_h.Registry.Splits, [SplitProbe.StatsDescriptor, SplitProbe.BadgesDescriptor], SplitDocs.Player, [SplitProbe.Stats]);

        set.Keys.ShouldBe([SplitDocs.Key(SplitProbe.Stats), SplitDocs.Key(SplitProbe.Badges), SplitDocs.Key(SplitProbe.Streak)]);
        set.Probes.Select(p => p.AggregateId).ShouldBe([SplitProbe.Streak]);
    }

    private LoadedAggregate LoadTarget(PlayerAggregateDescriptor target, JsonObject? source) =>
        _serializer.Load(target, SplitDocs.Player, null, Input(source));

    private AggregateReadFailure Fails(PlayerAggregateDescriptor target, JsonObject source)
    {
        _serializer.TryLoad(target, SplitDocs.Player, null, Input(source), out _, out var failure).ShouldBeFalse();
        return failure!;
    }

    private static AggregateSplitInput Input(JsonObject? source) =>
        new(SplitProbe.StatsDescriptor, source is null ? null : SplitDocs.Stored(SplitProbe.Stats, source));

    private double SplitReads() => _metrics.Sum("aggregate_split_reads_total");
}
