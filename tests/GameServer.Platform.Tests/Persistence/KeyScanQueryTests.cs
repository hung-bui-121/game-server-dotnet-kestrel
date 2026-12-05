using GameServer.Platform.Persistence;
using Shouldly;

namespace GameServer.Platform.Tests.Persistence;

/// <summary>Validation of <see cref="KeyScanQuery"/> (slice 025 T020, FR-011).</summary>
public sealed class KeyScanQueryTests
{
    [Theory]
    [InlineData("")]
    [InlineData("bad name")]
    [InlineData("a;drop")]
    public void An_invalid_collection_is_refused_naming_it(string collection)
    {
        var ex = Should.Throw<ArgumentException>(() => new KeyScanQuery(collection, "p").Validate());

        ex.ParamName.ShouldBe("collection");
    }

    [Fact]
    public void A_null_prefix_is_refused()
    {
        var ex = Should.Throw<ArgumentNullException>(() => new KeyScanQuery("docs", null!).Validate());

        ex.ParamName.ShouldBe("Prefix");
    }

    [Fact]
    public void A_prefix_is_measured_in_utf8_bytes()
    {
        // 125 two-byte characters = 250 bytes (valid); one more ASCII byte makes 251.
        var twoByte = new string('é', 125);
        new KeyScanQuery("docs", twoByte).Validate();

        var ex = Should.Throw<ArgumentException>(() => new KeyScanQuery("docs", twoByte + "a").Validate());
        ex.ParamName.ShouldBe("Prefix");
        Should.Throw<ArgumentException>(() => new KeyScanQuery("docs", new string('a', KeyScanQuery.MaxPrefixBytes + 1)).Validate());
    }

    [Fact]
    public void The_empty_prefix_scans_the_whole_collection_and_is_the_default()
    {
        new KeyScanQuery("docs").Prefix.ShouldBe(string.Empty);
        new KeyScanQuery("docs").Validate();
        new KeyScanQuery("pa_wallet", new string('a', KeyScanQuery.MaxPrefixBytes)).Validate();
    }
}
