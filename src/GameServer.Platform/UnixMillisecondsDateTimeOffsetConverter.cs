using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GameServer.Platform;

/// <summary>
/// <see cref="DateTimeOffset"/> of compact aggregate state (slice 019 FR-030, FR-031, research R6): written as Unix milliseconds
/// (the offset is dropped, state times are UTC; ticks below one millisecond are cut), read from a number or from the ISO string
/// the standard format wrote, so an aggregate switched to compact reads its old documents without an upgrader. As a dictionary
/// key the value is the milliseconds as a string; an ISO key reads too.
/// </summary>
internal sealed class UnixMillisecondsDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType switch
        {
            JsonTokenType.Number => FromMilliseconds(reader.GetInt64()),
            JsonTokenType.String => reader.GetDateTimeOffset(),
            _ => throw new JsonException($"Expected a DateTimeOffset as Unix milliseconds or an ISO string, found {reader.TokenType}."),
        };

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value.ToUnixTimeMilliseconds());

    public override DateTimeOffset ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var text = reader.GetString() ?? throw new JsonException("A DateTimeOffset dictionary key is null.");
        return long.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var milliseconds)
            ? FromMilliseconds(milliseconds)
            : DateTimeOffset.Parse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal);
    }

    public override void WriteAsPropertyName(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WritePropertyName(value.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture));

    private static DateTimeOffset FromMilliseconds(long milliseconds)
    {
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }
        catch (ArgumentOutOfRangeException ex)
        {
            // Damage, not a bug: the serializer's read-failure classification expects a JsonException here.
            throw new JsonException($"{milliseconds} Unix milliseconds is outside the DateTimeOffset range.", ex);
        }
    }
}
