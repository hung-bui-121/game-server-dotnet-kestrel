using GameServer.Errors;

namespace GameServer.Modules.Identity;

/// <summary>Rejected provider proofs of <c>identity.link</c> and provider login.</summary>
internal static class ProofFailures
{
    /// <summary>
    /// The same failure asking the client for a new request id (slice 028 FR-082 <b>[DEFAULT]</b>): a provider proof is one-time or
    /// short-lived, so a resend of the same request can never succeed, and nothing was committed.
    /// </summary>
    public static GameServerException RetryWithNewRequestId(GameServerException failure) =>
        new(failure.Code, failure.Detail, failure)
        {
            RetryAfterMs = failure.RetryAfterMs,
            Details = failure.Details,
            Errors = failure.Errors,
            RetryWithNewRequestId = true,
        };
}
