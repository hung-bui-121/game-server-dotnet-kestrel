#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using GameServer.Protocol.Core.V1;

namespace GameServer.Client
{
    /// <summary>Caller-owned request ids and the opt-in pending-command store (FG-022, contracts/sdk-pending-store.md §4).</summary>
    public sealed partial class GameServerClient
    {
        private static readonly IReadOnlyList<PendingCommand> NoPendingCommands = Array.Empty<PendingCommand>();

        /// <summary>
        /// Entries of the pending-command store (<c>Options.PendingCommands</c>); empty without a store. A snapshot: resending or
        /// discarding inside a <c>foreach</c> over it is safe; read it again for the current entries.
        /// </summary>
        public IReadOnlyList<PendingCommand> PendingCommands => _options.PendingCommands?.Entries ?? NoPendingCommands;

        /// <summary>A fresh request id (lowercase UUID, format D), e.g. to record in the game's own state before sending.</summary>
        public static string NewRequestId() => Guid.NewGuid().ToString("D");

        /// <summary>
        /// SendCommandAsync with a caller-owned request id: every attempt sends it with the same bytes; the same id and bytes in a
        /// later call (also after an app restart) replay the committed command (CMD-02, CMD-07). Null = the SDK generates one.
        /// Throws ArgumentException for an id that is not a UUID in format D, before any network call or disk write. With
        /// <c>Options.PendingCommands</c>, the command is recorded before the first attempt and removed once the server answered
        /// it (a command response with any code, or an error that is not retryable); it stays when the outcome is unknown.
        /// A caller-owned id the game already sent counts as possibly committed (<see cref="GameServerError.IsDefinitelyNotCommitted"/>
        /// false, <see cref="CommandResult{TResult}.EarlierAttemptMayHaveCommitted"/> true) only while it is still in the pending
        /// store (review r2 C1): without a store, or after its entry was removed, the SDK cannot know the id was used. An
        /// <see cref="OperationCanceledException"/> after the first attempt was sent means the outcome is unknown: resend the pending
        /// entry (same id), never a new id (review r2 m2). Sending an id that is already pending (review r3): re-recording keeps the
        /// first send's time, so the entry still ages towards <c>PendingCommandMaxAge</c>; an <see cref="PendingCommandStatus.Expired"/>
        /// or <see cref="PendingCommandStatus.OtherPlayer"/> entry is refused with InvalidOperationException (a resend past the server's
        /// replay window may run the command again; another player's entry is never taken over), and other bytes or another route for
        /// the same id with ArgumentException — all before any network call or disk write. Without a session the call throws the
        /// client <c>UNAUTHENTICATED</c> before any of that; for an id that is already pending it has
        /// <see cref="GameServerError.EarlierAttemptMayHaveCommitted"/> true, and the entry is left as it is (review r4 m1).
        /// </summary>
        public async Task<CommandResult<TResult>> SendCommandAsync<TResult>(
            string route,
            IMessage request,
            MessageParser<TResult> resultParser,
            string? requestId,
            CancellationToken cancellationToken = default)
            where TResult : class, IMessage<TResult>
        {
            var id = requestId == null ? NewRequestId() : NormalizeRequestId(requestId);
            var body = request.ToByteArray();
            var store = _options.PendingCommands;

            // An id already in the store was sent by an earlier call whose outcome stayed unknown (review r2 C1). Looked up before
            // the session check, so even "no session" does not claim nothing committed for it (review r4 m1).
            var existing = store?.Entries.FirstOrDefault(c => string.Equals(c.RequestId, id, StringComparison.Ordinal));
            var token = RequireToken(earlierCallMayHaveCommitted: existing != null);
            var playerId = _session.PlayerId;
            if (existing != null)
            {
                EnsureResendable(existing);
                if (!string.Equals(existing.Route, route, StringComparison.Ordinal) || !existing.BodyBytes.SequenceEqual(body))
                {
                    // Review r3 m1: recording it would leave an entry whose resend the server refuses (IDEMPOTENCY_PAYLOAD_MISMATCH).
                    throw new ArgumentException(
                        $"Request id {id} is already pending with other bytes or another route: the server would refuse the resend with " +
                        "IDEMPOTENCY_PAYLOAD_MISMATCH. Resend the pending entry as it is (ResendPendingAsync), or use a new request id.",
                        nameof(requestId));
                }
            }

            if (store != null && !string.IsNullOrEmpty(playerId))
            {
                // Before the first attempt: from here on the command may reach the server. A re-record keeps the first send's time,
                // so repeated resends never keep an entry younger than the server's replay window (review r3 M1).
                store.Record(new PendingCommand(id, playerId!, route, body, existing?.RecordedAtServerUtc ?? ServerNow));
            }

            return await SendCommandCoreAsync(route, body, id, token, resultParser, existing != null, cancellationToken);
        }

