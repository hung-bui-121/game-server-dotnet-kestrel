#nullable enable
using System;
using System.Collections.Generic;
using GameServer.Protocol.Core.V1;

namespace GameServer.Client
{
    /// <summary>
    /// Catalog names the SDK reacts to (API-11). Business codes are returned to the game unchanged. Each constant states its HTTP
    /// status, whether the server marks it retryable and whether the attempt that got it may have committed
    /// (<see cref="IsDefinitelyNotCommitted"/>, slice 022 FG-034).
    /// </summary>
    public static class ErrorCodes
    {
        /// <summary>HTTP 200, success. The command committed (or was replayed).</summary>
        public const string Ok = "OK";

        /// <summary>HTTP 400, not retryable. Refused before anything ran: not committed.</summary>
        public const string BadRequest = "BAD_REQUEST";

        /// <summary>HTTP 401, not retryable. No valid session (or a guest secret mismatch at login): not committed. Log in again.</summary>
        public const string Unauthenticated = "UNAUTHENTICATED";

        /// <summary>HTTP 403, not retryable. The caller may not perform the action: not committed.</summary>
        public const string Forbidden = "FORBIDDEN";

        /// <summary>HTTP 404, not retryable. Unknown route or resource: not committed.</summary>
        public const string NotFound = "NOT_FOUND";

        /// <summary>HTTP 405, not retryable. Wrong HTTP method for the route: not committed.</summary>
        public const string MethodNotAllowed = "METHOD_NOT_ALLOWED";

        /// <summary>HTTP 413, not retryable. The request body is over the server limit: not committed.</summary>
        public const string PayloadTooLarge = "PAYLOAD_TOO_LARGE";

        /// <summary>HTTP 415, not retryable. Not a protobuf body: not committed.</summary>
        public const string UnsupportedMediaType = "UNSUPPORTED_MEDIA_TYPE";

        /// <summary>HTTP 429, retryable (<c>retry_after_ms</c>). Refused before anything ran: not committed. Every call retries it.</summary>
        public const string RateLimited = "RATE_LIMITED";

        /// <summary>
        /// HTTP 503, retryable. The server stopped waiting: the work may have committed (unknown). A command is retried with the same
        /// bytes and request id (replay). Login: the profile write (epoch + 1, creation of a new player) may have committed, so a
        /// retried first login can answer <c>IsNewPlayer = false</c>; the SDK never retries a login on it.
        /// </summary>
        public const string RequestTimeout = "REQUEST_TIMEOUT";

        /// <summary>HTTP 503, retryable by the server's mark; the SDK raises <c>Maintenance</c> and does not retry. Refused at the gate: not committed.</summary>
        public const string Maintenance = "MAINTENANCE";

        /// <summary>HTTP 426, not retryable. Refused at the gate (raises <c>UpdateRequired</c>): not committed.</summary>
        public const string UpdateRequired = "UPDATE_REQUIRED";

        /// <summary>
        /// HTTP 409, not retryable. The request id was used before with other bytes: this attempt committed nothing (the first use of the
        /// id may have).
        /// </summary>
        public const string IdempotencyPayloadMismatch = "IDEMPOTENCY_PAYLOAD_MISMATCH";

        /// <summary>
        /// HTTP 409, retryable (<c>retry_after_ms</c>). The transaction expired or lost three races: not committed. A command is retried
        /// with the same bytes. Login: only the identity mapping may have been written (a retry reuses it), so a retried first login still
        /// answers <c>IsNewPlayer = true</c> unless another login of the same identity committed in between; the guest login retries it
        /// (at most <c>GameServerClient.MaxLoginConflictRetries</c> times, within <c>MaxRetries</c>), the provider login does not
        /// (single-use Play Games codes).
        /// </summary>
        public const string ConcurrentUpdate = "CONCURRENT_UPDATE";

        /// <summary>
        /// HTTP 503, retryable. The commit's outcome is unknown: it may have committed. A command is retried with the same bytes and
        /// request id (replay). Login: the profile write may have committed, so a retried first login can answer
        /// <c>IsNewPlayer = false</c>; the SDK never retries a login on it.
        /// </summary>
        public const string CommitUnknownRetry = "COMMIT_UNKNOWN_RETRY";

        /// <summary>
        /// HTTP 500, not retryable. Unknown: a failed transaction committed nothing, but a failure after the commit (for a login: after
        /// the profile write, while writing the session or reading the sections) leaves it committed, so a retried first login can answer
        /// <c>IsNewPlayer = false</c>.
        /// </summary>
        public const string Internal = "INTERNAL";

        /// <summary>HTTP 403, not retryable (raises <c>AccountBlocked</c>). Refused before any write: not committed.</summary>
        public const string AccountSuspended = "ACCOUNT_SUSPENDED";

