#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Protocol.Core.V1;

namespace GameServer.Client
{
    /// <summary>
    /// Outcome of a command: <c>OK</c> or a business code (HTTP 200, no retry). Transport and protocol errors before the
    /// server answered throw; once the server answered, the result is always returned (the command may have committed).
    /// </summary>
    public sealed class CommandResult<TResult>
        where TResult : class, IMessage<TResult>
    {
        public CommandResult(CommandResponse response, TResult? result, bool sectionsStale, bool resultUnreadable)
            : this(response, result, sectionsStale, resultUnreadable, string.Empty)
        {
        }

        public CommandResult(CommandResponse response, TResult? result, bool sectionsStale, bool resultUnreadable, string requestId)
            : this(response, result, sectionsStale, resultUnreadable, requestId, earlierAttemptMayHaveCommitted: false)
        {
        }

        internal CommandResult(
            CommandResponse response,
            TResult? result,
            bool sectionsStale,
            bool resultUnreadable,
            string requestId,
            bool earlierAttemptMayHaveCommitted)
        {
            EarlierAttemptMayHaveCommitted = earlierAttemptMayHaveCommitted;
            Response = response;
            Result = result;
            SectionsStale = sectionsStale;
            ResultUnreadable = resultUnreadable;
            RequestId = requestId ?? throw new ArgumentNullException(nameof(requestId));
        }

        /// <summary>The request id this command used (empty when the result was built with the four-argument constructor).</summary>
        public string RequestId { get; }

        public CommandResponse Response { get; }

        public string Code => Response.Code;

        public bool IsOk => Response.Code == ErrorCodes.Ok;

        /// <summary>Empty when the command was rejected (no receipt).</summary>
        public string ReceiptId => Response.ReceiptId;

        /// <summary>
        /// The command committed (or a committed attempt was replayed): it has a receipt. True for <c>OK</c> and for a business code a
        /// handler committed with (<c>CommandOutcome.Commit(result, code)</c>). False means <b>this answer</b> was a rejection (no
        /// receipt); when <see cref="EarlierAttemptMayHaveCommitted"/> is true an earlier attempt or call with the same request id may
        /// still have committed (for example on another server instance), so do not resend with a new id. Review r1 M1, r2 m1.
        /// </summary>
        public bool Committed => !string.IsNullOrEmpty(Response.ReceiptId);

        /// <summary>
        /// An earlier attempt of this call, or an earlier call with the same request id (a pending entry, a caller-owned id already
        /// in the pending store), got no answer or an unknown-outcome answer, so it may have committed whatever this answer says
        /// (review r2 m1). Always false for the constructors a game calls.
        /// </summary>
        public bool EarlierAttemptMayHaveCommitted { get; }

        public bool Replayed => Response.Replayed;

        /// <summary>
        /// Module result of every committed answer: <c>OK</c>, and a business code committed with <c>CommandOutcome.Commit(result,
        /// code)</c> (<see cref="Committed"/> true), for example <see cref="ErrorCodes.PurchaseParked"/> with its <c>parked</c> grants and
        /// <c>parked_id</c>; a replay holds the committed result again. Null when this answer was a rejection (no receipt, the server
        /// sends no result) or when the bytes are unreadable (<see cref="ResultUnreadable"/>).
        /// </summary>
        public TResult? Result { get; }

        /// <summary>Some sections could not be refreshed after the command; call <c>RefreshSectionsAsync</c> later.</summary>
        public bool SectionsStale { get; }

        /// <summary>
        /// The command was answered with a committed result (<c>OK</c> or a committed business code) whose bytes did not parse with the
        /// given parser; <see cref="Result"/> is null and the call did not throw. Read the state from the sections instead.
        /// </summary>
        public bool ResultUnreadable { get; }
    }

    /// <summary>
    /// Framework client SDK (SDK-01..03): Protobuf transport, session header, gate headers, one <c>requestId</c> per command with
    /// retries that resend the exact cached bytes, error mapping with account/session events, per-section revisions, server
    /// time and config version tracking. It holds no game rules: state comes only from server responses.
    /// </summary>
    public sealed partial class GameServerClient
    {
        public const string ProtobufContentType = "application/x-protobuf";

        // Route constants come from the server's route catalog (generated FrameworkRoutes, FG-026); values unchanged.
        public const string LoginRoute = FrameworkRoutes.IdentityLoginGuest;
        public const string ProviderLoginRoute = FrameworkRoutes.IdentityLoginProvider;
        public const string LinkRoute = FrameworkRoutes.IdentityLink;
        public const string LogoutRoute = FrameworkRoutes.IdentityLogout;
        public const string DeleteAccountRoute = FrameworkRoutes.IdentityRequestDeletion;
        public const string SnapshotRoute = FrameworkRoutes.PlatformSnapshot;
        public const string ConfigRoute = FrameworkRoutes.PlatformConfig;
        public const string TimeRoute = FrameworkRoutes.PlatformTime;

