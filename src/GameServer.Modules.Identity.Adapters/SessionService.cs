using System.Text.Json.Nodes;
using GameServer.Platform;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Caching;
using GameServer.Platform.Persistence;
using GameServer.Time;
using Microsoft.Extensions.Options;

namespace GameServer.Modules.Identity;

/// <summary>The stored session of a token that matches it (data-model.md, <c>sessions</c>).</summary>
public sealed record SessionRecord(string TokenHash, string PlayerId, long Epoch, DateTimeOffset CreatedAt, DateTimeOffset LastTouchAt, StoredDocument Document);

public enum SessionStatus
{
    /// <summary>The player's session document holds this token and has not expired.</summary>
    Valid,

    /// <summary>
    /// The player's session document holds the next login's token and names this one as the token it replaced (FR-041, review
    /// r1 M3). Only the token right before the current one gets this answer.
    /// </summary>
    Replaced,

    /// <summary>
    /// Not a session token, no session document, the session expired, or a token the player's session neither holds nor
    /// replaced (an older or a forged one: the answer must not tell that the player has a session).
    /// </summary>
    Unknown,
}

/// <summary>Outcome of <see cref="SessionService.ValidateAsync"/>; <see cref="Session"/> is set only when <see cref="Status"/> is Valid.</summary>
public sealed record SessionValidation(SessionStatus Status, SessionRecord? Session)
{
    public static readonly SessionValidation Unknown = new(SessionStatus.Unknown, null);

    public static readonly SessionValidation Replaced = new(SessionStatus.Replaced, null);
}

/// <summary>
/// One session document per player (IDN-08, FG-053): key = player id, content <c>{playerId, tokenHash, previousTokenHash?, epoch,
/// createdAtUtc, lastTouchAtUtc}</c>; a login overwrites it and keeps the hash it replaced as <c>previousTokenHash</c>, so the
/// token right before the current one is answered as replaced and any other (older or forged) token as unknown: a forged
/// <c>{playerId}.{random}</c> learns nothing about the player's session (review r1 M3). Sliding 30-day and absolute 90-day
/// expiry, lazy touch, per-instance cache ≤ 60 s keyed by token hash. Tokens are never logged or stored in clear.
/// <c>playerId</c> stays in the content: the account purge finds <c>sessions</c> documents by that field (Remove treatment),
/// which also covers the pre-019 documents keyed by token hash until they expire.
/// </summary>
public sealed class SessionService
{
    public const string Collection = "sessions";

    private const string TokenHashField = "tokenHash";
    private const string PreviousTokenHashField = "previousTokenHash";

    /// <summary>
    /// Attempts of a login write or a logout removal against concurrent changes of the same document (another login, a touch).
    /// Each conflict means another write of that player's session succeeded in between; five in a row means the player is
    /// hammering logins from several devices at once.
    /// </summary>
    private const int MaxWriteAttempts = 5;

    private readonly IKeyValueStore _store;
    private readonly IClock _clock;
    private readonly IdentityOptions _options;
    private readonly ExpiringCache<string, SessionRecord> _cache;

    public SessionService(IKeyValueStore store, IClock clock, IOptions<IdentityOptions> options)
    {
        _store = store;
        _clock = clock;
        _options = options.Value;
        _cache = new ExpiringCache<string, SessionRecord>(clock, TimeSpan.FromSeconds(_options.CacheSeconds));
    }

    public static DocumentKey KeyOf(string playerId) => new(Collection, playerId);

    /// <summary>
    /// Writes the player's session for a login that raised the profile epoch to <paramref name="epoch"/>, keeping the hash of the
    /// session it replaces as <c>previousTokenHash</c>. A stored session with a higher epoch belongs to a later login that already
    /// won: it is kept and the returned token is never stored, so of two concurrent logins only the one with the current epoch ends
    /// up usable (edge case "two logins at the same time"; the other token answers UNAUTHENTICATED).
    /// </summary>
    public async Task<(string Token, DateTimeOffset ExpiresAt)> CreateAsync(string playerId, long epoch, CancellationToken cancellationToken)
    {
        var token = SessionTokens.New(playerId);
        var now = _clock.UtcNow;
        var expiresAt = ExpiresAt(now, now);
        var tokenHash = SessionTokens.HashOf(token);
        var key = KeyOf(playerId);
        for (var attempt = 1; attempt <= MaxWriteAttempts; attempt++)
        {
            var existing = await _store.GetAsync(key, cancellationToken);
            if (existing is not null && (JsonNumbers.ToInt64(existing.Content["epoch"]) ?? 0) > epoch)
            {
                return (token, expiresAt);
            }

            var document = new JsonObject { ["playerId"] = playerId, [TokenHashField] = tokenHash };
            if (existing is not null && HashAt(existing.Content, TokenHashField) is { } replacedHash)
            {
                document[PreviousTokenHashField] = replacedHash;
            }

            document["epoch"] = epoch;
            document["createdAtUtc"] = AggregateDocumentSerializer.FormatTime(now);
            document["lastTouchAtUtc"] = AggregateDocumentSerializer.FormatTime(now);
            var written = existing is null
                ? await _store.InsertAsync(key, document, expiresAt - now, cancellationToken)
                : await _store.ReplaceAsync(existing, document, expiresAt - now, cancellationToken);
            if (written)
            {
                return (token, expiresAt);
            }
        }

        throw new InvalidOperationException(
            $"Session of player {playerId} changed concurrently {MaxWriteAttempts} times while login epoch {epoch} wrote it; the login fails, a retry logs in again.");
    }