        /// <summary>
        /// HTTP 401, not retryable (raises <c>AccountBlocked</c>). This attempt wrote nothing; from <c>RequestAccountDeletionAsync</c> it
        /// still means the deletion was committed by an earlier attempt.
        /// </summary>
        public const string AccountDeleted = "ACCOUNT_DELETED";

        /// <summary>HTTP 401, not retryable (raises <c>SessionReplaced</c>). Refused at authentication: not committed.</summary>
        public const string SessionReplaced = "SESSION_REPLACED";

        /// <summary>HTTP 409, not retryable (raises <c>AccountBlocked</c>, session kept). Asked before entering the other account: not committed.</summary>
        public const string SwitchAccount = "SWITCH_ACCOUNT";

        /// <summary>HTTP 409, not retryable. Another player owns the identity; nothing was merged: not committed.</summary>
        public const string IdentityConflict = "IDENTITY_CONFLICT";

        /// <summary>HTTP 403, not retryable. Cookie-authenticated (GM console) request without a valid CSRF token: not committed.</summary>
        public const string CsrfFailed = "CSRF_FAILED";

        /// <summary>Business code (HTTP 200) of <c>LinkProviderAsync</c>: the player already has another account of that provider.</summary>
        public const string ProviderAlreadyLinked = "PROVIDER_ALREADY_LINKED";

        /// <summary>
        /// HTTP 401, not retryable. The provider rejected the proof (expired or reused code, bad signature): not committed. Get a fresh
        /// one before retrying. Servers from slice 028 mark it <c>retry=new_request</c> (<see cref="GameServerError.RetryWithNewRequest"/>).
        /// </summary>
        public const string IdentityProofInvalid = "IDENTITY_PROOF_INVALID";

        /// <summary>
        /// Business code (HTTP 200) of <c>GetLinkConflictAsync</c> / <c>TakeOverLinkAsync</c> (slice 028), not committed: the conflict
        /// ticket no longer matches (details <c>state</c>: <c>changed</c>, <c>expired</c>, <c>unlinked</c> or <c>self</c>). Link again
        /// for a new ticket (<c>self</c>: the identity is already this player's).
        /// </summary>
        public const string LinkNotConflicted = "LINK_NOT_CONFLICTED";

        /// <summary>Business code (HTTP 200, slice 028), not committed: the account holding the identity is banned and cannot be taken over.</summary>
        public const string LinkHolderSuspended = "LINK_HOLDER_SUSPENDED";

        /// <summary>
        /// Business code (HTTP 200, slice 028), not committed: the account holding the identity is being purged; the identity becomes free
        /// once the purge ends, so link again later.
        /// </summary>
        public const string LinkHolderPurging = "LINK_HOLDER_PURGING";

        /// <summary>HTTP 503, retryable. The sign-in provider could not be reached; nothing was written: not committed.</summary>
        public const string ProviderUnavailable = "PROVIDER_UNAVAILABLE";

        /// <summary>Business code (HTTP 200, FG-016): the command's result or receipt is over its server limit; not committed.</summary>
        public const string CommandOutputTooLarge = "COMMAND_OUTPUT_TOO_LARGE";

        /// <summary>Business code (HTTP 200): a written aggregate would exceed its size limit; not committed.</summary>
        public const string AggregateTooLarge = "AGGREGATE_TOO_LARGE";

        /// <summary>
        /// HTTP 503, retryable. A section was written by a newer server version (rolling deploy, FG-029); the request was refused before its
        /// handler: not committed.
        /// </summary>
        public const string AggregateVersionAhead = "AGGREGATE_VERSION_AHEAD";

        /// <summary>HTTP 500, not retryable. A section cannot be read on the server (FG-029); refused before its handler: not committed.</summary>
        public const string AggregateUnreadable = "AGGREGATE_UNREADABLE";

        /// <summary>
        /// HTTP 503, retryable (IAP purchase). The store could not verify the receipt; verification runs before the command: this attempt
        /// committed nothing.
        /// </summary>
        public const string StoreUnavailable = "STORE_UNAVAILABLE";

        /// <summary>
        /// Business code (HTTP 200) of the IAP purchase, <b>committed</b> (it has a receipt: <c>CommandResult.Committed</c> is true;
        /// slice 023): the purchase is paid and kept in section <c>iap</c> because its goods do not fit yet. Acknowledge / finish the
        /// store purchase (<see cref="IapPurchases.ShouldAcknowledge(CommandResult{GameServer.Modules.Iap.Protocol.V1.IapPurchaseResult})"/>),
        /// show "waiting for space" and send <c>FrameworkRoutes.IapDeliverParked</c> once there is room. <c>CommandResult.Result</c> holds
        /// the committed <c>IapPurchaseResult</c>: <c>granted</c> empty, <c>parked</c> = the kept grants, <c>parked_id</c> = the entry in
        /// section <c>iap</c>.
        /// </summary>
        public const string PurchaseParked = "PURCHASE_PARKED";