        public const string RequestIdHeader = "X-Request-Id";
        public const string ClientVersionHeader = "X-Client-Version";
        public const string PlatformHeader = "X-Platform";
        public const string BuildIdHeader = "X-Build-Id";

        /// <summary>Detail key of ACCOUNT_DELETED: the date the account is erased (UTC, <c>yyyy-MM-ddTHH:mm:ssZ</c>).</summary>
        public const string PurgeAfterDetail = "purgeAfter";

        private readonly GameServerClientOptions _options;
        private readonly IHttpTransport _transport;
        private readonly IClientClock _clock;
        private readonly IDelay _delay;
        private readonly ISessionStore _session;
        private readonly IConfigCache _config;
        private readonly Random _random;
        private string? _announcedConfigVersion;

        /// <summary>The player whose sections <see cref="Sections"/> holds (FG-029: a same-player login keeps unavailable copies).</summary>
        private string? _sectionsPlayerId;

        // Server time anchor on the monotonic clock (device wall-clock changes do not move ServerNow).
        private DateTimeOffset _serverAnchor;
        private TimeSpan _monotonicAnchor;
        private TimeSpan _anchorRoundTrip = TimeSpan.MaxValue;
        private bool _hasTime;

        public GameServerClient(
            GameServerClientOptions options,
            IHttpTransport transport,
            IClientClock? clock = null,
            IDelay? delay = null,
            ISessionStore? session = null,
            IConfigCache? config = null,
            Random? random = null)
        {
            options.Validate();
            _options = options;
            _transport = transport;
            _clock = clock ?? SystemClientClock.Instance;
            _delay = delay ?? TaskDelay.Instance;
            _session = session ?? new InMemorySessionStore();
            _config = config ?? new InMemoryConfigCache();
            _random = random ?? new Random();
            Sections.HandlerFailed += ReportHandlerFailure;
        }

        /// <summary>
        /// Most <c>CONCURRENT_UPDATE</c> retries of one guest login call, whatever <c>MaxRetries</c> is (review r1 m3): every attempt
        /// counts against the server's per-device login rate limit (<c>Identity:LoginPerLocalIdPerMinute</c>, 10 by default), so the
        /// retries must not use up the budget of the game's own next calls.
        /// </summary>
        public const int MaxLoginConflictRetries = 2;

        /// <summary>How a request may be retried when its outcome is unknown.</summary>
        private enum RetryMode
        {
            /// <summary>Reads and commands (same bytes + requestId → server replay): retry every retryable failure.</summary>
            Idempotent,

            /// <summary>
            /// Login is not deduplicated by the server and every login revokes older sessions: retry only answers that
            /// prove the server did not process it (RATE_LIMITED), never a lost or ambiguous attempt (review M1). Provider login:
            /// its proof may be a single-use code, so nothing else is retried.
            /// </summary>
            RejectedOnly,

            /// <summary>
            /// Guest login (slice 022 FR-013): <see cref="RejectedOnly"/> plus CONCURRENT_UPDATE. An answered 409 has no late duplicate
            /// that could revoke the kept session, and it committed nothing but the identity mapping (a retry reuses it), so a retried
            /// first login still reports <c>IsNewPlayer = true</c> unless another login of the same identity committed in between. At
            /// most <see cref="MaxLoginConflictRetries"/> such retries per call (each one counts against the server's per-device login
            /// rate limit). Never a lost, ambiguous or failed attempt.
            /// </summary>
            GuestLogin,
        }

        /// <summary>The token was revoked by a newer login elsewhere (IDN-10). The SDK cleared it and will not log in again.</summary>
        public event Action<GameServerError>? SessionReplaced;

        /// <summary>
        /// ACCOUNT_SUSPENDED, ACCOUNT_DELETED or SWITCH_ACCOUNT. For SWITCH_ACCOUNT the current session is kept: ask the
        /// player, then call <see cref="LoginWithProviderAsync"/> again with <c>switchAccount: true</c> and a fresh proof.
        /// Raised by <see cref="LoginWithProviderAsync"/> these codes describe the account being entered, and the current
        /// session is kept (the exception tells the caller which call failed).
        /// </summary>
        public event Action<GameServerError>? AccountBlocked;

        public event Action<GameServerError>? Maintenance;

        public event Action<GameServerError>? UpdateRequired;