    /// <summary>
    /// <see cref="SessionStatus.Valid"/> with the session when the token is the player's current one and has not expired (sliding
    /// or absolute); <see cref="SessionStatus.Replaced"/> when the player's document names it as the token the current one
    /// replaced (constant-time compares); otherwise Unknown.
    /// </summary>
    public async Task<SessionValidation> ValidateAsync(string token, CancellationToken cancellationToken)
    {
        if (!SessionTokens.TryGetPlayerId(token, out var playerId))
        {
            return SessionValidation.Unknown;
        }

        var tokenHash = SessionTokens.HashOf(token);
        if (!_cache.TryGet(tokenHash, out var record))
        {
            var document = await _store.GetAsync(KeyOf(playerId), cancellationToken);
            if (document is null || HashAt(document.Content, TokenHashField) is not { } storedHash)
            {
                // No session, or a document without a readable hash (a fresh login overwrites it).
                return SessionValidation.Unknown;
            }

            if (!SessionTokens.HashesEqual(storedHash, tokenHash))
            {
                return HashAt(document.Content, PreviousTokenHashField) is { } previousHash && SessionTokens.HashesEqual(previousHash, tokenHash)
                    ? SessionValidation.Replaced
                    : SessionValidation.Unknown;
            }

            record = new SessionRecord(
                tokenHash,
                playerId,
                JsonNumbers.ToInt64(document.Content["epoch"]) ?? 0,
                AggregateDocumentSerializer.ParseTime(document.Content["createdAtUtc"]!.GetValue<string>()),
                AggregateDocumentSerializer.ParseTime(document.Content["lastTouchAtUtc"]!.GetValue<string>()),
                document);
            _cache.Set(tokenHash, record);
        }

        return ExpiresAt(record.CreatedAt, record.LastTouchAt) > _clock.UtcNow ? new SessionValidation(SessionStatus.Valid, record) : SessionValidation.Unknown;
    }

    /// <summary>
    /// Extends the sliding expiry when the last touch is older than the touch interval (best effort). CAS on the document read
    /// with the matching hash: a session replaced since is never touched.
    /// </summary>
    public async Task TouchIfDueAsync(SessionRecord record, CancellationToken cancellationToken)
    {
        var now = _clock.UtcNow;
        if (now - record.LastTouchAt < TimeSpan.FromHours(_options.TouchAfterHours))
        {
            return;
        }

        var content = (JsonObject)record.Document.Content.DeepClone();
        content["lastTouchAtUtc"] = AggregateDocumentSerializer.FormatTime(now);
        var expiresAt = ExpiresAt(record.CreatedAt, now);

        // Touched or changed by someone else: either way the cached document is stale.
        await _store.ReplaceAsync(record.Document, content, expiresAt - now, cancellationToken);
        _cache.Remove(record.TokenHash);
    }

    /// <summary>
    /// Removes the player's session only while it holds <paramref name="tokenHash"/> (FR-043): logging out with a replaced token
    /// leaves the newer session alone. False when nothing was removed.
    /// </summary>
    public async Task<bool> RemoveAsync(string playerId, string tokenHash, CancellationToken cancellationToken)
    {
        _cache.Remove(tokenHash);
        var key = KeyOf(playerId);
        for (var attempt = 1; attempt <= MaxWriteAttempts; attempt++)
        {
            var document = await _store.GetAsync(key, cancellationToken);
            if (document is null || HashAt(document.Content, TokenHashField) is not { } storedHash || !SessionTokens.HashesEqual(storedHash, tokenHash))
            {
                return false;
            }

            if (await _store.RemoveAsync(document, cancellationToken))
            {
                return true;
            }
        }

        throw new InvalidOperationException($"Session of player {playerId} changed concurrently {MaxWriteAttempts} times during logout; nothing was removed.");
    }

    /// <summary>The string at <paramref name="field"/>, or null when it is missing or not a string.</summary>
    private static string? HashAt(JsonObject content, string field) =>
        content[field] is JsonValue value && value.TryGetValue<string>(out var hash) ? hash : null;

    private DateTimeOffset ExpiresAt(DateTimeOffset createdAt, DateTimeOffset lastTouchAt)
    {
        var sliding = lastTouchAt + TimeSpan.FromDays(_options.SessionSlidingDays);
        var absolute = createdAt + TimeSpan.FromDays(_options.SessionAbsoluteDays);
        return sliding < absolute ? sliding : absolute;
    }
}
