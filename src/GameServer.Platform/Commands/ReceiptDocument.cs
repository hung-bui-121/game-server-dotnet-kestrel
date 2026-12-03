using System.Buffers.Text;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;

namespace GameServer.Platform.Commands;

/// <summary>Committed aggregate revision recorded in a receipt.</summary>
public sealed record ReceiptAggregate(string AggregateId, long NewRev);

/// <summary>
/// Receipt <c>rcpt::{receiptId}</c> inserted in the same transaction as the state change (CMD-03, data-model.md). It exists to
/// detect a duplicate command and replay its result, and carries the outbox until the relay delivered it (slice 019 FR-002..FR-004):
/// every receipt is committed with <c>outboxPending = true</c>; the relay then removes the outbox and the relay fields and sets
/// the document expiry (<see cref="CommandSettings.EffectiveReceiptRetentionHours"/> after the commit) in one CAS mutation.
/// The receipt id is the key, never a stored field. Readers accept the <c>v0.7.0</c> shape too (FR-006).
/// </summary>
public sealed class ReceiptDocument
{
    public const string Collection = "receipts";
    public const string KeyPrefix = "rcpt::";

    /// <summary>Fields the relay removes once every outbox entry is delivered (FR-003).</summary>
    private static readonly string[] RelayFields = ["outbox", "outboxPending", "outboxAttempts", "outboxNextAttemptAtUtc", "outboxDeadLetter"];

    /// <summary>Fields a <c>v0.7.0</c> receipt stored that no reader needs (FR-002): removed by the same relay update.</summary>
    private static readonly string[] LegacyFields = ["receiptId", "gameId", "environmentId", "committedAt"];

    /// <summary>From the document key (<see cref="FromJson"/>) or the builder; never stored.</summary>
    [JsonIgnore]
    public string ReceiptId { get; internal set; } = string.Empty;

    public required string ActorId { get; init; }

    public required string ActorType { get; init; }

    public required string PlayerId { get; init; }

    public required string Operation { get; init; }

    public required string RequestId { get; init; }

    public required string BodyHash { get; init; }

    public required string ResultCode { get; init; }

    /// <summary>
    /// The module result bytes as unpadded base64url (no character JSON escapes, FR-005); a <c>v0.7.0</c> receipt holds padded
    /// standard base64. Read it with <see cref="ReceiptResultEncoding.Decode"/>.
    /// </summary>
    public required string ResultCompact { get; init; }

    public required string ConfigVersion { get; init; }

    public required Dictionary<string, int> SchemaVersions { get; init; }

    public required List<ReceiptAggregate> Aggregates { get; init; }

    public required List<string> ClaimKeys { get; init; }

    public required string CommittedAtUtc { get; init; }

    /// <summary>Stored only when it differs from <see cref="RequestId"/> (FR-002); read it through <see cref="EffectiveCorrelationId"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CorrelationId { get; init; }

    /// <summary>Entries still to deliver; empty once relayed (the stored field is then gone).</summary>
    public List<OutboxEntry> Outbox { get; init; } = [];

    /// <summary>True from the commit until the relay finished the receipt (absent afterwards, read as false).</summary>
    public bool OutboxPending { get; init; }

    /// <summary>Failed relay attempts (sweeper backoff, review M1); stored only after a failure.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int OutboxAttempts { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutboxNextAttemptAtUtc { get; init; }

    /// <summary>Relay gave up after the maximum attempts; needs operator attention. Such a receipt keeps its outbox and never expires.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OutboxDeadLetter { get; init; }

    [JsonIgnore]
    public string EffectiveCorrelationId => CorrelationId ?? RequestId;

    [JsonIgnore]
    public DateTimeOffset CommittedAt => AggregateDocumentSerializer.ParseTime(CommittedAtUtc);

    public static DocumentKey KeyFor(string receiptId) => new(Collection, KeyPrefix + receiptId);

    public JsonObject ToJson() => (JsonObject)JsonSerializer.SerializeToNode(this, GameServerJson.Options)!;

    /// <summary>Reads a stored receipt of either shape; the receipt id comes from <paramref name="key"/>.</summary>
    public static ReceiptDocument FromJson(DocumentKey key, JsonObject json)
    {
        if (key.Collection != Collection || !key.Key.StartsWith(KeyPrefix, StringComparison.Ordinal))
        {
            throw new ArgumentException($"{key} is not a receipt key ({Collection}/{KeyPrefix}{{receiptId}}).", nameof(key));
        }

        var receipt = json.Deserialize<ReceiptDocument>(GameServerJson.Options)
            ?? throw new InvalidOperationException($"Receipt document {key} is empty.");
        receipt.ReceiptId = key.Key[KeyPrefix.Length..];
        return receipt;
    }