        /// <summary>Review r3 M1: an already-pending id is sent again only by the same player inside its resend window.</summary>
        private void EnsureResendable(PendingCommand existing)
        {
            var id = existing.RequestId;
            switch (StatusOf(existing))
            {
                case PendingCommandStatus.Expired:
                    throw new InvalidOperationException(
                        $"Pending command {id} is Expired: a resend may run it again on the server. Discard it (DiscardPendingCommand).");
                case PendingCommandStatus.OtherPlayer:
                    throw new InvalidOperationException(
                        $"Pending command {id} was recorded for another player (or there is no session): only that player's session may " +
                        "send it again. Log in as that player and resend it, or discard it (DiscardPendingCommand).");
            }
        }

        /// <summary>
        /// <see cref="PendingCommandStatus.OtherPlayer"/> for an entry of another player or without a session;
        /// <see cref="PendingCommandStatus.Expired"/> when it is at least <c>PendingCommandMaxAge</c> old on the server clock
        /// (<see cref="ServerNow"/>, so a device clock change does not move it); otherwise <see cref="PendingCommandStatus.Resendable"/>.
        /// </summary>
        public PendingCommandStatus StatusOf(PendingCommand command)
        {
            if (command == null)
            {
                throw new ArgumentNullException(nameof(command));
            }

            if (!HasSession || !string.Equals(_session.PlayerId, command.PlayerId, StringComparison.Ordinal))
            {
                return PendingCommandStatus.OtherPlayer;
            }

            return ServerNow - command.RecordedAtServerUtc >= _options.PendingCommandMaxAge
                ? PendingCommandStatus.Expired
                : PendingCommandStatus.Resendable;
        }