        /// <summary>
        /// A response announced a client config version (<see cref="ClientConfigVersion"/>) the cache does not have: the
        /// client-visible config changed; call <see cref="RefreshConfigAsync"/>. Raised once per new version. A server-only config
        /// change does not raise it (servers from 0.7.0; older servers announce their server version instead).
        /// </summary>
        public event Action<string>? ConfigVersionChanged;

        /// <summary>
        /// A game event handler (client or <see cref="Sections"/>) threw; the SDK caught it so request processing was not affected. An
        /// exception thrown by a <see cref="HandlerFailed"/> handler itself is ignored (review r1 M2).
        /// </summary>
        public event Action<Exception>? HandlerFailed;

        public SectionStore Sections { get; } = new SectionStore();

        public IConfigCache Config => _config;

        public string? PlayerId => _session.PlayerId;

        public bool HasSession => !string.IsNullOrEmpty(_session.Token);

        /// <summary>Server clock, advanced with the device's monotonic clock since the best (lowest round-trip) sample (TIME-01).</summary>
        public DateTimeOffset ServerNow => _hasTime ? _serverAnchor + (_clock.Monotonic - _monotonicAnchor) : _clock.UtcNow;

        /// <summary>Server clock minus device wall clock, as of now.</summary>
        public TimeSpan ServerTimeOffset => ServerNow - _clock.UtcNow;

        /// <summary>Last server config version announced by the server (<c>config_version</c>); it matches the receipts.</summary>
        public string? ServerConfigVersion { get; private set; }

        /// <summary>
        /// Last client config version announced by the server (<c>client_config_version</c>), or its <c>config_version</c> when
        /// the server sends no client version (servers before 0.7.0). The config cache is keyed by this value.
        /// </summary>
        public string? ClientConfigVersion { get; private set; }

        /// <summary>The server announced a client config version the cache does not hold (<see cref="ClientConfigVersion"/> ≠ <c>Config.Version</c>).</summary>
        public bool ConfigOutdated => ClientConfigVersion != null && ClientConfigVersion != _config.Version;

        /// <summary>
        /// Guest login (IDN-01): stores the token and the returned sections. Not retried after a lost or ambiguous attempt
        /// (a late duplicate would revoke the session the client keeps); on <c>NETWORK_ERROR</c> the game calls it again.
        /// <c>RATE_LIMITED</c> and <c>CONCURRENT_UPDATE</c> (nothing committed but the identity mapping) are retried with the same bytes
        /// after <c>retry_after_ms</c>, up to <c>MaxRetries</c> and only when the delay is within <c>MaxRetryAfter</c>;
        /// <c>CONCURRENT_UPDATE</c> at most <see cref="MaxLoginConflictRetries"/> times (every attempt counts against the server's
        /// per-device login rate limit, 10 a minute by default).
        /// <c>COMMIT_UNKNOWN_RETRY</c>, <c>INTERNAL</c> and <c>REQUEST_TIMEOUT</c> may have committed the login (a retried first login
        /// can then answer <c>IsNewPlayer = false</c>); <see cref="GameServerError.IsDefinitelyNotCommitted"/> tells them apart.
        /// The sections are applied as one batch before the first <see cref="SectionStore"/> event (FG-033): a section the store
        /// held and the login does not carry raises <see cref="SectionStore.SectionChanged"/> as removed, then
        /// <see cref="SectionStore.SectionsReset"/> runs once. A failed login changes no section and raises nothing.
        /// </summary>
        public async Task<LoginResponse> LoginGuestAsync(string localId, byte[] secret, CancellationToken cancellationToken = default)
        {
            var request = new GuestLoginRequest { LocalId = localId, Secret = ByteString.CopyFrom(secret) };
            var response = await SendAsync("POST", LoginRoute, request.ToByteArray(), null, RetryMode.GuestLogin, LoginResponse.Parser, r => r.ServerTimeUtcMs, NewRequestId(), cancellationToken);
            return ApplyLogin(response);
        }

        /// <summary>
        /// Login with Play Games / Game Center / a game provider (IDN-11): returns the player linked to that identity on any
        /// device, or a new player for an unknown identity. The current session (if any) is sent so the server can answer
        /// SWITCH_ACCOUNT (session kept, <see cref="AccountBlocked"/> raised) instead of silently leaving this player; pass
        /// <paramref name="switchAccount"/> = true once the player confirmed. Not retried after a lost attempt (like guest
        /// login); Play Games codes are single use, so request a new one for every call. Only <c>RATE_LIMITED</c> is retried:
        /// a 409 <c>CONCURRENT_UPDATE</c> is thrown at once (it committed nothing; call again with a fresh code). Sections and their
        /// events: as <see cref="LoginGuestAsync"/>.
        /// </summary>
        public async Task<LoginResponse> LoginWithProviderAsync(ProviderCredential credential, bool switchAccount = false, CancellationToken cancellationToken = default)
        {
            var request = new ProviderLoginRequest { Credential = credential, SwitchAccount = switchAccount };
            var current = string.IsNullOrEmpty(_session.Token) ? null : _session.Token;
            var response = await SendAsync("POST", ProviderLoginRoute, request.ToByteArray(), current, RetryMode.RejectedOnly, LoginResponse.Parser, r => r.ServerTimeUtcMs, NewRequestId(), cancellationToken);
            return ApplyLogin(response);
        }