    /// <summary><see cref="FromJson"/> of a stored document.</summary>
    public static ReceiptDocument FromStored(StoredDocument document) => FromJson(document.Key, document.Content);

    public static int SizeOf(JsonObject json) => Encoding.UTF8.GetByteCount(json.ToJsonString(GameServerJson.Options));

    /// <summary>
    /// Top-level fields of <paramref name="stored"/> the relay removes once every entry is delivered (FR-003): the outbox and
    /// relay fields, the <c>v0.7.0</c> fields no reader needs, and a <c>correlationId</c> equal to the request id. Only fields
    /// that exist are listed (a sub-document remove of a missing path fails); empty when the receipt was already finished.
    /// </summary>
    public static IReadOnlyList<string> FieldsRemovedOnRelay(JsonObject stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        var fields = RelayFields.Concat(LegacyFields).Where(stored.ContainsKey).ToList();
        if (stored["correlationId"] is JsonValue correlation
            && stored["requestId"] is JsonValue request
            && correlation.GetValueKind() == JsonValueKind.String
            && request.GetValueKind() == JsonValueKind.String
            && correlation.GetValue<string>() == request.GetValue<string>())
        {
            fields.Add("correlationId");
        }

        // A finished receipt has no relay field left; legacy fields alone never make it unfinished.
        return fields.Any(f => RelayFields.Contains(f, StringComparer.Ordinal)) ? fields : [];
    }

    /// <summary>True while <paramref name="stored"/> still waits for its relay (<c>outboxPending = true</c>, dead letters included).</summary>
    public static bool IsPending(JsonObject stored)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return stored["outboxPending"] is JsonValue pending && pending.GetValueKind() == JsonValueKind.True;
    }

    /// <summary>
    /// True when <paramref name="stored"/> is the receipt committed at <paramref name="committedAt"/>: a later command with the same
    /// receipt id (a resend after the replay window) replaces the document with another commit time (review r1 m2).
    /// </summary>
    public static bool IsCommittedAt(JsonObject stored, DateTimeOffset committedAt)
    {
        ArgumentNullException.ThrowIfNull(stored);
        return stored["committedAtUtc"] is JsonValue value
               && value.GetValueKind() == JsonValueKind.String
               && DateTimeOffset.TryParse(
                   value.GetValue<string>(),
                   CultureInfo.InvariantCulture,
                   DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                   out var storedAt)
               && storedAt == committedAt;
    }
}

/// <summary>
/// Encoding of <see cref="ReceiptDocument.ResultCompact"/> (FR-005, FG-040): unpadded base64url, whose JSON length is exactly
/// <see cref="EncodedLength"/> because the default JSON encoder escapes none of its characters.
/// </summary>
public static class ReceiptResultEncoding
{
    public static string Encode(ReadOnlySpan<byte> result) => Base64Url.EncodeToString(result);

    /// <summary>Decodes this version's unpadded base64url and the padded standard base64 of <c>v0.7.0</c> receipts (FR-006).</summary>
    public static byte[] Decode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        // '+' and '/' exist only in standard base64, which v0.7.0 always wrote padded; any other value decodes the same in both alphabets.
        return value.AsSpan().IndexOfAny('+', '/') >= 0
            ? Convert.FromBase64String(value)
            : Base64Url.DecodeFromChars(value.AsSpan().TrimEnd('='));
    }

    /// <summary>⌈4·<paramref name="resultBytes"/>/3⌉: characters (and JSON bytes) of an encoded result.</summary>
    public static long EncodedLength(long resultBytes) => ((4 * resultBytes) + 2) / 3;
}

/// <summary>Deterministic ids and hashes of the idempotency contract (CMD-01, CMD-02).</summary>
public static class ReceiptIds
{
    /// <summary>
    /// <c>base64url(SHA-256(actorId | playerId | operation | requestId))[0..32]</c>. The target player is part of the
    /// key so a GM reusing a requestId for another player never replays the first player's receipt.
    /// </summary>
    public static string Compute(string actorId, string playerId, string operation, string requestId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes($"{actorId}|{playerId}|{operation}|{requestId}"));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_')[..32];
    }

    /// <summary>Lower-case hex SHA-256 over the raw request bytes as received.</summary>
    public static string BodyHash(ReadOnlySpan<byte> body) => Convert.ToHexStringLower(SHA256.HashData(body));
}
