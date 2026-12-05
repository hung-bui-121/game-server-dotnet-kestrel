namespace GameServer.Errors;

/// <summary>
/// Framework keys and values of an error envelope's <c>details</c> that clients act on (slice 028 FR-080, FR-081). Old clients ignore
/// them and behave as before.
/// </summary>
public static class ErrorDetails
{
    /// <summary>Whom the error is about; absent = the caller.</summary>
    public const string Subject = "subject";

    /// <summary>
    /// <see cref="Subject"/> value: the error is about another player the request targets (for example the former holder of an identity),
    /// so the client keeps its session and raises no account-blocked event.
    /// </summary>
    public const string SubjectTarget = "target";

    /// <summary>How the client may retry; absent = the usual rules of the code.</summary>
    public const string Retry = "retry";

    /// <summary>
    /// <see cref="Retry"/> value: this attempt committed nothing and a resend with the same request id cannot succeed, so the client drops
    /// the pending request and retries only with a new request id (and new input). An earlier attempt of the same request id may still
    /// have committed (review r1 m3): a client that saw such an attempt refreshes its state before reporting a failure.
    /// </summary>
    public const string RetryNewRequest = "new_request";
}