        /// <summary>
        /// Links a provider identity to the logged-in player (IDN-05) so a reinstall can log in with it. Result codes: OK
        /// (<c>AlreadyLinked</c> when it was), PROVIDER_ALREADY_LINKED. Throws IDENTITY_CONFLICT when another player owns
        /// the identity: offer <see cref="LoginWithProviderAsync"/> instead; nothing is merged. Retries resend the same
        /// bytes: a retry after a commit is replayed, but a retry while the provider was failing re-presents a single-use
        /// Play Games code and may end in IDENTITY_PROOF_INVALID — fetch a new code and call again.
        /// </summary>
        public Task<CommandResult<LinkIdentityResult>> LinkProviderAsync(ProviderCredential credential, CancellationToken cancellationToken = default) =>
            SendCommandAsync(LinkRoute, new LinkIdentityRequest { Credential = credential }, LinkIdentityResult.Parser, cancellationToken);

        /// <summary>
        /// What the player would take over (slice 028): the holder's summary for the conflict ticket of an IDENTITY_CONFLICT
        /// (<see cref="LinkConflicts.TicketOf"/>). OK carries <c>summary</c> (the game's message, empty without a game provider),
        /// <c>pending_deletion_until_utc_ms</c> and a <c>conflict_ticket</c> bound to what this answer showed, to pass to
        /// <see cref="TakeOverLinkAsync"/>; it keeps the expiry of the ticket sent (the server's
        /// <c>Identity:LinkConflict:TicketSeconds</c> after the IDENTITY_CONFLICT): calling again never extends it. Business codes:
        /// LINK_NOT_CONFLICTED (details <c>state</c>: <c>changed</c>, <c>expired</c>, <c>unlinked</c>, <c>self</c>; after
        /// <c>expired</c>, link again with a new credential), LINK_HOLDER_SUSPENDED, LINK_HOLDER_PURGING. Read-only: sent again
        /// freely, never recorded in the pending store.
        /// </summary>
        public Task<QueryResult<LinkConflictResult>> GetLinkConflictAsync(string conflictTicket, CancellationToken cancellationToken = default) =>
            SendQueryAsync(
                FrameworkRoutes.IdentityLinkConflict,
                new LinkConflictRequest { ConflictTicket = conflictTicket ?? throw new ArgumentNullException(nameof(conflictTicket)) },
                LinkConflictResult.Parser,
                cancellationToken);

        /// <summary>
        /// Moves the identity of a conflict ticket from the player holding it to this player (slice 028), after the player confirmed
        /// it. No credential: the ticket proves the link was verified a moment ago (it expires after the server's
        /// <c>Identity:LinkConflict:TicketSeconds</c>). OK: <c>already_linked</c> when this player held it already (a resend);
        /// <c>former_holder_purge_after_utc_ms</c> when the former holder was put on the deletion path. Business codes as
        /// <see cref="GetLinkConflictAsync"/> plus PROVIDER_ALREADY_LINKED, ACCOUNT_DELETED; nothing was written for any of them. A
        /// command like any other: resend with the same <paramref name="requestId"/> after an unknown outcome (pending store rules).
        /// </summary>
        public Task<CommandResult<TakeOverLinkResult>> TakeOverLinkAsync(
            string conflictTicket,
            string? requestId = null,
            CancellationToken cancellationToken = default) =>
            SendCommandAsync(
                FrameworkRoutes.IdentityTakeOverLink,
                new TakeOverLinkRequest { ConflictTicket = conflictTicket ?? throw new ArgumentNullException(nameof(conflictTicket)) },
                TakeOverLinkResult.Parser,
                requestId,
                cancellationToken);

