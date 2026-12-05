using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using GameServer.Time;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Options;

namespace GameServer.Modules.Identity;

/// <summary>
/// Seals and opens link conflict tickets (slice 028 FR-020, decision D-C) with the deployment's shared Data Protection key ring, so a
/// ticket issued by one instance opens on every instance of the same game and environment and on no other. Authenticated encryption:
/// the client cannot read the holder's id nor edit any field. The expiry is in the payload (from <see cref="IClock"/>) and is checked by
/// the caller with its own clock; opening checks only the seal and the caller. The expiry is set once, when the 409 of
/// <c>identity.link</c> proves the credential; <see cref="Refresh"/> re-binds the holder's epoch and keeps it (review r1 M1), so a proof
/// is usable at most <c>Identity:LinkConflict:TicketSeconds</c> after its verification however often the summary is read.
/// </summary>
internal sealed class LinkConflictTickets
{
    /// <summary>
    /// Data Protection purpose; a new payload shape or meaning gets a new version. v2 (review r1 M1): the expiry is the one set at link
    /// time, never extended — a v1 ticket (whose expiry a summary call renewed) does not open.
    /// </summary>
    public const string Purpose = "gameserver.identity.link-conflict.v2";

    /// <summary>Longest ticket on the wire (FR-022): longer input is refused with 400 before any work.</summary>
    public const int MaxLength = 1024;

    private readonly IDataProtector _protector;
    private readonly IClock _clock;
    private readonly TimeSpan _lifetime;

    public LinkConflictTickets(IDataProtectionProvider dataProtection, IClock clock, IOptions<IdentityOptions> options)
    {
        ArgumentNullException.ThrowIfNull(dataProtection);
        _protector = dataProtection.CreateProtector(Purpose);
        _clock = clock;
        _lifetime = TimeSpan.FromSeconds(options.Value.LinkConflict.TicketSeconds);
    }

    /// <summary>
    /// A ticket for <paramref name="callerId"/>, valid <c>Identity:LinkConflict:TicketSeconds</c> from now: only where the caller just
    /// proved the credential (the 409 of <c>identity.link</c>).
    /// </summary>
    public string Seal(string callerId, string mappingKey, string holderId, long holderSessionEpoch) =>
        Seal(callerId, mappingKey, holderId, holderSessionEpoch, _clock.UtcNow + _lifetime);

    /// <summary>
    /// <paramref name="ticket"/> re-bound to the holder's current <paramref name="holderSessionEpoch"/> with its own expiry (FR-032,
    /// review r1 M1): reading the summary never extends how long the proof of the credential lasts.
    /// </summary>
    public string Refresh(LinkConflictTicket ticket, long holderSessionEpoch)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        return Seal(ticket.CallerId, ticket.MappingKey, ticket.HolderId, holderSessionEpoch, ticket.ExpiresAtUtc);
    }

    private string Seal(string callerId, string mappingKey, string holderId, long holderSessionEpoch, DateTimeOffset expiresAtUtc)
    {
        ArgumentException.ThrowIfNullOrEmpty(callerId);
        ArgumentException.ThrowIfNullOrEmpty(mappingKey);
        ArgumentException.ThrowIfNullOrEmpty(holderId);
        if (string.Equals(callerId, holderId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("A link conflict ticket names another player as the holder than the caller (slice 028 FR-020).");
        }

        var payload = new Payload(
            callerId, mappingKey, ProviderIdentities.ProviderOf(mappingKey), holderId, holderSessionEpoch, expiresAtUtc.ToUnixTimeMilliseconds());
        var ticket = Base64Url.EncodeToString(_protector.Protect(JsonSerializer.SerializeToUtf8Bytes(payload)));
        return ticket.Length <= MaxLength
            ? ticket
            : throw new InvalidOperationException($"A link conflict ticket has {ticket.Length} characters, above {MaxLength} (slice 028 FR-020).");
    }

    /// <summary>
    /// The ticket's content when it is sealed by this deployment for this purpose and for <paramref name="callerId"/>; null for an empty,
    /// forged, edited or unreadable ticket and for one of another caller. Expiry is not checked here.
    /// </summary>
    public LinkConflictTicket? Open(string? ticket, string callerId)
    {
        ArgumentException.ThrowIfNullOrEmpty(callerId);
        if (string.IsNullOrEmpty(ticket) || ticket.Length > MaxLength)
        {
            return null;
        }

        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(_protector.Unprotect(Base64Url.DecodeFromChars(ticket)));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException or JsonException)
        {
            return null;
        }

        if (payload is null
            || !string.Equals(payload.CallerId, callerId, StringComparison.Ordinal)
            || string.IsNullOrEmpty(payload.MappingKey)
            || string.IsNullOrEmpty(payload.Provider)
            || string.IsNullOrEmpty(payload.HolderId)
            || string.Equals(payload.HolderId, callerId, StringComparison.Ordinal))
        {
            return null;
        }

        return new LinkConflictTicket(
            payload.CallerId,
            payload.MappingKey,
            payload.Provider,
            payload.HolderId,
            payload.HolderSessionEpoch,
            DateTimeOffset.FromUnixTimeMilliseconds(payload.ExpiresAtUtcMs));
    }

    private sealed record Payload(string CallerId, string MappingKey, string Provider, string HolderId, long HolderSessionEpoch, long ExpiresAtUtcMs);
}
