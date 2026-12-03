using GameServer.Errors;

namespace GameServer.Queries;

/// <summary>
/// Business logic of a read-only query (slice 020). It reads through <see cref="IQueryContext"/> only and never writes; created from
/// DI per call (constructor injection), like a command handler.
/// </summary>
public interface IQueryHandler<in TRequest, TResult>
{
    ValueTask<QueryOutcome<TResult>> HandleAsync(IQueryContext context, TRequest request, CancellationToken cancellationToken);
}

/// <summary>Untyped view of a query outcome.</summary>
public interface IQueryOutcome
{
    bool IsOk { get; }

    object? Result { get; }

    /// <summary>The rejection code when <see cref="IsOk"/> is false; null for OK.</summary>
    ErrorCode? Error { get; }

    /// <summary>
    /// Details of a rejection: in <c>QueryResponse.details</c> for a business code (HTTP 200), in the error envelope for any other
    /// code. They reach the client: keep them safe to show (no secrets, nothing another player keeps private).
    /// </summary>
    IReadOnlyDictionary<string, string>? Details { get; }
}

/// <summary>Result of a query handler: a result, or a rejection code answered like a command's (HTTP 200 business codes in the response).</summary>
public readonly record struct QueryOutcome<TResult> : IQueryOutcome
{
    private QueryOutcome(bool isOk, TResult? result, ErrorCode? error, IReadOnlyDictionary<string, string>? details)
    {
        IsOk = isOk;
        Result = result;
        Error = error;
        Details = details;
    }

    public bool IsOk { get; }

    public TResult? Result { get; }

    public ErrorCode? Error { get; }

    public IReadOnlyDictionary<string, string>? Details { get; }

    object? IQueryOutcome.Result => Result;

    public static QueryOutcome<TResult> Ok(TResult result) => new(true, result, null, null);

    /// <summary>
    /// Rejects the query: a business code (HTTP 200) is answered in <c>QueryResponse</c> with <paramref name="details"/>, any other
    /// code as an error envelope. Never <c>ACCOUNT_DELETED</c>, <c>ACCOUNT_SUSPENDED</c> or <c>SESSION_REPLACED</c>: the client
    /// would end its own session; the framework answers INTERNAL instead (FR-024).
    /// </summary>
    public static QueryOutcome<TResult> Reject(ErrorCode error, IReadOnlyDictionary<string, string>? details = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        return new(false, default, error, details);
    }
}