        /// <summary>
        /// Requests deletion of the logged-in player's account (PRIV-01). The account is locked at once and erased after the
        /// grace period unless support cancels it. On OK the session and sections are cleared and <see cref="AccountBlocked"/>
        /// is raised with code ACCOUNT_DELETED and details <c>purgeAfter</c> (the erase date, <c>yyyy-MM-ddTHH:mm:ssZ</c>).
        /// A <see cref="GameServerException"/> ACCOUNT_DELETED from this call also means the deletion is committed (e.g. a
        /// retry after a lost response): the session and sections are cleared and the error details carry <c>purgeAfter</c>.
        /// Clearing the sections raises the events of <see cref="SectionStore.Clear"/> (removed sections, dropped marks, one
        /// <see cref="SectionStore.SectionsReset"/>) with the session already cleared.
        /// </summary>
        public async Task<CommandResult<RequestAccountDeletionResult>> RequestAccountDeletionAsync(CancellationToken cancellationToken = default)
        {
            CommandResult<RequestAccountDeletionResult> result;
            try
            {
                result = await SendCommandAsync(DeleteAccountRoute, new RequestAccountDeletionRequest(), RequestAccountDeletionResult.Parser, cancellationToken);
            }
            catch (GameServerException ex) when (ex.Error.Code == ErrorCodes.AccountDeleted)
            {
                // The error path already cleared the session and raised AccountBlocked.
                ClearSections();
                throw;
            }

            if (result.IsOk)
            {
                _session.Clear();
                ClearSections();
                var details = new Dictionary<string, string>(StringComparer.Ordinal);
                if (result.Result != null)
                {
                    details[PurgeAfterDetail] = DateTimeOffset.FromUnixTimeMilliseconds(result.Result.PurgeAfterUtcMs).UtcDateTime
                        .ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                }

                Raise(AccountBlocked, new GameServerError(ErrorCodes.AccountDeleted, -1, 0, "Account deletion requested.", false, 0, null, details));
            }

            return result;
        }

        private LoginResponse ApplyLogin(LoginResponse response)
        {
            if (string.IsNullOrEmpty(response.SessionToken) || string.IsNullOrEmpty(response.PlayerId))
            {
                throw new GameServerException(GameServerError.Client(ErrorCodes.InvalidResponse, "Login response without a session."));
            }

            _session.Token = response.SessionToken;
            _session.PlayerId = response.PlayerId;

            // A login for the player whose sections the store holds keeps the last good copy of each section it lists as unavailable
            // (a re-login during a rolling deploy still shows them, FG-029); any other login starts from an empty store. The store
            // applies the whole login before the first event (FG-033), with the token and player id above already the new ones.
            var samePlayer = string.Equals(_sectionsPlayerId, response.PlayerId, StringComparison.Ordinal);
            _sectionsPlayerId = response.PlayerId;
            Sections.ApplyLogin(response.Sections, response.UnavailableSections, samePlayer);

            TrackConfig(response.ConfigVersion, response.ClientConfigVersion);
            return response;
        }

        /// <summary>Forgets whose sections the store held and empties it (events: <see cref="SectionStore.Clear"/>).</summary>
        private void ClearSections()
        {
            _sectionsPlayerId = null;
            Sections.Clear();
        }

        /// <summary>
        /// Ends the session on the server and forgets it locally, whatever the answer; the sections are then cleared with the events
        /// of <see cref="SectionStore.Clear"/> (removed sections, dropped marks, one <see cref="SectionStore.SectionsReset"/>).
        /// </summary>
        public async Task LogoutAsync(CancellationToken cancellationToken = default)
        {
            try
            {
                await SendAsync("POST", LogoutRoute, new LogoutRequest().ToByteArray(), RequireToken(), RetryMode.Idempotent, LogoutResponse.Parser, r => r.ServerTimeUtcMs, NewRequestId(), cancellationToken);
            }
            finally
            {
                _session.Clear();
                ClearSections();
            }
        }

        /// <summary>Refetches sections (all client-visible when <paramref name="sections"/> is empty); never moves a section back in time.</summary>
        public async Task<SnapshotResponse> RefreshSectionsAsync(IEnumerable<string>? sections = null, CancellationToken cancellationToken = default)
        {
            var request = new SnapshotRequest();
            if (sections != null)
            {
                request.Sections.AddRange(sections);
            }

            var response = await SendAsync("POST", SnapshotRoute, request.ToByteArray(), RequireToken(), RetryMode.Idempotent, SnapshotResponse.Parser, r => r.ServerTimeUtcMs, NewRequestId(), cancellationToken);
            foreach (var section in response.Sections)
            {
                Sections.Set(section);
            }

            Sections.MarkUnavailable(response.UnavailableSections);

            TrackConfig(response.ConfigVersion, response.ClientConfigVersion);
            return response;
        }