        /// <summary>
        /// Business code (HTTP 200) of the IAP purchase, not committed (no receipt): the store verified the purchase but the server's
        /// <c>iap.json</c> does not list the product. Do <b>not</b> acknowledge: once the server config is fixed the store presents the
        /// purchase again and it is granted.
        /// </summary>
        public const string ProductNotConfigured = "PRODUCT_NOT_CONFIGURED";

        /// <summary>
        /// Business code (HTTP 200), not committed by this call: the purchase (or external grant) was already applied, earlier by this
        /// player or by another account (IAP: <c>details["granted_to"]</c> = <see cref="IapPurchases.GrantedToThisPlayer"/> or
        /// <see cref="IapPurchases.GrantedToOtherPlayer"/>, absent when unknown). For a store purchase, acknowledge / finish it: the
        /// server keeps its claim.
        /// </summary>
        public const string AlreadyGranted = "ALREADY_GRANTED";

        /// <summary>
        /// Business code (HTTP 200) of the IAP purchase, not committed (slice 023, server setting <c>Iap:AccountBinding=IfPresent</c>):
        /// the store purchase carries the account token of another player (<see cref="IapPurchases.AccountToken"/>). Do <b>not</b>
        /// acknowledge: the purchase stays claimable by the player it was made for.
        /// </summary>
        public const string PurchaseAccountMismatch = "PURCHASE_ACCOUNT_MISMATCH";

        /// <summary>Client-side code: no HTTP response after every retry. Unknown: the server may have committed.</summary>
        public const string NetworkError = "NETWORK_ERROR";

        /// <summary>Client-side code: the response could not be parsed. Unknown: the server may have committed.</summary>
        public const string InvalidResponse = "INVALID_RESPONSE";

        // The server answered this attempt before or instead of any commit for it (research R2/R3 throw sites). Every other code,
        // including a code a newer server adds, is unknown.
        private static readonly HashSet<string> NotCommitted = new HashSet<string>(StringComparer.Ordinal)
        {
            BadRequest,
            Unauthenticated,
            Forbidden,
            NotFound,
            MethodNotAllowed,
            PayloadTooLarge,
            UnsupportedMediaType,
            RateLimited,
            Maintenance,
            UpdateRequired,
            IdempotencyPayloadMismatch,
            ConcurrentUpdate,
            AccountSuspended,
            AccountDeleted,
            SessionReplaced,
            IdentityConflict,
            SwitchAccount,
            CsrfFailed,
            IdentityProofInvalid,
            ProviderUnavailable,
            AggregateVersionAhead,
            AggregateUnreadable,
            StoreUnavailable,
            CommandOutputTooLarge,
            AggregateTooLarge,
        };

        /// <summary>
        /// Codes classified on purpose as "may have committed" (<see cref="IsDefinitelyNotCommitted"/> false): success, the unknown
        /// outcomes, the client-side codes, and GM-only codes no player route answers. Used by the classification guard test.
        /// </summary>
        internal static readonly string[] MayHaveCommitted =
        {
            Ok,
            RequestTimeout,
            CommitUnknownRetry,
            Internal,
            NetworkError,
            InvalidResponse,
            "DELETION_NOT_PENDING",
            "DELETION_GRACE_OVER",
            "STAFF_EXISTS",
            "LAST_STAFF_MANAGER",
            "PERMISSION_NOT_GRANTABLE",
        };

        /// <summary>The codes <see cref="IsDefinitelyNotCommitted"/> answers true for (the allow-list).</summary>
        internal static IReadOnlyCollection<string> NotCommittedCodes => NotCommitted;

        /// <summary>
        /// True when the server answered the attempt with <paramref name="code"/> before or instead of any commit for that attempt (it may
        /// still have written an idempotent identity mapping at login, which a retry reuses); false when the outcome is unknown or the
        /// code is not known to this SDK (including success). It describes one attempt only: for a thrown error use
        /// <see cref="GameServerError.IsDefinitelyNotCommitted"/>, which also accounts for the earlier attempts of the same call (review
        /// r1 C1). For a <c>CommandResult</c> code use <c>CommandResult.Committed</c> (a business code may have been committed).
        /// </summary>
        public static bool IsDefinitelyNotCommitted(string code) => code != null && NotCommitted.Contains(code);
    }

    /// <summary>An error answered by the server (<c>ErrorEnvelope</c>) or produced by the SDK.</summary>
    public sealed class GameServerError
    {
        // Server constants GameServer.Errors.ErrorDetails (slice 028 FR-080, FR-081).
        private const string SubjectDetail = "subject";
        private const string SubjectTargetValue = "target";
        private const string RetryDetail = "retry";
        private const string RetryNewRequestValue = "new_request";

