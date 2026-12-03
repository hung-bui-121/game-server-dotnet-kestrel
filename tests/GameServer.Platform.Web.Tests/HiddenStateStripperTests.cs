using System.Text;
using System.Text.Json;
using GameServer.Platform.Aggregates;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 020 review r1 M1: hidden members are removed from stored state JSON before another player's state is deserialized — nested
/// members, collection elements and dictionary values (transparent in member paths), in both state formats.
/// </summary>
public sealed class HiddenStateStripperTests
{
    public sealed record Inner
    {
        public string Secret { get; init; } = "default";

        public int Shown { get; init; }
    }

    public sealed record Outer
    {
        public Inner? Active { get; init; }

        public IReadOnlyList<Inner> Items { get; init; } = [];

        public IReadOnlyDictionary<string, Inner> ByKey { get; init; } = new Dictionary<string, Inner>();

        public IReadOnlyList<string> Tags { get; init; } = ["default"];

        public string Name { get; init; } = string.Empty;
    }

    private static readonly Outer Stored = new()
    {
        Active = new Inner { Secret = "a", Shown = 1 },
        Items = [new Inner { Secret = "b", Shown = 2 }, new Inner { Secret = "c", Shown = 3 }],
        ByKey = new Dictionary<string, Inner> { ["k"] = new Inner { Secret = "d", Shown = 4 } },
        Tags = ["t1"],
        Name = "kept",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Hidden_members_come_back_as_their_defaults_wherever_they_are(bool compact)
    {
        var options = compact ? GameServerJson.CompactStorage : GameServerJson.Options;
        var json = JsonSerializer.SerializeToUtf8Bytes(Stored, options);

        var stripped = HiddenStateStripper.Strip(json, typeof(Outer), ["Active.Secret", "Items.Secret", "ByKey.Secret", "Tags"]);
        var state = JsonSerializer.Deserialize<Outer>(stripped, options)!;

        state.Active.ShouldBe(new Inner { Shown = 1 });
        state.Items.ShouldBe([new Inner { Shown = 2 }, new Inner { Shown = 3 }]);
        state.ByKey["k"].ShouldBe(new Inner { Shown = 4 });
        state.Tags.ShouldBe(["default"]);
        state.Name.ShouldBe("kept");
        Encoding.UTF8.GetString(stripped).ShouldNotContain("\"secret\"");
    }

    [Fact]
    public void Nothing_to_remove_returns_the_same_bytes_and_unknown_paths_are_ignored()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(Stored, GameServerJson.Options);

        HiddenStateStripper.Strip(json, typeof(Outer), []).ShouldBeSameAs(json);
        JsonSerializer.Deserialize<Outer>(HiddenStateStripper.Strip(json, typeof(Outer), ["Nope", "Active.Nope"]), GameServerJson.Options)!
            .Active.ShouldBe(Stored.Active);
    }

    public sealed record Defaults(string Positional, string? NullablePositional, string DefaultedPositional = "d")
    {
        public required string Required { get; init; }

        public string NullByDefault { get; init; } = null!;

        public string Initialized { get; init; } = string.Empty;

        public string? Nullable { get; init; }

        public IReadOnlyList<Inner> Items { get; init; } = null!;

        public int Number { get; init; }
    }

    /// <summary>A constructor that refuses default arguments: no default instance can be built.</summary>
    public sealed class Guarded
    {
        public Guarded(string name)
        {
            ArgumentException.ThrowIfNullOrEmpty(name);
            Name = name;
        }

        public string Name { get; }

        public string NullByDefault { get; init; } = null!;
    }

    [Theory]
    [InlineData("Required", "is required")]
    [InlineData("Positional", "is a constructor parameter of a non-nullable reference type without a default value")]
    [InlineData("NullByDefault", "is a non-nullable reference member whose default is null")]
    [InlineData("Items", "is a non-nullable reference member whose default is null")]
    [InlineData("NullablePositional", null)]
    [InlineData("DefaultedPositional", null)]
    [InlineData("Initialized", null)]
    [InlineData("Nullable", null)]
    [InlineData("Number", null)]
    [InlineData("Nope", null)]
    public void Members_that_cannot_come_back_as_a_usable_default_are_named(string path, string? reason) =>
        HiddenStateStripper.Unstrippable(typeof(Defaults), path).ShouldBe(reason);

    [Fact]
    public void A_nested_member_whose_default_is_null_is_named_and_an_unbuildable_type_is_not_guessed()
    {
        HiddenStateStripper.Unstrippable(typeof(Outer), "Active.Secret").ShouldBeNull("Inner.Secret has an initializer");
        HiddenStateStripper.Unstrippable(typeof(Guarded), nameof(Guarded.NullByDefault)).ShouldBeNull(
            "review r2 m3: the rule names a member only when it can build a default instance; Guarded's constructor refuses null");
    }

    [Fact]
    public void A_null_nested_object_is_left_alone()
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(Stored with { Active = null }, GameServerJson.Options);

        JsonSerializer.Deserialize<Outer>(HiddenStateStripper.Strip(json, typeof(Outer), ["Active.Secret"]), GameServerJson.Options)!
            .Active.ShouldBeNull();
    }
}