        /// <summary>
        /// Sends a state-changing command. The body is serialized once and resent unchanged with the same
        /// <c>X-Request-Id</c> (and the same session token) on every retry, so the server replays instead of applying twice
        /// (SDK-02, CMD-02). Once the server has answered, this method does not throw: local follow-up problems are reported
        /// in the result. The request id is generated; pass one with the overload that takes <c>requestId</c> to own it.
        /// </summary>
        public Task<CommandResult<TResult>> SendCommandAsync<TResult>(
            string route,
            IMessage request,
            MessageParser<TResult> resultParser,
            CancellationToken cancellationToken = default)
            where TResult : class, IMessage<TResult> =>
            SendCommandAsync(route, request, resultParser, null, cancellationToken);

        /// <summary>
        /// Downloads the client-visible config files when the cache does not hold the server's current ones (CFG-03): sends
        /// <c>Config.Version</c> and stores the files under the response's client config version (its server version for servers
        /// before 0.7.0). True when files were downloaded.
        /// </summary>
        public async Task<bool> RefreshConfigAsync(CancellationToken cancellationToken = default)
        {
            var request = new GetConfigRequest { ConfigVersion = _config.Version ?? string.Empty };
            var response = await SendAsync("POST", ConfigRoute, request.ToByteArray(), RequireToken(), RetryMode.Idempotent, GetConfigResponse.Parser, r => r.ServerTimeUtcMs, NewRequestId(), cancellationToken);
            var version = EffectiveVersion(response.ConfigVersion, response.ClientConfigVersion);
            ServerConfigVersion = response.ConfigVersion;
            ClientConfigVersion = version;
            _announcedConfigVersion = version;
            if (response.NotModified)
            {
                // The server matched either of its versions, so the cached files are its current ones. A cache held under the
                // server version is keyed again by the client version once (no download), or it would stay outdated for good.
                if (!string.IsNullOrEmpty(version) && version != _config.Version)
                {
                    _config.Store(version, _config.Files);
                }

                return false;
            }

            _config.Store(version, response.Files.ToDictionary(f => f.Name, f => f.Content.ToByteArray(), StringComparer.Ordinal));
            return true;
        }

        /// <summary>Measures the server time without a session (TIME-01).</summary>
        public async Task<DateTimeOffset> SyncTimeAsync(CancellationToken cancellationToken = default)
        {
            await SendAsync("GET", TimeRoute, null, null, RetryMode.Idempotent, TimeResponse.Parser, r => r.ServerTimeUtcMs, NewRequestId(), cancellationToken);
            return ServerNow;
        }

        /// <param name="earlierCallMayHaveCommitted">
        /// True when the call sends a request id an earlier call left unknown (a pending entry): the client-side
        /// <c>UNAUTHENTICATED</c> must not claim nothing committed (review r4 m1).
        /// </param>
        private string RequireToken(bool earlierCallMayHaveCommitted = false)
        {
            var token = _session.Token;
            if (string.IsNullOrEmpty(token))
            {
                var error = GameServerError.Client(ErrorCodes.Unauthenticated, "No session: log in first.");
                throw new GameServerException(error.AfterAttempts(earlierCallMayHaveCommitted));
            }

            return token!;
        }

        private async Task<T> SendAsync<T>(
            string method,
            string route,
            byte[]? body,
            string? token,
            RetryMode mode,
            MessageParser<T> parser,
            Func<T, long> serverTime,
            string requestId,
            CancellationToken cancellationToken)
            where T : IMessage<T> =>
            (await SendTrackedAsync(
                method, route, body, token, mode, parser, serverTime, requestId, earlierCallMayHaveCommitted: false, cancellationToken)).Message;

        /// <summary>
        /// <see cref="SendAsync{T}"/> that also returns whether an earlier attempt of the request id may have committed.
        /// <paramref name="earlierCallMayHaveCommitted"/> is the starting value: true when the id was sent by an earlier call (a pending
        /// entry, review r2 C1), so even the first attempt of this call cannot prove nothing committed.
        /// </summary>
        private async Task<(T Message, bool EarlierAttemptMayHaveCommitted)> SendTrackedAsync<T>(
            string method,
            string route,
            byte[]? body,
            string? token,
            RetryMode mode,
            MessageParser<T> parser,
            Func<T, long> serverTime,
            string requestId,
            bool earlierCallMayHaveCommitted,
            CancellationToken cancellationToken)
            where T : IMessage<T>
        {
            var url = new Uri(_options.BaseUrl, route);

            // Built once: every attempt sends the same request id, token and body bytes.
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [RequestIdHeader] = requestId,
                [ClientVersionHeader] = _options.ClientVersion,
                [PlatformHeader] = _options.Platform,
                [BuildIdHeader] = _options.BuildId,
            };
            if (token != null)
            {
                headers["Authorization"] = "Bearer " + token;
            }

            var request = new TransportRequest(method, url, headers, body);

