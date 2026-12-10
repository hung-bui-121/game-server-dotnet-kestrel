using System.Globalization;
using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Persistence;
using GameServer.Platform.Web.Aggregates;
using GameServer.Platform.Web.Hosting;
using GameServer.Platform.Web.Queries;
using GameServer.Platform.Web.Routing;
using GameServer.Queries;
using GameServer.Routing;
using GameServer.Tests.Shared;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using CounterWire = Sample.Counter.Protocol.V1;
using IdentityWire = GameServer.Modules.Identity.Protocol.V1;

namespace GameServer.Platform.Web.Tests;

/// <summary>What the probe query handler does (wire: <c>IncrementRequest.by</c>).</summary>
public enum ProbeMode
{
    /// <summary>Reads the target's profile and card; <c>QPROBE_UNAVAILABLE</c> when the target is unavailable.</summary>
    Card = 0,

    /// <summary>Reads <c>qp_secret</c>, which the card query does not declare (INTERNAL).</summary>
    Undeclared = 1,

    /// <summary>Rejects with the business code <c>QPROBE_UNAVAILABLE</c> and details.</summary>
    RejectBusiness = 2,

    /// <summary>Rejects with the 409 code <c>QPROBE_CONFLICT</c> and details.</summary>
    RejectConflict = 3,

    /// <summary>Rejects with <c>ACCOUNT_DELETED</c> (refused by the framework, FR-024).</summary>
    RejectAccountDeleted = 4,

    /// <summary>Throws <c>SESSION_REPLACED</c> (refused by the framework, FR-024).</summary>
    ThrowSessionReplaced = 5,

    /// <summary>Throws <see cref="InvalidOperationException"/>.</summary>
    Throw = 6,

    /// <summary>Reads the card and maps a typed read failure to <c>QPROBE_BROKEN</c>.</summary>
    CatchUnreadable = 7,

    /// <summary>Returns the target's status only.</summary>
    Status = 8,

    /// <summary>Reads the target's profile: display name and whether its hidden members (ban, identities) reached the handler.</summary>
    Profile = 9,

    /// <summary>Self query: the caller's own card name (a member hidden from other players).</summary>
    SelfCardName = 10,

    /// <summary>Rejects with <c>OK</c> (answered INTERNAL, review r1 m6).</summary>
    RejectOk = 11,

    /// <summary>Rejects with <c>SWITCH_ACCOUNT</c> (refused by the framework, review r1 m1).</summary>
    RejectSwitchAccount = 12,

    /// <summary>Throws <c>MAINTENANCE</c> (refused by the framework, review r1 m1).</summary>
    ThrowMaintenance = 13,

    /// <summary>Rejects with <c>UPDATE_REQUIRED</c> (refused by the framework, review r1 m1).</summary>
    RejectUpdateRequired = 14,

    /// <summary>The request mapping (<c>toDomain</c>) throws <c>ACCOUNT_DELETED</c> (refused by the framework, review r1 m1).</summary>
    MapAccountDeleted = 15,

    /// <summary>Asks the status of every player id of the comma-separated target, in order; the result is how many were asked.</summary>
    StatusOfEach = 16,

    /// <summary>Reads the card of every player id of the comma-separated target, in order; the result is how many were read.</summary>
    CardOfEach = 17,
}

/// <summary>State of the client-visible probe aggregate <c>qp_card</c>.</summary>
public sealed record QpCardState
{
    public string Name { get; init; } = string.Empty;

    public long Score { get; init; }
}

/// <summary>State of the server-only probe aggregate <c>qp_secret</c>.</summary>
public sealed record QpSecretState
{
    public string Secret { get; init; } = string.Empty;
}

public sealed record ProbeQuery(string TargetId, ProbeMode Mode);

public static class QueryProbeCodes
{
    public static readonly ErrorCode Unavailable = new(21101, "QPROBE_UNAVAILABLE", 200, false, "The probe target is unavailable.");
    public static readonly ErrorCode Conflict = new(21102, "QPROBE_CONFLICT", 409, false, "The probe conflicts.");
    public static readonly ErrorCode Broken = new(21103, "QPROBE_BROKEN", 200, false, "The probe target cannot be read.");

    public static ErrorCodeSet All { get; } = new(21100, 21199, Unavailable, Conflict, Broken);
}

/// <summary><c>qprobe.card</c>: AnyPlayer, reads <c>profile</c> and <c>qp_card</c>; behaviour by <see cref="ProbeMode"/>.</summary>
public sealed class ProbeCardHandler : IQueryHandler<ProbeQuery, string>
{
    public static QueryDescriptor Descriptor { get; } =
        new("qprobe.card", [IdentityAggregates.Profile, QueryProbeModule.Card], QueryTarget.AnyPlayer);

