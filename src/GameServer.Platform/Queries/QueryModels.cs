using GameServer.Actors;
using GameServer.Errors;

namespace GameServer.Platform.Queries;

/// <summary>A decoded query ready to run (slice 020).</summary>
/// <param name="Operation">Registered query operation.</param>
/// <param name="Actor">Authenticated caller; <see cref="ActorContext.PlayerId"/> is the caller's player.</param>
/// <param name="Request">Domain request (never a wire type, ARC-02).</param>
/// <param name="EncodeResult">Encodes the domain result to the bytes of <c>QueryResponse.result</c>.</param>
public sealed record QueryInvocation(string Operation, ActorContext Actor, object Request, Func<object, byte[]> EncodeResult);

/// <summary>Outcome of <see cref="IQueryRunner.ExecuteAsync"/>: OK with the result bytes, or a business code (HTTP 200) with its details.</summary>
public sealed record QueryExecution(ErrorCode Code, byte[] Result, IReadOnlyDictionary<string, string> Details)
{
    internal static readonly IReadOnlyDictionary<string, string> EmptyDetails = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>Single entry point of read-only queries (slice 020, FR-003): no transaction, no receipt, no write.</summary>
public interface IQueryRunner
{
    /// <summary>
    /// Runs the query. Non-200 codes (refusals, rate limit, read failures, a rejection with such a code) are thrown as
    /// <see cref="GameServerException"/>; a business rejection is returned.
    /// </summary>
    Task<QueryExecution> ExecuteAsync(QueryInvocation invocation, CancellationToken requestAborted);
}
