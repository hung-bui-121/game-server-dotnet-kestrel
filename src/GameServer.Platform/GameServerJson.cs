using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameServer.Platform;

/// <summary>JSON settings shared by documents, config files and GM API.</summary>
public static class GameServerJson
{
    public static JsonSerializerOptions Options { get; } = Create();

    /// <summary>
    /// The state of a compact aggregate (<c>StateFormat.Compact</c>, slice 019 FR-030): <see cref="Options"/> plus members equal to
    /// their default left out and <see cref="DateTimeOffset"/> (also nullable) written as Unix milliseconds; reads accept ISO strings.
    /// </summary>
    public static JsonSerializerOptions CompactStorage { get; } = CreateCompactStorage();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            WriteIndented = false,
        };
        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        options.MakeReadOnly(populateMissingResolver: true);
        return options;
    }

    private static JsonSerializerOptions CreateCompactStorage()
    {
        // The copy keeps the naming policy, the enum converter and the resolver; Nullable<DateTimeOffset> uses the converter below.
        var options = new JsonSerializerOptions(Options)
        {
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault,
        };
        options.Converters.Add(new UnixMillisecondsDateTimeOffsetConverter());
        options.MakeReadOnly();
        return options;
    }
}
