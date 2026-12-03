#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Google.Protobuf;
using GameServer.Protocol.Core.V1;

namespace GameServer.Client
{
    /// <summary>
    /// Outcome of a read-only query (slice 020, FG-047c): <c>OK</c> with its value, or a business code (HTTP 200). Nothing was written
    /// on the server, so a query can always be sent again.
    /// </summary>
    public sealed class QueryResult<TResult>
        where TResult : class, IMessage<TResult>
    {
        public QueryResult(QueryResponse response, TResult? value)
        {
            Response = response ?? throw new ArgumentNullException(nameof(response));
            Value = value;
        }

        public QueryResponse Response { get; }

        public string Code => Response.Code;

        public bool IsOk => Response.Code == ErrorCodes.Ok;

        /// <summary>The query's result; null when rejected.</summary>
        public TResult? Value { get; }

        /// <summary>Details of a business rejection (empty for OK).</summary>
        public IReadOnlyDictionary<string, string> Details => Response.Details;
    }

    /// <summary>Read-only queries (slice 020, FR-040, FR-041).</summary>
    public sealed partial class GameServerClient
    {
        /// <summary>
        /// Sends a read-only query to a generated query route (summary "query &lt;op&gt;"). Retried like a read (transport failures and
        /// retryable codes, <c>RetryMode.Idempotent</c>), with a new request id per call (for correlation only); never recorded in the
        /// pending-command store and no section is updated. A business code is returned in the result; transport errors, non-200
        /// codes and an unreadable answer throw <see cref="GameServerException"/>.
        /// </summary>
        public async Task<QueryResult<TResult>> SendQueryAsync<TResult>(
            string route,
            IMessage request,
            MessageParser<TResult> resultParser,
            CancellationToken cancellationToken = default)
            where TResult : class, IMessage<TResult>
        {
            if (route == null)
            {
                throw new ArgumentNullException(nameof(route));
            }

            if (request == null)
            {
                throw new ArgumentNullException(nameof(request));
            }

            if (resultParser == null)
            {
                throw new ArgumentNullException(nameof(resultParser));
            }

            var requestId = NewRequestId();
            var response = await SendAsync(
                "POST", route, request.ToByteArray(), RequireToken(), RetryMode.Idempotent, QueryResponse.Parser, r => r.ServerTimeUtcMs, requestId, cancellationToken);
            if (string.IsNullOrEmpty(response.Code))
            {
                throw new GameServerException(GameServerError.Client(ErrorCodes.InvalidResponse, "Query response without a code.", false, requestId));
            }

            if (response.Code != ErrorCodes.Ok)
            {
                return new QueryResult<TResult>(response, null);
            }

            try
            {
                return new QueryResult<TResult>(response, resultParser.ParseFrom(response.Result));
            }
            catch (InvalidProtocolBufferException ex)
            {
                throw new GameServerException(GameServerError.Client(ErrorCodes.InvalidResponse, "Malformed query result.", false, requestId), ex);
            }
        }
    }
}
