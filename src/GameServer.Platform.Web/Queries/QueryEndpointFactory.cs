using GameServer.Errors;
using GameServer.Platform.Queries;
using GameServer.Platform.Web.Auth;
using GameServer.Platform.Web.Protobuf;
using GameServer.Platform.Web.Requests;
using GameServer.Platform.Web.Routing;
using GameServer.Protocol.Core.V1;
using GameServer.Routing;
using GameServer.Time;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Web.Queries;

/// <summary>Maps Player query endpoints onto <see cref="IQueryRunner"/> (slice 020, FR-012).</summary>
public static class QueryEndpointFactory
{
    /// <summary>
    /// Maps <c>POST {route.Template}</c> running the read-only query <c>route.Operation</c>: raw body (≤ <c>Limits:PlayerBodyBytes</c>)
    /// → wire decode → domain request (ARC-02) → runner → <see cref="QueryResponse"/>. Player profile, Protobuf, gate, timeout and the
    /// instance limiter as a command; no <c>X-Request-Id</c> is required (one is generated for correlation only), nothing is written.
    /// Throws <see cref="ArgumentException"/> when the declaration is not a query route (<see cref="RouteDeclaration.Query"/>).
    /// </summary>
    public static IEndpointConventionBuilder MapPlayerQuery<TWireRequest, TRequest, TResult>(
        this IEndpointRouteBuilder routes,
        RouteDeclaration route,
        Func<TWireRequest, TRequest> toDomain,
        Func<TResult, IMessage> toWire)
        where TWireRequest : IMessage<TWireRequest>, new()
        where TRequest : notnull
    {
        ArgumentNullException.ThrowIfNull(routes);
        ArgumentNullException.ThrowIfNull(toDomain);
        ArgumentNullException.ThrowIfNull(toWire);
        var operation = RequireQueryOperation(route);
        return routes.MapPost(route.Template, async (HttpContext http) =>
            {
                var services = http.RequestServices;
                var options = services.GetRequiredService<GameServerOptions>();
                var body = await ProtobufBinding.ReadBodyAsync(http, options.Limits.PlayerBodyBytes);
                var wire = ProtobufBinding.Parse<TWireRequest>(body);
                var actor = services.GetRequiredService<ActorContextAccessor>().GetActor(http);
                var request = ToDomain(services, operation, actor.ActorId, toDomain, wire);
                var invocation = new QueryInvocation(operation, actor, request, result => toWire((TResult)result).ToByteArray());
                var execution = await services.GetRequiredService<IQueryRunner>().ExecuteAsync(invocation, http.RequestAborted);

                var outcome = http.RequestOutcome();
                outcome.ResultCode = execution.Code.Name;
                outcome.Operation = operation;
                await ProtobufBinding.WriteAsync(http, BuildResponse(execution, services.GetRequiredService<IClock>()));
            })
            .WithMetadata(new QueryOperationMetadata(operation))
            .AsPlayerEndpoint()
            .WithDeclaration(route);
    }

    internal static QueryResponse BuildResponse(QueryExecution execution, IClock clock)
    {
        var response = new QueryResponse
        {
            Code = execution.Code.Name,
            Result = ByteString.CopyFrom(execution.Result),
            ServerTimeUtcMs = clock.UtcNow.ToUnixTimeMilliseconds(),
        };
        foreach (var (key, value) in execution.Details)
        {
            response.Details.Add(key, value);
        }

        return response;
    }

    /// <summary>The request mapping is the module's code too: a client event code it throws is refused like the handler's (FR-024, review r1 m1).</summary>
    private static TRequest ToDomain<TWireRequest, TRequest>(
        IServiceProvider services, string operation, string actorId, Func<TWireRequest, TRequest> toDomain, TWireRequest wire)
    {
        try
        {
            return toDomain(wire);
        }
        catch (GameServerException ex) when (QueryRunner.IsClientEventCode(ex.Code))
        {
            var logger = services.GetRequiredService<ILoggerFactory>().CreateLogger(QueryRunner.LogCategory);
            throw QueryRunner.ClientEventCodeRefused(logger, operation, actorId, ex.Code, ex);
        }
    }

    private static string RequireQueryOperation(RouteDeclaration route)
    {
        ArgumentNullException.ThrowIfNull(route);
        if (route.Kind != RouteKind.Query || route.Operation is null)
        {
            throw new ArgumentException(
                $"Route {route} is not a query route: declare it with RouteDeclaration.Query(descriptor, template) to map it as a query (FR-010).",
                nameof(route));
        }

        return route.Operation;
    }
}
