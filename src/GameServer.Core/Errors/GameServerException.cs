namespace GameServer.Errors;

/// <summary>
/// Pipeline error carrying a catalog code. The web layer turns it into an ErrorEnvelope or Problem Details;
/// <see cref="Detail"/> is for logs only and is never sent to clients.
/// </summary>
public sealed class GameServerException : Exception
{
    public GameServerException(ErrorCode code, string? detail = null, Exception? inner = null)
        : base(detail ?? code.SafeMessage, inner)
    {
        Code = code;
        Detail = detail;
    }

    public ErrorCode Code { get; }

    public string? Detail { get; }

    /// <summary>Optional retry hint in milliseconds when <see cref="ErrorCode.Retryable"/>.</summary>
    public int? RetryAfterMs { get; init; }

    /// <summary>Safe structured details sent to the client (for example <c>until</c> of a suspension).</summary>
    public IReadOnlyDictionary<string, string>? Details { get; init; }

    /// <summary>
    /// This attempt committed nothing and the same request id can never succeed (for example a rejected one-time provider proof; an
    /// earlier attempt of that id may have committed): the error envelope gains <c>retry=new_request</c> (<see cref="ErrorDetails.Retry"/>),
    /// merged with <see cref="Details"/> (slice 028 FR-081, review r1 m3).
    /// </summary>
    public bool RetryWithNewRequestId { get; init; }

    /// <summary>
    /// The error is about another player the request targets, not about the caller's account or session (for example a game command
    /// refused because the other player is banned): the error envelope gains <c>subject=target</c> (<see cref="ErrorDetails.Subject"/>),
    /// merged with <see cref="Details"/>, and the SDK keeps the caller's session and raises no account event (slice 028 FR-080, review
    /// r1 m1). Business codes (HTTP 200) never reach those SDK rules and need no mark.
    /// </summary>
    public bool AboutTarget { get; init; }

    /// <summary>
    /// Field errors of an invalid JSON body (JSON path → messages), written as the Problem Details member <c>errors</c> of a
    /// GM endpoint; ignored by the Protobuf error envelope. Messages must be safe to show (API-04).
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? Errors { get; init; }
}