            // Review r1 C1: an earlier attempt of this call that got no answer, or an answer that does not prove nothing committed
            // (COMMIT_UNKNOWN_RETRY, REQUEST_TIMEOUT, a proxy's 502), may have committed: the final error must not claim otherwise.
            var earlierAttemptMayHaveCommitted = earlierCallMayHaveCommitted;
            var loginConflictRetries = 0;
            for (var attempt = 0; ; attempt++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var sentAt = _clock.Monotonic;
                TransportResponse response;
                try
                {
                    response = await _transport.SendAsync(request, cancellationToken);
                }
                catch (TransportException ex)
                {
                    // No response: a command may or may not have run; resending the same bytes is safe (replay). A login is not.
                    if (mode == RetryMode.Idempotent && attempt < _options.MaxRetries)
                    {
                        earlierAttemptMayHaveCommitted = true;
                        await _delay.DelayAsync(Backoff(attempt), cancellationToken);
                        continue;
                    }

                    var noResponse = GameServerError.Client(ErrorCodes.NetworkError, "No response from the server.", true, requestId);
                    throw new GameServerException(noResponse.AfterAttempts(earlierAttemptMayHaveCommitted), ex);
                }

                var receivedAt = _clock.Monotonic;
                var protobuf = response.ContentType != null && response.ContentType.StartsWith(ProtobufContentType, StringComparison.OrdinalIgnoreCase);
                if (response.Status == 200 && protobuf)
                {
                    T message;
                    try
                    {
                        message = parser.ParseFrom(response.Body);
                    }
                    catch (InvalidProtocolBufferException ex)
                    {
                        var malformed = GameServerError.Client(ErrorCodes.InvalidResponse, "Malformed response.", false, requestId);
                        throw new GameServerException(malformed.AfterAttempts(earlierAttemptMayHaveCommitted), ex);
                    }

                    UpdateTime(serverTime(message), sentAt, receivedAt);
                    return (message, earlierAttemptMayHaveCommitted);
                }

                var (error, envelope) = ParseError(response, protobuf, requestId);
                error.AfterAttempts(earlierAttemptMayHaveCommitted);
                if (envelope != null)
                {
                    UpdateTime(envelope.ServerTimeUtcMs, sentAt, receivedAt);
                    TrackConfig(envelope.ConfigVersion, envelope.ClientConfigVersion);
                }

                if (Notify(error, route))
                {
                    throw new GameServerException(error);
                }

                var loginConflict = mode == RetryMode.GuestLogin && error.Code == ErrorCodes.ConcurrentUpdate;

                // Slice 028 FR-082: retry=new_request is never resent with the same request id, whatever the code's retryable mark.
                var retryable = !error.RetryWithNewRequest && mode switch
                {
                    RetryMode.Idempotent => error.Retryable,
                    RetryMode.GuestLogin => error.Code == ErrorCodes.RateLimited || (loginConflict && loginConflictRetries < MaxLoginConflictRetries),
                    _ => error.Code == ErrorCodes.RateLimited,
                };
                var retryAfter = TimeSpan.FromMilliseconds(Math.Max(0, error.RetryAfterMs));
                if (retryable && attempt < _options.MaxRetries && retryAfter <= _options.MaxRetryAfter)
                {
                    earlierAttemptMayHaveCommitted |= !ErrorCodes.IsDefinitelyNotCommitted(error.Code);
                    if (loginConflict)
                    {
                        loginConflictRetries++;
                    }

                    var backoff = Backoff(attempt);
                    await _delay.DelayAsync(backoff > retryAfter ? backoff : retryAfter, cancellationToken);
                    continue;
                }

                throw new GameServerException(error);
            }
        }

        /// <summary>Raises the account/session/gate events. True when the error must not be retried by the SDK.</summary>
        private bool Notify(GameServerError error, string route)
        {
            // Slice 028 FR-080: an error about the player the request targets (subject=target) says nothing about this session.
            if (error.IsAboutTarget)
            {
                return false;
            }

            // A provider login reports the state of the account it would enter, not of the session this client holds:
            // ACCOUNT_DELETED / ACCOUNT_SUSPENDED / SWITCH_ACCOUNT there leave the current session alone (review m4).
            var aboutTarget = route == ProviderLoginRoute;
            switch (error.Code)
            {
                case ErrorCodes.SessionReplaced:
                    // IDN-10: never log in again automatically; the game decides (e.g. "logged in on another device").
                    _session.Clear();
                    Raise(SessionReplaced, error);
                    return true;
                case ErrorCodes.AccountSuspended:
                case ErrorCodes.AccountDeleted:
                case ErrorCodes.SwitchAccount:
                    if (error.Code == ErrorCodes.AccountDeleted && !aboutTarget)
                    {
                        _session.Clear();
                    }

                    Raise(AccountBlocked, error);
                    return true;
                case ErrorCodes.Maintenance:
                    Raise(Maintenance, error);
                    return true;
                case ErrorCodes.UpdateRequired:
                    Raise(UpdateRequired, error);
                    return true;
                default:
                    return false;
            }
        }

