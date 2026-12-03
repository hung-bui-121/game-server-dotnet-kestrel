using System.Diagnostics;
using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Diagnostics;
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
    /// Codes that end the client's own session or lock it out (the SDK clears its session on them): the query pipeline never
    /// answers them, whoever they are about (FR-024).
    /// </summary>
    internal static bool IsAccountCode(ErrorCode code) =>
        code == CoreErrorCodes.AccountDeleted || code == CoreErrorCodes.AccountSuspended || code == CoreErrorCodes.SessionReplaced;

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
            descriptor.Reads.Distinct(StringComparer.Ordinal).ToDictionary(id => id, registry.GetAggregate, StringComparer.Ordinal),
            statuses.GetStatusAsync,
            ReadAsync);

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
        catch (GameServerException ex) when (IsAccountCode(ex.Code))
        {
            throw AccountCodeRefused(descriptor.Operation, actor, ex.Code, ex);
        }
        catch (GameServerException)
        {
            // Read failures (reported where they happened), rate limits and the handler's own catalog codes keep their code.
            throw;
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
        if (IsAccountCode(code))
        {
            throw AccountCodeRefused(descriptor.Operation, actor, code, inner: null);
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

    /// <summary>FR-024: an account code from a query handler is a module bug, answered INTERNAL with one Error line.</summary>
    private GameServerException AccountCodeRefused(string operation, ActorContext actor, ErrorCode code, Exception? inner)
    {
        _logger.LogError(
            "Query {Operation} of actor {ActorId} answered {Code}; a query never answers ACCOUNT_DELETED, ACCOUNT_SUSPENDED or SESSION_REPLACED " +
            "(the client would end its own session), so the answer is INTERNAL. Fix: reject with a code of the game, e.g. a 'player unavailable' code (FR-024).",
            operation,
            actor.ActorId,
            code.Name);
        return ReportedFailure.Mark(new GameServerException(CoreErrorCodes.Internal, $"Query {operation} answered {code.Name}.", inner));
    }

    private Task<LoadedAggregate> ReadAsync(string playerId, PlayerAggregateDescriptor descriptor, bool otherPlayer, CancellationToken cancellationToken) =>
        otherPlayer
            ? reader.ReadClientVisibleAsync(playerId, descriptor.AggregateId, cancellationToken)
            : reader.ReadOneAsync(playerId, descriptor.AggregateId, cancellationToken);
}
