using GameServer.Errors;
using GameServer.Platform.Queries;
using GameServer.Queries;

namespace GameServer.TestKit;

/// <summary>
/// What a query handler did on a <see cref="QueryContextDouble"/> and what the runner would answer (slice 020, FR-050).
/// </summary>
/// <param name="Outcome">The handler's outcome; null when it threw.</param>
/// <param name="Code">
/// The code the client would get: <c>OK</c>, the rejection code, the code of a thrown <see cref="GameServerException"/> (e.g.
/// <c>AGGREGATE_UNREADABLE</c>), or <c>INTERNAL</c> for a module bug (a violation, another exception, an account code, FR-024).
/// </param>
/// <param name="Violations">The double's violations, then the account-code line when the handler answered one; empty when none.</param>
/// <param name="Reads">The aggregates read, in call order.</param>
/// <param name="Exception">What the handler threw, if anything.</param>
public sealed record QueryCheckReport<TResult>(
    QueryOutcome<TResult>? Outcome,
    string Code,
    IReadOnlyList<string> Violations,
    IReadOnlyList<RecordedRead> Reads,
    Exception? Exception)
{
    /// <summary>The handler answered OK and broke no rule.</summary>
    public bool IsOk => Code == CoreErrorCodes.Ok.Name && Violations.Count == 0;
}

/// <summary>Runs a query handler on a <see cref="QueryContextDouble"/> and reports it like the runner would answer (FR-050).</summary>
public static class QueryCheck
{
    /// <summary>
    /// Calls <paramref name="handler"/> once with <paramref name="context"/> and <paramref name="request"/>; never throws for what the
    /// handler does (an exception is in the report).
    /// </summary>
    public static async Task<QueryCheckReport<TResult>> RunAsync<TRequest, TResult>(
        IQueryHandler<TRequest, TResult> handler,
        QueryContextDouble context,
        TRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(context);
        QueryOutcome<TResult>? outcome = null;
        Exception? exception = null;
        try
        {
            outcome = await handler.HandleAsync(context, request, cancellationToken);
        }
#pragma warning disable CA1031 // The report carries whatever the handler threw.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            exception = ex;
        }

        var violations = context.Violations.ToList();
        var code = exception switch
        {
            null => outcome!.Value.IsOk ? CoreErrorCodes.Ok : outcome.Value.Error ?? CoreErrorCodes.Internal,
            GameServerException { Code: var thrown } => thrown,
            _ => CoreErrorCodes.Internal,
        };
        if (QueryRunner.IsAccountCode(code))
        {
            violations.Add(
                $"Query '{context.Descriptor.Operation}' answered {code.Name}; a query never answers ACCOUNT_DELETED, ACCOUNT_SUSPENDED or SESSION_REPLACED " +
                "(the client would end its own session), so the runner answers INTERNAL (FR-024).");
            code = CoreErrorCodes.Internal;
        }

        return new QueryCheckReport<TResult>(outcome, code.Name, violations, context.Reads, exception);
    }
}
