using System.Collections.Concurrent;
using System.Diagnostics;
using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Queries;
using GameServer.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace GameServer.Platform.Queries;

/// <summary>
/// Runs read-only queries (slice 020, FG-048, FR-003): no transaction, no receipt, no outbox, no claim, no write. The handler reads
/// aggregates by key through <see cref="QueryContext"/> (no N1QL). Queries of one player are bounded by
/// <see cref="PerPlayerQueryLimiter"/>; command guards (e.g. command-scope bans) do not apply: a read changes nothing.
/// </summary>
public sealed class QueryRunner(
    ModuleRegistry registry,
    PlayerSnapshotReader reader,
    IPlayerStatusSource statuses,
    IHiddenStateMembers hidden,
    ClientStateFilters filters,
    IGameConfig config,
    IClock clock,
    PerPlayerQueryLimiter limiter,
    PlatformMetrics metrics,
    IServiceProvider services,
    ILoggerFactory loggers) : IQueryRunner
{
    /// <summary>Log category of the query failure lines.</summary>
    internal const string LogCategory = "GameServer.Queries";

    private readonly ILogger _logger = loggers.CreateLogger(LogCategory);

    // The aggregate descriptors of each query's Reads, built on its first run: registrations never change after startup.
    private readonly ConcurrentDictionary<QueryRegistration, IReadOnlyDictionary<string, PlayerAggregateDescriptor>> _reads = new();

    public async Task<QueryExecution> ExecuteAsync(QueryInvocation invocation, CancellationToken requestAborted)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        var started = Stopwatch.GetTimestamp();
        string? code = null;
        try
        {
            var execution = await ExecuteCoreAsync(invocation, requestAborted);
            code = execution.Code.Name;
            return execution;
        }
        catch (GameServerException ex)
        {
            code = ex.Code.Name;
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            code = CoreErrorCodes.Internal.Name;
            throw;
        }
        finally
        {
            // A client that went away is not counted, as for commands.
            if (code is not null)
            {
                metrics.QueryCompleted(invocation.Operation, code, Stopwatch.GetElapsedTime(started));
            }
        }
    }

    /// <summary>
    /// Codes the SDK acts on for the whole client (<c>GameServerClient.Notify</c>): <c>SESSION_REPLACED</c>, <c>ACCOUNT_DELETED</c>,
    /// <c>ACCOUNT_SUSPENDED</c>, <c>SWITCH_ACCOUNT</c> (session cleared or account blocked) and <c>MAINTENANCE</c>,
    /// <c>UPDATE_REQUIRED</c> (app-wide gate events). Authentication and the gate answer them before a query runs; a query
    /// handler or its request mapping never does, whoever they are about (FR-024, review r1 m1).
    /// </summary>
    internal static bool IsClientEventCode(ErrorCode code) =>
        code == CoreErrorCodes.SessionReplaced
        || code == CoreErrorCodes.AccountDeleted
        || code == CoreErrorCodes.AccountSuspended
        || code == CoreErrorCodes.SwitchAccount
        || code == CoreErrorCodes.Maintenance
        || code == CoreErrorCodes.UpdateRequired;

    /// <summary>
    /// FR-024: a client event code from a query handler or its request mapping is a module bug, answered INTERNAL with one Error line
    /// (logged under <see cref="LogCategory"/>).
    /// </summary>
    internal static GameServerException ClientEventCodeRefused(ILogger logger, string operation, string actorId, ErrorCode code, Exception? inner)
    {
        logger.LogError(
            "Query {Operation} of actor {ActorId} answered {Code}; a query never answers SESSION_REPLACED, ACCOUNT_DELETED, ACCOUNT_SUSPENDED, " +
            "SWITCH_ACCOUNT, MAINTENANCE or UPDATE_REQUIRED (the client would end its own session or stop the app), so the answer is INTERNAL. " +
            "Fix: reject with a code of the game, e.g. a 'player unavailable' code (FR-024).",
            operation,
            actorId,
            code.Name);
        return ReportedFailure.Mark(new GameServerException(CoreErrorCodes.Internal, $"Query {operation} answered {code.Name}.", inner));
    }

    private async Task<QueryExecution> ExecuteCoreAsync(QueryInvocation invocation, CancellationToken requestAborted)
    {
        var registration = registry.GetQuery(invocation.Operation);
        var descriptor = registration.Descriptor;
        var actor = invocation.Actor;
        EnsureActorAllowed(descriptor, actor);
        var playerId = actor.PlayerId
            ?? throw new GameServerException(CoreErrorCodes.BadRequest, "Query has no caller player.");

        using var activity = PlatformMetrics.ActivitySource.StartActivity("query " + descriptor.Operation);
        activity?.SetTag("gs.operation", descriptor.Operation);
        activity?.SetTag("gs.player_id", playerId);

        using var lease = await limiter.AcquireAsync(playerId, requestAborted);
        var context = new QueryContext(
            actor,
            clock.UtcNow,
            config,
            descriptor,
            _reads.GetOrAdd(registration, DeclaredReads, registry),
            statuses.GetStatusAsync,
            ReadAsync,
            hidden,
            filters);

        IQueryOutcome outcome;
        byte[] result = [];
        try
        {
            var handler = ActivatorUtilities.CreateInstance(services, registration.HandlerType);
            outcome = await registration.InvokeAsync(handler, context, invocation.Request, requestAborted);
            if (outcome.IsOk)
            {
                result = invocation.EncodeResult(outcome.Result!);
            }
        }
        catch (GameServerException ex) when (IsClientEventCode(ex.Code))
        {
            throw ClientEventCodeRefused(_logger, descriptor.Operation, actor.ActorId, ex.Code, ex);
        }
        catch (GameServerException ex) when (QueryContext.IsOtherPlayerLimit(ex))
        {
            // The request's fault (too many ids), or a limit too low for the feature: one Warning, so it is seen without paging anyone.
            _logger.LogWarning("Query {Operation} of actor {ActorId} refused: {Detail}", descriptor.Operation, actor.ActorId, ex.Detail);
            throw ReportedFailure.Mark(ex);
        }
        catch (GameServerException)
        {
            // Read failures (reported where they happened), rate limits and the handler's own catalog codes keep their code.
            throw;
        }
        catch (TransientStoreException ex)
        {
            // The store did not answer a read in time: nothing was written, the client retries (as the request timeout policy answers).
            _logger.LogWarning(
                ex,
                "Query {Operation} of actor {ActorId} could not read the store ({ExceptionType}); the answer is REQUEST_TIMEOUT, retry after {RetryAfterMs} ms.",
                descriptor.Operation,
                actor.ActorId,
                (ex.InnerException ?? ex).GetType().FullName,
                TransientStoreException.RetryAfterMs);
            throw ReportedFailure.Mark(
                new GameServerException(CoreErrorCodes.RequestTimeout, $"Query {descriptor.Operation} could not read the store.", ex)
                {
                    RetryAfterMs = TransientStoreException.RetryAfterMs,
                });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Query {Operation} of actor {ActorId} failed: {ExceptionType}.", descriptor.Operation, actor.ActorId, ex.GetType().FullName);
            throw ReportedFailure.Mark(new GameServerException(CoreErrorCodes.Internal, $"Query {descriptor.Operation} failed.", ex));
        }

        if (outcome.IsOk)
        {
            return new QueryExecution(CoreErrorCodes.Ok, result, QueryExecution.EmptyDetails);
        }

        var code = outcome.Error ?? CoreErrorCodes.Internal;
        if (IsClientEventCode(code))
        {
            throw ClientEventCodeRefused(_logger, descriptor.Operation, actor.ActorId, code, inner: null);
        }

        if (code == CoreErrorCodes.Ok)
        {
            // A rejection must not read as success with an empty result (review r1 m6).
            _logger.LogError(
                "Query {Operation} of actor {ActorId} rejected with OK; the answer is INTERNAL. Fix: return QueryOutcome.Ok(result), or reject with a code of the game.",
                descriptor.Operation,
                actor.ActorId);
            throw ReportedFailure.Mark(new GameServerException(CoreErrorCodes.Internal, $"Query {descriptor.Operation} rejected with OK."));
        }

        if (code.HttpStatus != 200)
        {
            throw new GameServerException(code, $"Query {descriptor.Operation} rejected with {code.Name}.") { Details = outcome.Details };
        }

        return new QueryExecution(code, [], outcome.Details ?? QueryExecution.EmptyDetails);
    }

    /// <summary>Player queries run for players only (SEC-08), behind the endpoint metadata; before the limiter and any read.</summary>
    private static void EnsureActorAllowed(QueryDescriptor descriptor, ActorContext actor)
    {
        if (descriptor.Profile != SecurityProfile.Player || actor.ActorType != ActorType.Player)
        {
            throw new GameServerException(
                CoreErrorCodes.Forbidden,
                $"Actor {actor.ActorType} may not run query {descriptor.Operation} ({descriptor.Profile}).");
        }
    }

    private static IReadOnlyDictionary<string, PlayerAggregateDescriptor> DeclaredReads(QueryRegistration registration, ModuleRegistry registry) =>
        registration.Descriptor.Reads.Distinct(StringComparer.Ordinal).ToDictionary(id => id, registry.GetAggregate, StringComparer.Ordinal);

    private Task<LoadedAggregate> ReadAsync(string playerId, PlayerAggregateDescriptor descriptor, bool otherPlayer, CancellationToken cancellationToken) =>
        otherPlayer
            ? reader.ReadClientVisibleAsync(playerId, descriptor.AggregateId, cancellationToken)
            : reader.ReadOneAsync(playerId, descriptor.AggregateId, cancellationToken);
}
