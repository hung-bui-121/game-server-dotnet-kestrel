using System.Text.Json;
using System.Text.Json.Nodes;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Persistence;

namespace GameServer.Modules.Identity;

/// <summary>
/// A stored identity mapping (slice 028 FR-012): the player that holds <paramref name="MappingKey"/>, when the mapping was linked (a login
/// mapping's <c>linkedAtUtc</c>, a moved claim's <c>reassignedAtUtc</c>; null for a claim that was never moved) and the provider
/// attributes kept with it.
/// </summary>
public sealed record IdentityMapping(string MappingKey, string PlayerId, DateTimeOffset? LinkedAtUtc, IReadOnlyDictionary<string, string> Attributes);

/// <summary>
/// Reads identity mappings (slice 028 FR-012) of both stored shapes: a provider login's <c>{playerId, linkedAtUtc, attributes}</c> and
/// an <c>identity.link</c> claim's <c>{receiptId, playerId, attributes, reassignedAtUtc?}</c>. Committed data (KV read), so a caller
/// that must serialize with a writer reads again in its transaction.
/// </summary>
public sealed class IdentityMappings(IKeyValueStore store)
{
    /// <summary>The mapping of <paramref name="mappingKey"/> (<c>provider:subject</c>), or null when no player holds it.</summary>
    public async Task<IdentityMapping?> GetAsync(string mappingKey, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(mappingKey);
        return From(await store.GetAsync(KeyOf(mappingKey), cancellationToken));
    }

    /// <summary>The document key of <paramref name="mappingKey"/> in the identities collection.</summary>
    public static DocumentKey KeyOf(string mappingKey) => new(IdentityCollections.Identities, mappingKey);

    /// <summary>The mapping a stored identities document holds; null for no document or one without a player.</summary>
    internal static IdentityMapping? From(StoredDocument? document)
    {
        if (document?.Content["playerId"] is not JsonValue player || !player.TryGetValue<string>(out var playerId) || playerId.Length == 0)
        {
            return null;
        }

        var linked = Text(document.Content["reassignedAtUtc"]) ?? Text(document.Content["linkedAtUtc"]);
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (document.Content["attributes"] is JsonObject stored)
        {
            foreach (var (name, value) in stored)
            {
                if (Text(value) is { } text)
                {
                    attributes[name] = text;
                }
            }
        }

        return new IdentityMapping(document.Key.Key, playerId, linked is null ? null : AggregateDocumentSerializer.ParseTime(linked), attributes);
    }

    private static string? Text(JsonNode? node) =>
        node is JsonValue value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;
}