        /// <summary>
        /// Resends the stored bytes with the stored request id to the stored route, and returns the result like SendCommandAsync (a
        /// committed command answers <c>Replayed</c> with its receipt). The same remove/keep rules apply. Never resends by itself: the
        /// game calls it after login. Throws InvalidOperationException when the entry is not Resendable (another player, expired,
        /// or unknown to the store).
        /// </summary>
        public Task<CommandResult<TResult>> ResendPendingAsync<TResult>(
            PendingCommand command,
            MessageParser<TResult> resultParser,
            CancellationToken cancellationToken = default)
            where TResult : class, IMessage<TResult>
        {
            var status = StatusOf(command);
            if (status != PendingCommandStatus.Resendable)
            {
                throw new InvalidOperationException($"Pending command {command.RequestId} is {status}: only a Resendable entry is resent.");
            }

            if (!PendingCommands.Any(c => string.Equals(c.RequestId, command.RequestId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException($"Pending command {command.RequestId} is not in the store: it was answered or discarded.");
            }

            // The entry exists because an earlier call's outcome stayed unknown (review r2 C1).
            return SendCommandCoreAsync(
                command.Route, command.BodyBytes, command.RequestId, RequireToken(), resultParser, earlierCallMayHaveCommitted: true, cancellationToken);
        }

        /// <summary>Removes an entry (the game decided from state, e.g. an Expired one). Unknown ids are ignored.</summary>
        public void DiscardPendingCommand(string requestId)
        {
            var store = _options.PendingCommands;
            if (store != null && store.Entries.Any(c => string.Equals(c.RequestId, requestId, StringComparison.Ordinal)))
            {
                store.Remove(requestId);
            }
        }

        /// <summary>A UUID in format D (any case) as lowercase; anything else is the caller's bug.</summary>
        private static string NormalizeRequestId(string requestId)
        {
            if (requestId.Length != PendingCommandFormat.RequestIdLength || !Guid.TryParseExact(requestId, "D", out var parsed))
            {
                throw new ArgumentException("The request id must be a UUID in format D (8-4-4-4-12 hex digits), e.g. from GameServerClient.NewRequestId().", nameof(requestId));
            }

            return parsed.ToString("D");
        }

        /// <summary>
        /// A final answer removes the pending entry: an error envelope (the server answered; its codes have numbers) that is not
        /// retryable. SDK-made errors (no response, unreadable response) and retryable answers leave the outcome unknown. An
        /// authentication answer is not final either: the request was refused before the command ran, so the entry stays for a
        /// resend after the next login (T082 m6). <c>ACCOUNT_DELETED</c> is final: no later login of that account can run the
        /// resend (T082 round 2, m3). No answer is final after an earlier attempt of the call that may have committed (no response,
        /// <c>COMMIT_UNKNOWN_RETRY</c>, ...): the entry stays so the resend with the same request id replays it (review r1 C1).
        /// Except <c>retry=new_request</c> (<see cref="GameServerError.RetryWithNewRequest"/>, slice 028 FR-082): final even after such an
        /// attempt — this attempt committed nothing and a resend of the same id can never succeed; whether the earlier attempt committed
        /// stays unknown (<see cref="GameServerError.EarlierAttemptMayHaveCommitted"/> remains true), so the game refreshes its state
        /// before reporting a failure.
        /// </summary>
        private static bool IsFinalAnswer(GameServerError error) =>
            error.CodeNumber >= 0
            && (error.RetryWithNewRequest
                || (!error.Retryable && !error.EarlierAttemptMayHaveCommitted && !IsAuthenticationAnswer(error.Code)));

        /// <summary><c>UNAUTHENTICATED</c>, <c>SESSION_REPLACED</c> and every <c>ACCOUNT_*</c> code except <c>ACCOUNT_DELETED</c> (e.g. suspended).</summary>
        private static bool IsAuthenticationAnswer(string code) =>
            code == ErrorCodes.Unauthenticated
            || code == ErrorCodes.SessionReplaced
            || (code.StartsWith("ACCOUNT_", StringComparison.Ordinal) && code != ErrorCodes.AccountDeleted);

        private async Task<CommandResult<TResult>> SendCommandCoreAsync<TResult>(
            string route,
            byte[] body,
            string requestId,
            string token,
            MessageParser<TResult> resultParser,
            bool earlierCallMayHaveCommitted,
            CancellationToken cancellationToken)
            where TResult : class, IMessage<TResult>
        {
            var store = _options.PendingCommands;
            CommandResponse response;
            bool earlierAttemptMayHaveCommitted;
            try
            {
                (response, earlierAttemptMayHaveCommitted) = await SendTrackedAsync(
                    "POST", route, body, token, RetryMode.Idempotent, CommandResponse.Parser, r => r.ServerTimeUtcMs, requestId, earlierCallMayHaveCommitted,
                    cancellationToken);
            }
            catch (GameServerException ex) when (store != null && IsFinalAnswer(ex.Error))
            {
                store.Remove(requestId);
                throw;
            }

            if (string.IsNullOrEmpty(response.Code))
            {
                throw new GameServerException(GameServerError.Client(ErrorCodes.InvalidResponse, "Command response without a code.", false, requestId));
            }

            // The server answered with its final word for this request id (any code): nothing is left to resend.
            store?.Remove(requestId);

            // From here on the command is known to the server: report problems, never throw (a caller retrying with a new
            // request id would apply it twice).
            TrackConfig(response.ConfigVersion, response.ClientConfigVersion);
            var stale = response.Updates.Where(u => !Sections.Apply(u)).Select(u => u.Id).ToList();
            Sections.MarkUnavailable(response.UnavailableSections);
            var sectionsStale = false;
            if (stale.Count > 0)
            {
                try
                {
                    await RefreshSectionsAsync(stale, cancellationToken);
                }
                catch (Exception ex) when (ex is GameServerException || ex is OperationCanceledException)
                {
                    sectionsStale = true;
                }
            }

            // Every committed answer carries the committed result bytes: OK, and a business code committed with
            // CommandOutcome.Commit(result, code) (PURCHASE_PARKED, BATTLE_EXPIRED, ...; a replay answers the stored bytes). A
            // rejection has no receipt and no result, so it stays null. The Ok clause only matters for a receipt-less fake server.
            TResult? result = null;
            var unreadable = false;
            if (response.Code == ErrorCodes.Ok || !string.IsNullOrEmpty(response.ReceiptId))
            {
                try
                {
                    result = resultParser.ParseFrom(response.Result);
                }
                catch (InvalidProtocolBufferException)
                {
                    unreadable = true;
                }
            }

            return new CommandResult<TResult>(response, result, sectionsStale, unreadable, requestId, earlierAttemptMayHaveCommitted);
        }
    }
}
