using GameServer.Errors;
using GameServer.Platform;
using GameServer.Platform.Commands;
using GameServer.Platform.Web.Auth;
using GameServer.Platform.Web.Protobuf;
using GameServer.Platform.Web.Requests;
using GameServer.Protocol.Core.V1;
using GameServer.Time;
using Google.Protobuf;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wire = GameServer.Modules.Identity.Protocol.V1;

namespace GameServer.Modules.Identity;

/// <summary>
/// Adds the conflict ticket to the 409 <c>IDENTITY_CONFLICT</c> of <c>identity.link</c> (slice 028 FR-021): after the runner refused, it
/// reads the claim and the holder's profile (committed state, outside the transaction; a stale read only makes the take-over answer
/// <c>changed</c>) and seals a ticket with the holder's session epoch (0 without a profile). A failed read answers the 409 without a
/// ticket and logs a Warning. The holder's id stays inside the sealed ticket.
/// </summary>
internal static class LinkConflictTicketFilter
{
    public const string TicketDetail = "conflict_ticket";

    private const string MappingKeyItem = "GameServer.Identity.LinkMappingKey";
    private const string LogCategory = "GameServer.Modules.Identity.LinkConflict";

    /// <summary>The verified mapping key of this <c>identity.link</c> request, for the filter.</summary>
    public static void Remember(HttpContext http, string mappingKey) => http.Items[MappingKeyItem] = mappingKey;

    public static async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (GameServerException ex) when (ex.Code == CoreErrorCodes.IdentityConflict && context.HttpContext.Items[MappingKeyItem] is string key)
        {
            throw await WithTicketAsync(context.HttpContext, ex, key);
        }
    }

    private static async Task<GameServerException> WithTicketAsync(HttpContext http, GameServerException conflict, string mappingKey)
    {
        var services = http.RequestServices;
        var callerId = services.GetRequiredService<ActorContextAccessor>().GetActor(http).PlayerId!;
        string ticket;
        try
        {
            var mapping = await services.GetRequiredService<IdentityMappings>().GetAsync(mappingKey, http.RequestAborted);
            if (mapping is null || string.Equals(mapping.PlayerId, callerId, StringComparison.Ordinal))
            {
                // Unlinked or linked to the caller since the refusal: no holder to name; linking again answers the current state.
                return conflict;
            }

            var holder = await services.GetRequiredService<ProfileCache>().ReadFreshAsync(mapping.PlayerId, http.RequestAborted);
            ticket = services.GetRequiredService<LinkConflictTickets>().Seal(callerId, mappingKey, mapping.PlayerId, holder?.SessionEpoch ?? 0);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && http.RequestAborted.IsCancellationRequested))
        {
            services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory).LogWarning(
                ex,
                "Link conflict of player {PlayerId}: the holder could not be read; IDENTITY_CONFLICT is answered without a conflict ticket (slice 028 FR-021).",
                callerId);
            return conflict;
        }

        var details = new Dictionary<string, string>(conflict.Details ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            [TicketDetail] = ticket,
        };
        return new GameServerException(conflict.Code, conflict.Detail, conflict) { Details = details, RetryAfterMs = conflict.RetryAfterMs };
    }
}

/// <summary>
/// <c>POST /api/v1/identity/link-conflict</c> (slice 028 FR-030..FR-034): a Player endpoint with query semantics — <see cref="QueryResponse"/>
/// with the business code (HTTP 200), no runner, no receipt, no <c>X-Request-Id</c> requirement.
/// </summary>
internal static class LinkConflictEndpoint
{
    public static async Task HandleAsync(HttpContext http)
    {
        var services = http.RequestServices;
        var options = services.GetRequiredService<GameServerOptions>();
        var request = ProtobufBinding.Parse<Wire.LinkConflictRequest>(await ProtobufBinding.ReadBodyAsync(http, options.Limits.PlayerBodyBytes));
        LinkTakeOverEndpoint.RequireTicketLength(request.ConflictTicket);
        var playerId = services.GetRequiredService<ActorContextAccessor>().GetActor(http).PlayerId!;
        var answer = await services.GetRequiredService<LinkConflictReader>().ReadAsync(playerId, request.ConflictTicket, http.RequestAborted);

        var response = new QueryResponse
        {
            Code = answer.Code.Name,
            ServerTimeUtcMs = services.GetRequiredService<IClock>().UtcNow.ToUnixTimeMilliseconds(),
        };
        if (answer.Code == CoreErrorCodes.Ok)
        {
            response.Result = new Wire.LinkConflictResult
            {
                PendingDeletionUntilUtcMs = answer.PendingDeletionUntilUtc?.ToUnixTimeMilliseconds() ?? 0,
                Summary = ByteString.CopyFrom(answer.Summary ?? []),
                ConflictTicket = answer.Ticket ?? string.Empty,
            }.ToByteString();
        }

        foreach (var (key, value) in answer.Details)
        {
            response.Details.Add(key, value);
        }

        var outcome = http.RequestOutcome();
        outcome.ResultCode = answer.Code.Name;
        outcome.Operation = IdentityModule.LinkConflictOperation;
        await ProtobufBinding.WriteAsync(http, response);
    }
}

