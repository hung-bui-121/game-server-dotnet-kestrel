using System.Text.Json.Nodes;
using GameServer.Analytics;
using Shouldly;

namespace GameServer.Platform.Tests.Analytics;

/// <summary>The omission rules of <see cref="AnalyticsFields.Omit"/> (slice 025 T040, FR-040, FR-041).</summary>
public sealed class AnalyticsFieldsTests
{
    private static string Omit(string json, AnalyticsFieldOmission omission)
    {
        var node = JsonNode.Parse(json)!.AsObject();
        AnalyticsFields.Omit(node, omission);
        return node.ToJsonString();
    }

    [Fact]
    public void Empty_drops_empty_members_recursively_and_keeps_numbers_true_and_array_positions()
    {
        // The US4-1 case of the spec.
        const string Fields = """{"a":"","b":false,"c":[],"d":{},"e":0,"f":{"g":null,"h":"x"},"i":[false,{"j":""}],"k":true}""";

        Omit(Fields, AnalyticsFieldOmission.Empty).ShouldBe("""{"e":0,"f":{"h":"x"},"i":[false,{}],"k":true}""");
    }

    [Fact]
    public void Empty_prunes_objects_inside_arrays_but_never_removes_an_item()
    {
        Omit("""{"rows":[{"a":"","b":1},{"c":null},null,"",[{"d":false}]]}""", AnalyticsFieldOmission.Empty)
            .ShouldBe("""{"rows":[{"b":1},{},null,"",[{}]]}""");
    }

    [Fact]
    public void Empty_drops_an_object_that_empties_and_may_empty_the_top_level()
    {
        Omit("""{"outer":{"inner":{"x":"","y":[]}},"keep":"v"}""", AnalyticsFieldOmission.Empty).ShouldBe("""{"keep":"v"}""");
        Omit("""{"a":"","b":{"c":false}}""", AnalyticsFieldOmission.Empty).ShouldBe("{}");
    }

    [Fact]
    public void Empty_keeps_every_number_and_non_empty_strings()
    {
        Omit("""{"a":0,"b":0.0,"c":-0,"d":" ","e":"0","f":true}""", AnalyticsFieldOmission.Empty).ShouldBe("""{"a":0,"b":0.0,"c":-0,"d":" ","e":"0","f":true}""");
    }

    [Fact]
    public void Null_drops_only_top_level_nulls()
    {
        Omit("""{"a":null,"b":"","c":false,"d":{"e":null},"f":[null]}""", AnalyticsFieldOmission.Null).ShouldBe("""{"b":"","c":false,"d":{"e":null},"f":[null]}""");
    }

    [Fact]
    public void The_default_omission_of_an_event_type_is_null()
    {
        new AnalyticsEventType("x", 1, "t").Omit.ShouldBe(AnalyticsFieldOmission.Null);
        (new AnalyticsEventType("x", 1, "t") with { Omit = AnalyticsFieldOmission.Empty }).Omit.ShouldBe(AnalyticsFieldOmission.Empty);
    }
}
