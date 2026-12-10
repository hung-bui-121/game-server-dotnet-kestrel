using System.Text.Json.Nodes;
using GameServer.Platform;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Caching;
using GameServer.Platform.Persistence;
using GameServer.Platform.Web.Security;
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
    /// A token this deployment issued for the player (its MAC verifies) that the player's session document no longer holds: a later
    /// login replaced it, however many logins ago, or it lost a concurrent login (FR-041, review r2 M1).
    /// </summary>
    Replaced,

    /// <summary>
    /// Not a session token, no session document, the session expired, or a token the player's session does not hold and this
    /// deployment did not issue (a forged one: the answer must not tell that the player has a session).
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
/// One session document per player (IDN-08, FG-053): key = player id, content <c>{playerId, tokenHash, epoch, createdAtUtc,
/// lastTouchAtUtc}</c>; a login overwrites it. A token the document does not hold is answered as replaced when its MAC verifies
/// (<see cref="SessionTokens"/>: this deployment issued it for that player, so any older login's token, or the loser of concurrent
/// logins, gets SESSION_REPLACED and no device silently logs in again over the active one), and as unknown otherwise: a forged
/// <c>{playerId}.{random}</c> learns nothing about the player's session (review r1 M3, r2 M1). The MAC keys are derived from the
/// Data Protection master keys (<see cref="TokenKeyPurpose"/>): signed with the current one, verified against the previous ones
/// too. A <c>previousTokenHash</c> written by a review r1 build is ignored. Sliding 30-day and absolute 90-day expiry, lazy
/// touch, per-instance cache ≤ 60 s keyed by token hash. A token whose MAC verifies and that the store answered as replaced or
/// unknown (no session, logged out, expired) is remembered for the same time: every login mints a new token, so such a token can
/// never become valid again and a client that keeps sending it costs one store read per cache window, not one per request. A token
/// whose MAC does not verify is never remembered (its hash would be a client-chosen cache key) and keeps one store read per request.
/// Tokens and keys are never logged; tokens are never stored in clear.
/// <c>playerId</c> stays in the content: the account purge finds <c>sessions</c> documents by that field (Remove treatment),
/// which also covers the pre-019 documents keyed by token hash until they expire.
/// </summary>
public sealed class SessionService
{
    public const string Collection = "sessions";

    /// <summary>HKDF info of the session-token MAC keys (<see cref="DataProtectionSettings.DerivePurposeKeys"/>).</summary>
    public const string TokenKeyPurpose = "GameServer.Identity.SessionToken.v1";

    private const string TokenHashField = "tokenHash";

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

    /// <summary>Token hash → Replaced or Unknown, only for tokens this deployment issued (see the class summary).</summary>
    private readonly ExpiringCache<string, SessionValidation> _rejected;
    private readonly PurposeKeys _tokenKeys;

    public SessionService(
        IKeyValueStore store,
        IClock clock,
        IOptions<IdentityOptions> options,
        DataProtectionSettings dataProtection,
        GameServerOptions gameServer)
    {
        _store = store;
        _clock = clock;
        _options = options.Value;
        _cache = new ExpiringCache<string, SessionRecord>(clock, TimeSpan.FromSeconds(_options.CacheSeconds));
        _rejected = new ExpiringCache<string, SessionValidation>(clock, TimeSpan.FromSeconds(_options.CacheSeconds));
        _tokenKeys = dataProtection.DerivePurposeKeys(TokenKeyPurpose, gameServer);
    }

    public static DocumentKey KeyOf(string playerId) => new(Collection, playerId);

    /// <summary>
    /// Writes the player's session for a login that raised the profile epoch to <paramref name="epoch"/>. A stored session with a
    /// higher epoch belongs to a later login that already won: it is kept and the returned token is never stored, so of two
    /// concurrent logins only the one with the current epoch ends up usable (edge case "two logins at the same time"; the other
    /// token answers SESSION_REPLACED, review r2 M1).
    /// </summary>
    public async Task<(string Token, DateTimeOffset ExpiresAt)> CreateAsync(string playerId, long epoch, CancellationToken cancellationToken)
    {
        var signingKey = _tokenKeys.SigningKey ?? throw new InvalidOperationException(
            "No session token can be issued: DataProtection:MasterKey is not set (startup reports it). Fix: provide the master key through the secret provider.");
        var token = SessionTokens.New(playerId, signingKey);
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

            var document = new JsonObject
            {
                ["playerId"] = playerId,
                [TokenHashField] = tokenHash,
                ["epoch"] = epoch,
                ["createdAtUtc"] = AggregateDocumentSerializer.FormatTime(now),
                ["lastTouchAtUtc"] = AggregateDocumentSerializer.FormatTime(now),
            };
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
    /// or absolute); <see cref="SessionStatus.Replaced"/> when the player has a session that holds another token and this one's MAC
    /// verifies (constant-time compares); otherwise Unknown. A Replaced or Unknown answer of the store for a token whose MAC verifies
    /// is answered from memory for <c>Identity:CacheSeconds</c>; a failed store read remembers nothing.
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
            if (_rejected.TryGet(tokenHash, out var rejected))
            {
                return rejected;
            }

            var document = await _store.GetAsync(KeyOf(playerId), cancellationToken);
            if (document is null || HashAt(document.Content, TokenHashField) is not { } storedHash)
            {
                // No session, or a document without a readable hash (a fresh login overwrites it).
                return Reject(token, tokenHash, sessionHoldsAnotherToken: false);
            }

            if (!SessionTokens.HashesEqual(storedHash, tokenHash))
            {
                return Reject(token, tokenHash, sessionHoldsAnotherToken: true);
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

    /// <summary>
    /// The answer for a token the store does not hold: Replaced when the player's session holds another token and this deployment
    /// issued this one, else Unknown. Remembered only for an issued token: such a token is never stored again, and remembering only
    /// verified tokens keeps the cache keys from being chosen by a client.
    /// </summary>
    private SessionValidation Reject(string token, string tokenHash, bool sessionHoldsAnotherToken)
    {
        var issued = SessionTokens.IsIssuedWith(token, _tokenKeys.VerificationKeys);
        var validation = issued && sessionHoldsAnotherToken ? SessionValidation.Replaced : SessionValidation.Unknown;
        if (issued)
        {
            _rejected.Set(tokenHash, validation);
        }

        return validation;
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