        /// <summary>Game handlers must not break request processing (review M2).</summary>
        private void Raise<TArg>(Action<TArg>? handler, TArg argument)
        {
            if (handler == null)
            {
                return;
            }

            foreach (var single in handler.GetInvocationList().Cast<Action<TArg>>())
            {
                try
                {
                    single(argument);
                }
#pragma warning disable CA1031 // Any game exception is caught by design and reported through HandlerFailed.
                catch (Exception ex)
#pragma warning restore CA1031
                {
                    ReportHandlerFailure(ex);
                }
            }
        }

        /// <summary>Each <see cref="HandlerFailed"/> handler on its own; one that throws is ignored (review r1 M2).</summary>
        private void ReportHandlerFailure(Exception failure)
        {
            var handler = HandlerFailed;
            if (handler == null)
            {
                return;
            }

            foreach (var single in handler.GetInvocationList())
            {
                try
                {
                    ((Action<Exception>)single)(failure);
                }
#pragma warning disable CA1031 // A failing error handler is ignored: there is nobody left to report it to.
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }

        private static (GameServerError Error, ErrorEnvelope? Envelope) ParseError(TransportResponse response, bool protobuf, string requestId)
        {
            if (protobuf && response.Status != 200)
            {
                try
                {
                    var envelope = ErrorEnvelope.Parser.ParseFrom(response.Body);
                    if (!string.IsNullOrEmpty(envelope.Code))
                    {
                        return (GameServerError.FromEnvelope(envelope, response.Status), envelope);
                    }
                }
                catch (InvalidProtocolBufferException)
                {
                }
            }

            // Not our server's answer (proxy, WAF, captive portal, HTML 200): 200/502/503/504 are worth retrying for
            // idempotent requests, everything else is not.
            var retryable = response.Status == 200 || response.Status == 502 || response.Status == 503 || response.Status == 504;
            return (new GameServerError(ErrorCodes.InvalidResponse, -1, response.Status, "Unexpected HTTP " + response.Status + " response", retryable, 0, requestId, new Dictionary<string, string>()), null);
        }

        private TimeSpan Backoff(int attempt)
        {
            var exponential = _options.InitialBackoff.TotalMilliseconds * Math.Pow(2, attempt);
            var capped = Math.Min(exponential, _options.MaxBackoff.TotalMilliseconds);
            var jittered = capped * (1 + (((_random.NextDouble() * 2) - 1) * _options.Jitter));
            return TimeSpan.FromMilliseconds(Math.Max(0, jittered));
        }

        /// <summary>
        /// Keeps the sample with the smallest round trip (tightest bound on the server time); a sample at most 50 % (+50 ms)
        /// worse replaces it, so the anchor follows server-side clock corrections without trusting slow round trips.
        /// </summary>
        private void UpdateTime(long serverTimeUtcMs, TimeSpan sentAt, TimeSpan receivedAt)
        {
            if (serverTimeUtcMs <= 0)
            {
                return;
            }

            var roundTrip = receivedAt - sentAt;
            var tolerance = _anchorRoundTrip == TimeSpan.MaxValue
                ? TimeSpan.MaxValue
                : TimeSpan.FromTicks((long)(_anchorRoundTrip.Ticks * 1.5)) + TimeSpan.FromMilliseconds(50);
            if (_hasTime && roundTrip > tolerance)
            {
                return;
            }

            _serverAnchor = DateTimeOffset.FromUnixTimeMilliseconds(serverTimeUtcMs);
            _monotonicAnchor = sentAt + TimeSpan.FromTicks(roundTrip.Ticks / 2);
            _anchorRoundTrip = roundTrip < _anchorRoundTrip ? roundTrip : _anchorRoundTrip;
            _hasTime = true;
        }

        /// <summary>The version the config cache is keyed by (research R14): the client version when sent, else the server version.</summary>
        private static string EffectiveVersion(string? server, string? client) =>
            string.IsNullOrEmpty(client) ? server ?? string.Empty : client!;

        private void TrackConfig(string? server, string? client)
        {
            if (!string.IsNullOrEmpty(server))
            {
                ServerConfigVersion = server;
            }

            var version = EffectiveVersion(server, client);
            if (version.Length == 0)
            {
                return;
            }

            ClientConfigVersion = version;
            if (version != _config.Version && version != _announcedConfigVersion)
            {
                _announcedConfigVersion = version;
                Raise(ConfigVersionChanged, version);
            }
        }
    }
}
