using System.Buffers.Text;
using System.Text;
using System.Text.Json.Nodes;
using GameServer.Actors;
using GameServer.Errors;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 019 T002, T003 (FR-002, FR-005, FR-006, FG-040): readers accept the <c>v0.7.0</c> receipt shape and both result alphabets, the
/// relay strips exactly the fields no reader needs, and a result of the largest size made of the bytes JSON escapes worst still fits
/// what the startup cross rule promised.
/// </summary>
public sealed class ReceiptCompatibilityTests
{
    private const string ReceiptId = "AbCdEfGhIjKlMnOpQrStUvWxYz012345";

    /// <summary>Bytes whose standard base64 is <c>++++</c>, each <c>+</c> escaped to six bytes by the default JSON encoder.</summary>
    private static readonly byte[] WorstTriplet = [0xFB, 0xEF, 0xBE];

    /// <summary>A receipt exactly as <c>v0.7.0</c> stored it: every field, the computed time, standard padded base64 with an escaped '+'.</summary>
    private const string V070Receipt = """
        {"receiptId":"AbCdEfGhIjKlMnOpQrStUvWxYz012345","gameId":"sample","environmentId":"dev","actorId":"p_0001","actorType":"player",
        "playerId":"p_0001","operation":"sample.shop_buy","requestId":"00000000-0000-4000-8000-000000000001",
        "bodyHash":"4f53cda18c2baa0c0354bb5f9a3ecbe5ed12ab4d8e11ba873c2f11161202b945","resultCode":"OK","resultCompact":"+/v+/w==",
        "configVersion":"cfg-7","schemaVersions":{"wallet":1},"aggregates":[{"aggregateId":"wallet","newRev":3}],"claimKeys":[],
        "committedAtUtc":"2026-11-02T10:00:00.000Z",
        "outbox":[{"entryId":"AbCdEfGhIjKlMnOpQrStUvWxYz012345:0","kind":"ledger","payload":{"playerId":"p_0001","delta":5}}],
        "outboxPending":true,"correlationId":"00000000-0000-4000-8000-000000000001","outboxAttempts":0,"outboxNextAttemptAtUtc":null,
        "outboxDeadLetter":false,"committedAt":"2026-11-02T10:00:00+00:00"}
        """;

    private static DocumentKey Key => ReceiptDocument.KeyFor(ReceiptId);