/// <summary>
/// The endpoint parts of <c>identity.take_over_link</c> (slice 028 FR-040, FR-041, FR-048, FR-049): the mapper opens the ticket (no
/// credential, no outbound call, no rate counter) and keeps the holder for the hook; the hook refreshes both players' cached profiles
/// (also on a replay), so the holder's sessions end at once on this instance, then counts and logs a committed move.
/// </summary>
internal static class LinkTakeOverEndpoint
{
    public const string MovedResult = "moved";

    public const string AlreadyLinkedResult = "already_linked";

    private const string HolderItem = "GameServer.Identity.TakeOverHolder";
    private const string LogCategory = "GameServer.Modules.Identity.LinkTakeOver";

    /// <summary>400 <c>BAD_REQUEST</c> for a ticket above <see cref="LinkConflictTickets.MaxLength"/> characters, before any work (FR-022).</summary>
    public static void RequireTicketLength(string ticket)
    {
        if (ticket.Length > LinkConflictTickets.MaxLength)
        {
            throw new GameServerException(
                CoreErrorCodes.BadRequest, $"conflict_ticket has {ticket.Length} characters; at most {LinkConflictTickets.MaxLength} are accepted.");
        }
    }

    public static TakeOverLinkCommand ToDomain(Wire.TakeOverLinkRequest wire, HttpContext http)
    {
        RequireTicketLength(wire.ConflictTicket);
        var services = http.RequestServices;
        var playerId = services.GetRequiredService<ActorContextAccessor>().GetActor(http).PlayerId!;
        var ticket = services.GetRequiredService<LinkConflictTickets>().Open(wire.ConflictTicket, playerId);
        if (ticket is not null)
        {
            http.Items[HolderItem] = ticket.HolderId;
        }

        return new TakeOverLinkCommand(ticket);
    }

    public static IMessage ToWire(TakeOverLinkResult result) => new Wire.TakeOverLinkResult
    {
        Provider = result.Provider,
        AlreadyLinked = result.AlreadyLinked,
        FormerHolderPurgeAfterUtcMs = result.FormerHolderPurgeAfterUtc?.ToUnixTimeMilliseconds() ?? 0,
    };

    public static async Task AfterExecuteAsync(CommandExecution execution, HttpContext http)
    {
        var services = http.RequestServices;
        var callerId = services.GetRequiredService<ActorContextAccessor>().GetActor(http).PlayerId!;
        var holderId = http.Items[HolderItem] as string;
        if (!execution.Replayed)
        {
            // Metric and log first: the commit happened, a failing cache refresh must not lose them (as the deletion request's hook).
            var result = Wire.TakeOverLinkResult.Parser.ParseFrom(execution.Result);
            services.GetRequiredService<IdentityMetrics>().LinkTakeOver(result.AlreadyLinked ? AlreadyLinkedResult : MovedResult);
            if (!result.AlreadyLinked)
            {
                services.GetRequiredService<ILoggerFactory>().CreateLogger(LogCategory).LogInformation(
                    "Link take-over: {Provider} identity moved from player {HolderId} to player {CallerId}; policy {Policy}.",
                    result.Provider,
                    holderId,
                    callerId,
                    services.GetRequiredService<IOptions<IdentityOptions>>().Value.LinkTakeOver.FormerHolder);
            }
        }

        var cache = services.GetRequiredService<ProfileCache>();
        await cache.ReadFreshAsync(callerId, CancellationToken.None);
        if (holderId is not null)
        {
            await cache.ReadFreshAsync(holderId, CancellationToken.None);
        }
    }
}
