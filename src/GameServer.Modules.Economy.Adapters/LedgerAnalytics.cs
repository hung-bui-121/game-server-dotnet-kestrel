using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameServer.Analytics;
using GameServer.Platform;
using GameServer.Platform.Analytics;
using GameServer.Platform.Outbox;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GameServer.Modules.Economy;

/// <summary>
/// Slice 019 FR-012: the ledger is written only to analytics, so a shared deployment (anything but Development/Test) with
/// economy and inactive analytics would acknowledge every resource change without a record. Validates
/// <see cref="AnalyticsOptions"/> next to the platform validator: the line joins the one serve startup report and provision
/// mode, which never validates analytics (FR-030), is not affected.
/// </summary>
internal sealed class LedgerAnalyticsRequirement(AnalyticsActivation activation, GameServerOptions gameServer) : IValidateOptions<AnalyticsOptions>
{
    public ValidateOptionsResult Validate(string? name, AnalyticsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (gameServer.AllowsDevelopmentTools || activation.IsActive(options))
        {
            return ValidateOptionsResult.Success;
        }

        return ValidateOptionsResult.Fail(
            $"[economy] the ledger is written to analytics, which is not active in '{gameServer.DeploymentEnvironment}' " +
            $"(deployment {gameServer.EnvironmentId}): every resource change would commit without a ledger record. " +
            "Fix: call AddAnalyticsFiles() on the game server builder (or register an IAnalyticsSink) and keep " +
            $"{AnalyticsOptions.EnabledKey}=true.");
    }
}

/// <summary>
/// Compatibility consumer of outbox kind <c>ledger</c> (slice 019 FR-011, research R5): a receipt committed by <c>v0.7.0</c>
/// and still pending across the upgrade holds <see cref="LedgerEntry"/> payloads. Each is delivered as the
/// <see cref="EconomyAnalytics.Ledger"/> event through the platform analytics consumer (same entry id, so the same event id on
/// every retry), instead of being dead-lettered for want of a consumer. To be removed once no such receipt can be pending.
/// A <c>v0.7.0</c> external reference may be a store purchase token, which analytics never carries (LOG-05): it is written as
/// its digest <c>h:{first 32 hex of SHA-256}</c>.
/// </summary>
internal sealed class LegacyLedgerOutboxConsumer(IOutboxConsumer analytics, ILogger<LegacyLedgerOutboxConsumer> logger) : IOutboxConsumer
{
    /// <summary>The outbox kind <c>v0.7.0</c> economy wrote for each resource change.</summary>
    public const string LegacyKind = "ledger";

    /// <summary>Hex characters of the reference digest (128 bits, as the payment record's token digest).</summary>
    private const int DigestHexLength = 32;

    public string Kind => LegacyKind;

    public Task HandleAsync(OutboxDelivery delivery, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        if (!TryRead(delivery.Entry, out var entry))
        {
            // Thrown like a malformed analytics payload: the relay records the attempt and dead-letters it in the end.
            logger.LogError("Legacy ledger outbox entry {EntryId} has a malformed payload; it is retried and dead-lettered.", delivery.Entry.EntryId);
            throw new InvalidOperationException($"Legacy ledger outbox entry {delivery.Entry.EntryId} has a malformed payload.");
        }

        var type = EconomyAnalytics.Ledger;
        var fields = EconomyAnalytics.Fields(
            entry.PlayerId,
            entry.ActorId,
            new LedgerSource(entry.SourceType, Digest(entry.ExternalReference), entry.OrderId),
            entry.Resource,
            entry.Delta,
            entry.BalanceAfter);
        var payload = JsonSerializer.SerializeToNode(new AnalyticsOutboxEvent(type.Name, type.SchemaVersion, type.TimeField, fields), GameServerJson.Options);
        var converted = delivery with { Entry = new OutboxEntry(delivery.Entry.EntryId, AnalyticsOutbox.Kind, payload) };
        return analytics.HandleAsync(converted, cancellationToken);
    }

    private static string? Digest(string? reference) =>
        string.IsNullOrEmpty(reference) ? null : "h:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(reference)))[..DigestHexLength];

    private static bool TryRead(OutboxEntry outboxEntry, out LedgerEntry entry)
    {
        entry = null!;
        try
        {
            if (outboxEntry.Payload?.Deserialize<LedgerEntry>(GameServerJson.Options) is not { SourceType: not null, Resource: not null, ActorId: not null } read)
            {
                return false;
            }

            entry = read;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