    public async ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken)
    {
        switch (request.Mode)
        {
            case ProbeMode.Undeclared:
                await context.ReadAsync<QpSecretState>(request.TargetId, QueryProbeModule.Secret, cancellationToken);
                return QueryOutcome<string>.Ok("unreachable");
            case ProbeMode.RejectBusiness:
                return QueryOutcome<string>.Reject(QueryProbeCodes.Unavailable, new Dictionary<string, string> { ["why"] = "business" });
            case ProbeMode.RejectConflict:
                return QueryOutcome<string>.Reject(QueryProbeCodes.Conflict, new Dictionary<string, string> { ["why"] = "conflict" });
            case ProbeMode.RejectAccountDeleted:
                return QueryOutcome<string>.Reject(CoreErrorCodes.AccountDeleted);
            case ProbeMode.ThrowSessionReplaced:
                throw new GameServerException(CoreErrorCodes.SessionReplaced, "probe");
            case ProbeMode.Throw:
                throw new InvalidOperationException("probe handler failure");
            case ProbeMode.RejectOk:
                return QueryOutcome<string>.Reject(CoreErrorCodes.Ok);
            case ProbeMode.RejectSwitchAccount:
                return QueryOutcome<string>.Reject(CoreErrorCodes.SwitchAccount);
            case ProbeMode.ThrowMaintenance:
                throw new GameServerException(CoreErrorCodes.Maintenance, "probe");
            case ProbeMode.RejectUpdateRequired:
                return QueryOutcome<string>.Reject(CoreErrorCodes.UpdateRequired);
            case ProbeMode.Profile:
                var profile = await context.ReadAsync<ProfileState>(request.TargetId, IdentityAggregates.Profile, cancellationToken);
                return profile.IsAvailable
                    ? QueryOutcome<string>.Ok($"{profile.State.DisplayName}|ban:{profile.State.Ban is not null}|ids:{profile.State.Identities.Count}")
                    : QueryOutcome<string>.Reject(QueryProbeCodes.Unavailable);
            case ProbeMode.Status:
                return QueryOutcome<string>.Ok((await context.GetPlayerStatusAsync(request.TargetId, cancellationToken)).ToString());
            case ProbeMode.StatusOfEach:
            case ProbeMode.CardOfEach:
                var ids = request.TargetId.Split(',');
                foreach (var id in ids)
                {
                    if (request.Mode == ProbeMode.StatusOfEach)
                    {
                        await context.GetPlayerStatusAsync(id, cancellationToken);
                    }
                    else
                    {
                        await context.ReadAsync<QpCardState>(id, QueryProbeModule.Card, cancellationToken);
                    }
                }

                return QueryOutcome<string>.Ok(ids.Length.ToString(CultureInfo.InvariantCulture));
            case ProbeMode.CatchUnreadable:
                try
                {
                    return await CardAsync(context, request, cancellationToken);
                }
                catch (GameServerException ex) when (ex.Code == CoreErrorCodes.AggregateUnreadable)
                {
                    return QueryOutcome<string>.Reject(QueryProbeCodes.Broken);
                }

            default:
                return await CardAsync(context, request, cancellationToken);
        }
    }

    private static async Task<QueryOutcome<string>> CardAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken)
    {
        var profile = await context.ReadAsync<ProfileState>(request.TargetId, IdentityAggregates.Profile, cancellationToken);
        var card = await context.ReadAsync<QpCardState>(request.TargetId, QueryProbeModule.Card, cancellationToken);
        return profile.IsAvailable && card.IsAvailable
            ? QueryOutcome<string>.Ok($"{card.State.Name}|{card.State.Score.ToString(CultureInfo.InvariantCulture)}")
            : QueryOutcome<string>.Reject(QueryProbeCodes.Unavailable);
    }
}

/// <summary><c>qprobe.self</c>: Self, reads <c>qp_card</c> and server-only <c>qp_secret</c> of the given player (only the caller is allowed).</summary>
public sealed class ProbeSelfHandler : IQueryHandler<ProbeQuery, string>
{
    public static QueryDescriptor Descriptor { get; } = new("qprobe.self", [QueryProbeModule.Card, QueryProbeModule.Secret]);

    public async ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken)
    {
        if (request.Mode == ProbeMode.SelfCardName)
        {
            return QueryOutcome<string>.Ok((await context.ReadAsync<QpCardState>(request.TargetId, QueryProbeModule.Card, cancellationToken)).State!.Name);
        }

        var secret = await context.ReadAsync<QpSecretState>(request.TargetId, QueryProbeModule.Secret, cancellationToken);
        return QueryOutcome<string>.Ok(secret.State!.Secret);
    }
}