    [Fact]
    public void A_v070_receipt_reads_with_its_id_from_the_key_and_its_standard_base64_result()
    {
        var receipt = ReceiptDocument.FromJson(Key, JsonNode.Parse(V070Receipt)!.AsObject());

        receipt.ReceiptId.ShouldBe(ReceiptId);
        receipt.Operation.ShouldBe("sample.shop_buy");
        receipt.CommittedAt.ShouldBe(new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero));
        receipt.EffectiveCorrelationId.ShouldBe("00000000-0000-4000-8000-000000000001");
        receipt.Outbox.ShouldHaveSingleItem().Kind.ShouldBe("ledger");
        receipt.OutboxPending.ShouldBeTrue();
        ReceiptResultEncoding.Decode(receipt.ResultCompact).ShouldBe(new byte[] { 0xFB, 0xFB, 0xFE, 0xFF });
    }

    [Fact]
    public void A_slim_receipt_without_correlation_id_correlates_with_its_request_id()
    {
        var slim = JsonNode.Parse(V070Receipt)!.AsObject();
        foreach (var field in ReceiptDocument.FieldsRemovedOnRelay(slim))
        {
            slim.Remove(field);
        }

        slim.ContainsKey("correlationId").ShouldBeFalse();
        var receipt = ReceiptDocument.FromJson(Key, slim);

        receipt.CorrelationId.ShouldBeNull();
        receipt.EffectiveCorrelationId.ShouldBe(receipt.RequestId);
        receipt.Outbox.ShouldBeEmpty();
        receipt.OutboxPending.ShouldBeFalse();
    }

    [Fact]
    public void The_relay_strips_the_relay_fields_the_v070_fields_and_a_correlation_id_equal_to_the_request_id()
    {
        var stored = JsonNode.Parse(V070Receipt)!.AsObject();

        ReceiptDocument.FieldsRemovedOnRelay(stored).Order(StringComparer.Ordinal).ShouldBe(
        [
            "committedAt", "correlationId", "environmentId", "gameId", "outbox", "outboxAttempts", "outboxDeadLetter",
            "outboxNextAttemptAtUtc", "outboxPending", "receiptId",
        ]);

        stored["correlationId"] = "trace-1";
        ReceiptDocument.FieldsRemovedOnRelay(stored).ShouldNotContain("correlationId");
    }

    /// <summary>Already finished receipts (no relay field left) are left as they are: no update, no new expiry (FR-006).</summary>
    [Fact]
    public void A_finished_receipt_has_nothing_to_strip()
    {
        var stored = JsonNode.Parse(V070Receipt)!.AsObject();
        foreach (var field in new[] { "outbox", "outboxPending", "outboxAttempts", "outboxNextAttemptAtUtc", "outboxDeadLetter" })
        {
            stored.Remove(field);
        }

        ReceiptDocument.FieldsRemovedOnRelay(stored).ShouldBeEmpty();
    }

    [Fact]
    public void A_receipt_under_another_key_is_refused()
    {
        Should.Throw<ArgumentException>(() =>
            ReceiptDocument.FromJson(new DocumentKey("players", "p_0001"), JsonNode.Parse(V070Receipt)!.AsObject()));
    }

    /// <summary>Every length modulo 3 and every byte value: both alphabets, padded or not, decode to the same bytes.</summary>
    [Fact]
    public void Both_alphabets_decode_to_the_committed_bytes()
    {
        var random = new Random(19);
        for (var length = 0; length <= 64; length++)
        {
            var bytes = new byte[length];
            random.NextBytes(bytes);
            if (length >= 3)
            {
                WorstTriplet.CopyTo(bytes, 0);
            }

            var url = ReceiptResultEncoding.Encode(bytes);
            url.ShouldNotContain("=");
            url.ShouldNotContain("+");
            url.ShouldNotContain("/");
            url.Length.ShouldBe((int)ReceiptResultEncoding.EncodedLength(length));

            ReceiptResultEncoding.Decode(url).ShouldBe(bytes);
            ReceiptResultEncoding.Decode(Convert.ToBase64String(bytes)).ShouldBe(bytes);
            ReceiptResultEncoding.Decode(Base64Url.EncodeToString(bytes).PadRight((length + 2) / 3 * 4, '=')).ShouldBe(bytes);
        }
    }

    /// <summary>
    /// FR-005 worst case: at the smallest and the largest allowed result size, a result made of the bytes whose standard base64 JSON
    /// escapes (a '+' became <c>+</c>) commits within <c>⌈4R/3⌉ + overhead</c>, the cross rule's promise; the old encoding did not.
    /// </summary>
    [Theory]
    [InlineData(CommandSettings.MinResultCompactMaxBytes)]
    [InlineData(512)]
    [InlineData(CommandSettings.MaxResultCompactMaxBytes)]
    public void A_worst_case_result_of_the_largest_allowed_size_fits_the_promised_receipt(int resultBytes)
    {
        var result = new byte[resultBytes];
        for (var i = 0; i < resultBytes; i++)
        {
            result[i] = WorstTriplet[i % 3];
        }

        var settings = new CommandSettings { ResultCompactMaxBytes = resultBytes };
        var promised = (int)ReceiptResultEncoding.EncodedLength(resultBytes) + CommandSettings.ReceiptOverheadBytes;
        settings.ReceiptMaxBytes = Math.Max(promised, CommandSettings.MinReceiptMaxBytes);
        settings.Validate().ShouldBeEmpty();

        var receipt = ReceiptBuilder.Build(LargestFrameworkInputs(result)).ToJson();

        var stored = ReceiptDocument.SizeOf(receipt);
        stored.ShouldBeLessThanOrEqualTo(promised);
        CommitRules.CheckReceiptSize("sample.worst_case", stored, settings).ShouldBeNull();
        ReceiptResultEncoding.Decode(receipt["resultCompact"]!.GetValue<string>()).ShouldBe(result);

        // The standard alphabet of v0.7.0: every '+' is six JSON bytes, far beyond what the rule reserved.
        var escaped = Encoding.UTF8.GetByteCount(JsonValue.Create(Convert.ToBase64String(result))!.ToJsonString(GameServerJson.Options)) - 2;
        escaped.ShouldBeGreaterThan((int)ReceiptResultEncoding.EncodedLength(resultBytes) * 2);
    }

    /// <summary>
    /// The framework's own fields at realistic upper lengths, an empty outbox (outbox entries are measured separately at commit) and
    /// a correlation id that differs from the request id, the costliest shape of the fixed part.
    /// </summary>
    private static ReceiptInputs LargestFrameworkInputs(byte[] result)
    {
        const string actor = "p_0123456789abcdef0123456789abcdef";
        const string requestId = "00000000-0000-4000-8000-000000000001";
        return new ReceiptInputs(
            ReceiptIds.Compute(actor, actor, "economy.adjust_resource", requestId),
            actor,
            ActorType.Player,
            actor,
            "economy.adjust_resource",
            requestId,
            ReceiptIds.BodyHash([1, 2, 3]),
            CoreErrorCodes.CommandOutputTooLarge,
            result,
            "cfg-2026-11-02T10-00-00Z-0123456789abcdef",
            [],
            [new ReceiptAggregate("wallet", long.MaxValue), new ReceiptAggregate("inventory", long.MaxValue)],
            [new DocumentKey("economy_claims", "p_0123456789abcdef0123456789abcdef::claim-key-of-a-reasonable-length")],
            [],
            "trace-0123456789abcdef0123456789abcdef",
            new DateTimeOffset(2026, 11, 2, 10, 0, 0, TimeSpan.Zero));
    }
}
