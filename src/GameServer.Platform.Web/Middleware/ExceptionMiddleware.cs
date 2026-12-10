using GameServer.Errors;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using GameServer.Platform.Web.Errors;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Web.Middleware;

/// <summary>
/// Outermost error middleware (inside the request event's middleware): maps exceptions to catalog codes (API-04, API-05) and turns unmatched
/// routes into catalog 404s. Unknown exceptions become 500 <c>INTERNAL</c> without details; a store read that timed out
/// (<see cref="TransientStoreException"/>) becomes the retryable 503 <c>REQUEST_TIMEOUT</c> with one Warning. A reported failure (a read failure, FG-029, or
/// a failed account creation, <see cref="ReportedFailure"/>) gets its envelope but no second log line. Its lines carry the request's
/// correlation id (<see cref="CorrelationMiddleware"/>) as <c>RequestId</c>, like every line logged inside the pipeline.
/// </summary>
public sealed class ExceptionMiddleware(RequestDelegate next, ErrorResponseWriter writer, ILogger<ExceptionMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        try
        {
            await next(context);
            if (context.Response.StatusCode == StatusCodes.Status404NotFound && !context.Response.HasStarted && context.GetEndpoint() is null)
            {
                await writer.WriteAsync(context, CoreErrorCodes.NotFound);
            }
        }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            // Client went away; nothing to write.
        }
        catch (Exception ex)
        {
            // This middleware runs outside CorrelationMiddleware, whose log scope has ended once an exception reaches here: without
            // this scope the line would carry only the host's RequestId (the connection's trace identifier), not X-Request-Id.
            using (CorrelationMiddleware.BeginLogScope(logger, CorrelationMiddleware.GetCorrelationId(context)))
            {
                await WriteErrorAsync(context, ex);
            }
        }
    }

    private async Task WriteErrorAsync(HttpContext context, Exception exception)
    {
        switch (exception)
        {
            case GameServerException ex:
                // A read failure or a failed account creation was already logged once where it happened (FR-026, T082 m1).
                var reported = ReportedFailure.IsReported(ex);
                if (!reported && ex.Code.HttpStatus >= 500)
                {
                    logger.LogError(ex, "Request failed with {Code}: {Detail}", ex.Code.Name, ex.Detail);
                }
                else if (!reported)
                {
                    logger.LogInformation("Request rejected with {Code}: {Detail}", ex.Code.Name, ex.Detail);
                }

                await writer.WriteAsync(context, ex.Code, ex.RetryAfterMs, DetailsOf(ex), ex.Errors);
                break;
            case TransientStoreException ex:
                // A store read that timed out (sections, snapshot, authentication): nothing was written, the client retries.
                logger.LogWarning(
                    ex,
                    "Store read failed ({ExceptionType}); the answer is {Code}, retry after {RetryAfterMs} ms.",
                    (ex.InnerException ?? ex).GetType().FullName,
                    CoreErrorCodes.RequestTimeout.Name,
                    TransientStoreException.RetryAfterMs);
                await writer.WriteAsync(context, CoreErrorCodes.RequestTimeout, TransientStoreException.RetryAfterMs);
                break;
            case BadHttpRequestException ex:
                var code = ex.StatusCode == StatusCodes.Status413PayloadTooLarge ? CoreErrorCodes.PayloadTooLarge : CoreErrorCodes.BadRequest;
                logger.LogInformation(ex, "Bad HTTP request: {Code}", code.Name);
                await writer.WriteAsync(context, code);
                break;
            case InvalidProtocolBufferException ex:
                logger.LogInformation(ex, "Invalid Protobuf body.");
                await writer.WriteAsync(context, CoreErrorCodes.BadRequest);
                break;
            default:
                logger.LogError(exception, "Unhandled exception.");
                await writer.WriteAsync(context, CoreErrorCodes.Internal);
                break;
        }
    }

    /// <summary>
    /// The exception's details plus <c>retry=new_request</c> when it asks for a new request id (slice 028 FR-081) and
    /// <c>subject=target</c> when it is about another player (FR-080, review r1 m1).
    /// </summary>
    private static IReadOnlyDictionary<string, string>? DetailsOf(GameServerException exception)
    {
        if (!exception.RetryWithNewRequestId && !exception.AboutTarget)
        {
            return exception.Details;
        }

        var details = exception.Details is null ? new Dictionary<string, string>() : new Dictionary<string, string>(exception.Details);
        if (exception.RetryWithNewRequestId)
        {
            details[ErrorDetails.Retry] = ErrorDetails.RetryNewRequest;
        }

        if (exception.AboutTarget)
        {
            details[ErrorDetails.Subject] = ErrorDetails.SubjectTarget;
        }

        return details;
    }
}
