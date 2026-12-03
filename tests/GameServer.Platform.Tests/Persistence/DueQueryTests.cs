using GameServer.Aggregates;
using GameServer.Platform.Persistence;
using Shouldly;

namespace GameServer.Platform.Tests.Persistence;

/// <summary>
/// Slice 019 review r1 M7: a due query on a <see cref="DateTimeOffset"/> member of aggregate state uses the time format its
/// aggregate writes; review r2 m1: any other state member (a string the module formats itself) keeps any format.
/// </summary>
public sealed class DueQueryTests
{
    private const string CompactCollection = "pa_compact";
    private const string StandardCollection = "pa_standard";
    private const string StateTime = "state.startedAtUtc";

    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, 6, TimeSpan.Zero);

    private static readonly Dictionary<string, AggregateStateStorage> Formats = new(StringComparer.Ordinal)
    {
        [CompactCollection] = new(typeof(TimedState), StateFormat.Compact),
        [StandardCollection] = new(typeof(TimedState), StateFormat.Standard),
    };

    [Fact]
    public void A_state_format_maps_to_the_time_format_its_state_writes()
    {
        DueQuery.StateTimeFormat(StateFormat.Compact).ShouldBe(DueTimeFormat.UnixMilliseconds);
        DueQuery.StateTimeFormat(StateFormat.Standard).ShouldBe(DueTimeFormat.Json);
    }

    [Fact]
    public void A_unix_milliseconds_query_compares_numbers_with_milliseconds_and_strings_with_the_json_format()
    {
        var query = new DueQuery(CompactCollection, StateTime, Now, 10, Format: DueTimeFormat.UnixMilliseconds);

        query.NowMilliseconds.ShouldBe(1767323045006);
        query.NowValue.ShouldBe("2026-01-02T03:04:05.006+00:00");
    }

    [Theory]
    [InlineData(CompactCollection, DueTimeFormat.UnixMilliseconds)]
    [InlineData(StandardCollection, DueTimeFormat.Json)]
    public void A_state_field_in_its_aggregates_format_is_accepted(string collection, DueTimeFormat format) =>
        Should.NotThrow(() => new DueQuery(collection, StateTime, Now, 10, Format: format).Validate(Formats));

    [Theory]
    [InlineData(CompactCollection, DueTimeFormat.Json, "stored Compact", "DueTimeFormat.UnixMilliseconds")]
    [InlineData(CompactCollection, DueTimeFormat.Platform, "stored Compact", "DueTimeFormat.UnixMilliseconds")]
    [InlineData(StandardCollection, DueTimeFormat.UnixMilliseconds, "stored Standard", "DueTimeFormat.Json")]
    [InlineData(StandardCollection, DueTimeFormat.Platform, "stored Standard", "DueTimeFormat.Json")]
    public void A_state_field_in_another_format_is_refused_with_the_fix(string collection, DueTimeFormat format, string stored, string fix)
    {
        var ex = Should.Throw<ArgumentException>(() => new DueQuery(collection, StateTime, Now, 10, Format: format).Validate(Formats));

        ex.Message.ShouldContain($"'{collection}'.{StateTime}");
        ex.Message.ShouldContain(stored);
        ex.Message.ShouldContain($"Fix: query it with {fix}");
    }

    [Theory]
    [InlineData(CompactCollection, "updatedAtUtc")]
    [InlineData("conf_docs", "state.startedAtUtc")]
    public void Fields_outside_aggregate_state_keep_any_format(string collection, string field)
    {
        foreach (var format in Enum.GetValues<DueTimeFormat>())
        {
            Should.NotThrow(() => new DueQuery(collection, field, Now, 10, Format: format).Validate(Formats));
        }
    }

    [Fact]
    public void Without_the_state_formats_only_the_query_shape_is_checked() =>
        Should.NotThrow(() => new DueQuery(CompactCollection, StateTime, Now, 10, Format: DueTimeFormat.Json).Validate());

    /// <summary>Review r2 m1: a string member holds the format the module wrote (here the platform format); every format is accepted.</summary>
    [Theory]
    [InlineData(CompactCollection)]
    [InlineData(StandardCollection)]
    public void A_string_state_member_keeps_any_format(string collection)
    {
        foreach (var format in Enum.GetValues<DueTimeFormat>())
        {
            Should.NotThrow(() => new DueQuery(collection, "state.expiresAt", Now, 10, Format: format).Validate(Formats));
        }
    }

    /// <summary>Review r2 m1: nested and nullable <see cref="DateTimeOffset"/> members are checked like top-level ones.</summary>
    [Theory]
    [InlineData("state.seenAtUtc")]
    [InlineData("state.deleted.purgeAfterUtc")]
    [InlineData("state.history.atUtc")]
    public void A_nested_or_nullable_time_member_is_checked(string field)
    {
        Should.NotThrow(() => new DueQuery(CompactCollection, field, Now, 10, Format: DueTimeFormat.UnixMilliseconds).Validate(Formats));
        Should.Throw<ArgumentException>(() => new DueQuery(CompactCollection, field, Now, 10, Format: DueTimeFormat.Platform).Validate(Formats))
            .Message.ShouldContain($"'{CompactCollection}'.{field}");
    }

    /// <summary>A path the state type does not declare is not checked (nothing tells what the field holds).</summary>
    [Theory]
    [InlineData("state.missing")]
    [InlineData("state.deleted.missing")]
    [InlineData("state.StartedAtUtc")]
    public void A_path_the_state_does_not_declare_is_not_checked(string field) =>
        Should.NotThrow(() => new DueQuery(CompactCollection, field, Now, 10, Format: DueTimeFormat.Platform).Validate(Formats));

    private sealed record TimedState
    {
        public DateTimeOffset StartedAtUtc { get; init; }

        public DateTimeOffset? SeenAtUtc { get; init; }

        public string? ExpiresAt { get; init; }

        public DeletedPart? Deleted { get; init; }

        public List<HistoryEntry> History { get; init; } = [];
    }

    private sealed record DeletedPart(DateTimeOffset PurgeAfterUtc);

    private sealed record HistoryEntry(DateTimeOffset AtUtc);
}