        public GameServerError(
            string code,
            int codeNumber,
            int httpStatus,
            string message,
            bool retryable,
            int retryAfterMs,
            string? requestId,
            IReadOnlyDictionary<string, string> details)
        {
            Code = code;
            CodeNumber = codeNumber;
            HttpStatus = httpStatus;
            Message = message;
            Retryable = retryable;
            RetryAfterMs = retryAfterMs;
            RequestId = requestId;
            Details = details;
        }

        public string Code { get; }

        public int CodeNumber { get; }

        public int HttpStatus { get; }

        public string Message { get; }

        public bool Retryable { get; }

        public int RetryAfterMs { get; }

        public string? RequestId { get; }

        /// <summary>Safe structured details, e.g. <c>until</c> for ACCOUNT_SUSPENDED.</summary>
        public IReadOnlyDictionary<string, string> Details { get; }

        /// <summary>
        /// True when the server marked the error <c>retry=new_request</c> (slice 028): this attempt committed nothing and a resend of the
        /// same request id can never succeed (for example a rejected one-time provider proof). The SDK never resends it with the same id
        /// and removes its pending entry; retry only with a new request id and new input (a fresh proof). When
        /// <see cref="EarlierAttemptMayHaveCommitted"/> is also true, an earlier attempt of the call may have committed: refresh the state
        /// (snapshot, profile) before reporting a failure. Old servers never set it.
        /// </summary>
        public bool RetryWithNewRequest =>
            Details.TryGetValue(RetryDetail, out var retry) && string.Equals(retry, RetryNewRequestValue, StringComparison.Ordinal);

        /// <summary>
        /// Details <c>subject=target</c> (slice 028): the error is about another player the request targets, not this session's account,
        /// so the SDK keeps the session and raises no account or session event for it.
        /// </summary>
        internal bool IsAboutTarget =>
            Details.TryGetValue(SubjectDetail, out var subject) && string.Equals(subject, SubjectTargetValue, StringComparison.Ordinal);

        /// <summary>
        /// True when an earlier attempt of the same SDK call (same request id, same bytes) got no answer or an answer that does not
        /// prove nothing committed (<c>COMMIT_UNKNOWN_RETRY</c>, <c>REQUEST_TIMEOUT</c>, an unexpected proxy response), or when the call
        /// resends a request id an earlier call left unknown (<c>ResendPendingAsync</c>, or a caller-owned id still in the pending
        /// store), so it may have committed whatever this error's own code says (review r1 C1, r2 C1). Logins never retry such attempts,
        /// so it is always false for them.
        /// </summary>
        public bool EarlierAttemptMayHaveCommitted { get; private set; }

        /// <summary>
        /// True when the whole SDK call — every attempt the SDK sent — definitely committed nothing: this error's code is on the
        /// <see cref="ErrorCodes.IsDefinitelyNotCommitted"/> list and no earlier attempt may have committed
        /// (<see cref="EarlierAttemptMayHaveCommitted"/>). False = unknown. Use it to decide whether a new call (a login, or a command
        /// with a new request id) can be sent without applying the work twice.
        /// </summary>
        public bool IsDefinitelyNotCommitted => !EarlierAttemptMayHaveCommitted && ErrorCodes.IsDefinitelyNotCommitted(Code);

        public static GameServerError FromEnvelope(ErrorEnvelope envelope, int httpStatus) =>
            new GameServerError(
                envelope.Code,
                envelope.CodeNumber,
                httpStatus,
                envelope.Message,
                envelope.Retryable,
                envelope.RetryAfterMs,
                envelope.RequestId,
                new Dictionary<string, string>(envelope.Details));

        public static GameServerError Client(string code, string message, bool retryable = false) =>
            new GameServerError(code, -1, 0, message, retryable, 0, null, new Dictionary<string, string>());

        /// <summary>An SDK-made error of a call that used <paramref name="requestId"/> (network, invalid response; FG-022).</summary>
        public static GameServerError Client(string code, string message, bool retryable, string? requestId) =>
            new GameServerError(code, -1, 0, message, retryable, 0, requestId, new Dictionary<string, string>());

        public override string ToString() => $"{Code} ({HttpStatus}): {Message}";

        /// <summary>Marks the error with what the earlier attempts of its call left unknown (set once, by the client's retry loop).</summary>
        internal GameServerError AfterAttempts(bool earlierAttemptMayHaveCommitted)
        {
            EarlierAttemptMayHaveCommitted = earlierAttemptMayHaveCommitted;
            return this;
        }
    }

    public sealed class GameServerException : Exception
    {
        public GameServerException(GameServerError error, Exception? inner = null)
            : base(error.ToString(), inner)
        {
            Error = error;
        }

        public GameServerError Error { get; }
    }
}
