using GameServer.Aggregates;
using GameServer.Platform.Persistence;
using Shouldly;

namespace GameServer.Platform.Tests.Persistence;

/// <summary>Slice 019 review r1 M7: a due query on aggregate state uses the time format its aggregate writes.</summary>
public sealed class DueQueryTests
{
    private const string CompactCollection = "pa_compact";
    private const string StandardCollection = "pa_standard";
    private const string StateTime = "state.startedAtUtc";

    private static readonly DateTimeOffset Now = new(2026, 1, 2, 3, 4, 5, 6, TimeSpan.Zero);

    private static readonly Dictionary<string, StateFormat> Formats = new(StringComparer.Ordinal)
    {
        [CompactCollection] = StateFormat.Compact,
        [StandardCollection] = StateFormat.Standard,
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
}
