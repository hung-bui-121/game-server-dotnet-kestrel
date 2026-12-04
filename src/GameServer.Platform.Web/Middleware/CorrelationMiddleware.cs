using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Web.Middleware;

/// <summary>
/// Correlation id = <c>X-Request-Id</c> (research R7, OBS-04). A valid client UUID is kept and is the
/// command requestId; otherwise the server generates one for correlation only.
/// </summary>
public sealed class CorrelationMiddleware(RequestDelegate next, ILogger<CorrelationMiddleware> logger)
{
    public const string HeaderName = "X-Request-Id";
    private const string ItemKey = "gs.correlation";
    private const string ClientItemKey = "gs.client-request-id";
    private const string LogScopeKey = "RequestId";

    public async Task InvokeAsync(HttpContext context)
    {
        var header = context.Request.Headers[HeaderName].ToString();
        string correlationId;
        if (Guid.TryParse(header, out var parsed))
        {
            correlationId = parsed.ToString("D");
            context.Items[ClientItemKey] = correlationId;
        }
        else
        {
            correlationId = Guid.NewGuid().ToString("D");
        }

        context.Items[ItemKey] = correlationId;
        context.Response.Headers[HeaderName] = correlationId;
        Activity.Current?.SetTag("gs.request_id", correlationId);

        using (BeginLogScope(logger, correlationId))
        {
            await next(context);
        }
    }

    /// <summary>
    /// The log scope that puts <paramref name="correlationId"/> on every line as <c>RequestId</c>; nested inside the host's own
    /// request scope, whose <c>RequestId</c> is the connection's trace identifier, so this one wins.
    /// </summary>
    internal static IDisposable? BeginLogScope(ILogger logger, string correlationId) =>
        logger.BeginScope(new Dictionary<string, object> { [LogScopeKey] = correlationId });

    /// <summary>Correlation id of the request (always set by this middleware).</summary>
    public static string GetCorrelationId(HttpContext context) =>
        context.Items[ItemKey] as string ?? context.TraceIdentifier;

    /// <summary>The client-supplied UUID, or null if missing/invalid.</summary>
    public static string? GetClientRequestId(HttpContext context) => context.Items[ClientItemKey] as string;
}