/// <summary>
/// Slice 020: a module with two queries over a client-visible (<c>qp_card</c>) and a server-only (<c>qp_secret</c>) aggregate, for the
/// query pipeline tests. Wire: <c>IncrementRequest</c> (note = target player id, by = <see cref="ProbeMode"/>) → <c>SetDisplayNameResult</c>.
/// </summary>
public sealed class QueryProbeModule(bool mapRoutes = true) : IGameModule, IPlayerApiModule
{
    public const string Card = "qp_card";
    public const string Secret = "qp_secret";

    public static RouteDeclaration CardRoute { get; } = RouteDeclaration.Query(ProbeCardHandler.Descriptor, "/api/v1/qprobe/card");

    public static RouteDeclaration SelfRoute { get; } = RouteDeclaration.Query(ProbeSelfHandler.Descriptor, "/api/v1/qprobe/self");

    public static PlayerAggregateDescriptor<QpCardState> CardDescriptor { get; } = new(Card, 1, clientVisible: true, () => new QpCardState());

    public static PlayerAggregateDescriptor<QpSecretState> SecretDescriptor { get; } = new(Secret, 1, clientVisible: false, () => new QpSecretState());

    public ModuleDescriptor Describe() => new()
    {
        Name = "test.query_probe",
        DependsOn = [IdentityModule.ModuleName],
        Aggregates = [CardDescriptor, SecretDescriptor],
        ErrorCodes = QueryProbeCodes.All,
        Queries =
        [
            Query.Define<ProbeQuery, string>(ProbeCardHandler.Descriptor).HandledBy<ProbeCardHandler>(),
            Query.Define<ProbeQuery, string>(ProbeSelfHandler.Descriptor).HandledBy<ProbeSelfHandler>(),
        ],
        Routes = [CardRoute, SelfRoute],
    };

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        services.AddAggregateWireMapper<QpCardState, CounterWire.CounterState>(
            Card,
            state => new CounterWire.CounterState { Value = state.Score },
            o => o.Hidden(nameof(QpCardState.Name)).MayStayDefault("increments"));
    }

    public void MapPlayerApi(IEndpointRouteBuilder routes)
    {
        if (!mapRoutes)
        {
            return;
        }

        foreach (var route in new[] { CardRoute, SelfRoute })
        {
            routes.MapPlayerQuery<CounterWire.IncrementRequest, ProbeQuery, string>(
                route,
                request => (ProbeMode)request.By == ProbeMode.MapAccountDeleted
                    ? throw new GameServerException(CoreErrorCodes.AccountDeleted, "probe mapping")
                    : new ProbeQuery(request.Note, (ProbeMode)request.By),
                result => new IdentityWire.SetDisplayNameResult { DisplayName = result });
        }
    }

    /// <summary>A host with Identity and this module; <paramref name="services"/> runs after the store is registered.</summary>
    public static Task<TestHost> StartAsync(
        Action<IServiceCollection>? services = null,
        Action<Dictionary<string, string?>>? settings = null,
        Action<GameServerBuilder>? extra = null) =>
        SampleTestHost.StartAsync(
            modules: b =>
            {
                b.AddModule<IdentityModule>().AddModule(new QueryProbeModule());
                extra?.Invoke(b);
            },
            settings: settings,
            services: services);

    public static CounterWire.IncrementRequest Request(string targetId, ProbeMode mode = ProbeMode.Card) => new() { Note = targetId, By = (long)mode };

    /// <summary>Writes the target's card (and optionally its secret) through the platform's aggregate writer.</summary>
    public static async Task SeedAsync(TestHost host, string playerId, string name, long score, string? secret = null)
    {
        var writer = host.Services.GetRequiredService<IPlayerAggregateWriter>();
        await writer.UpdateAsync<QpCardState>(playerId, Card, _ => new QpCardState { Name = name, Score = score }, CancellationToken.None);
        if (secret is not null)
        {
            await writer.UpdateAsync<QpSecretState>(playerId, Secret, _ => new QpSecretState { Secret = secret }, CancellationToken.None);
        }
    }

    /// <summary>Stores a <c>qp_card</c> document whose state does not deserialize (AGGREGATE_UNREADABLE).</summary>
    public static void SeedBrokenCard(TestHost host, string playerId) =>
        host.Store.Seed(
            new DocumentKey(CardDescriptor.Collection, playerId),
            new JsonObject
            {
                ["schemaVersion"] = 1,
                ["rev"] = 1,
                ["updatedAtUtc"] = "2026-12-01T00:00:00.000Z",
                ["state"] = new JsonObject { ["score"] = new JsonObject { ["not"] = "a number" } },
            });
}
