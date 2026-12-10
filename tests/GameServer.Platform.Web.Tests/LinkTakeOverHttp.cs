using System.Net;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using PlayGames = GameServer.Modules.Identity.Protocol.V1.PlayGamesCredential;
using ProfileState = GameServer.Modules.Identity.ProfileState;

namespace GameServer.Platform.Web.Tests;

/// <summary>A logged-in test player.</summary>
internal sealed record Party(string PlayerId, string Token);

/// <summary>
/// Slice 028 test helpers: a holder B linking a Play Games identity (fake adapter, provider <c>pgs</c>), a caller A whose link is refused
/// with a conflict ticket, the summary and the take-over over HTTP.
/// </summary>
internal static class LinkTakeOverHttp
{
    public const string Provider = "pgs";

    public static string NewPgsId() => "g" + Guid.NewGuid().ToString("N")[..20];

    public static string KeyOf(string pgsId) => Provider + ":" + pgsId;

    public static ProviderCredential Pgs(string pgsId) => new() { PlayGames = new PlayGames { ServerAuthCode = FakeIdentityAdapter.Prefix + pgsId } };

    public static async Task<Party> GuestAsync(TestHost host)
    {
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        return new Party(login.PlayerId, login.SessionToken);
    }

    public static Task<HttpResponseMessage> LinkAsync(TestHost host, Party party, string pgsId, string? requestId = null) =>
        host.BearerClient(party.Token).PostProtobufAsync(
            IdentityModule.LinkRoute, new LinkIdentityRequest { Credential = Pgs(pgsId) }, requestId ?? ProtobufHttp.NewRequestId());

    /// <summary>A guest that linked a new Play Games identity.</summary>
    public static async Task<(Party Holder, string PgsId)> HolderAsync(TestHost host)
    {
        var holder = await GuestAsync(host);
        var pgsId = NewPgsId();
        (await LinkAsync(host, holder, pgsId)).StatusCode.ShouldBe(HttpStatusCode.OK);
        return (holder, pgsId);
    }

    /// <summary>The <c>conflict_ticket</c> of the refused link of <paramref name="caller"/>.</summary>
    public static async Task<string> ConflictTicketAsync(TestHost host, Party caller, string pgsId)
    {
        var refused = await LinkAsync(host, caller, pgsId);
        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        return (await refused.ReadErrorAsync()).Details["conflict_ticket"];
    }

    public static Task<HttpResponseMessage> TakeOverAsync(TestHost host, Party caller, string ticket, string? requestId = null) =>
        host.BearerClient(caller.Token).PostProtobufAsync(
            IdentityModule.TakeOverLinkRoute, new TakeOverLinkRequest { ConflictTicket = ticket }, requestId ?? ProtobufHttp.NewRequestId());

    public static async Task<CommandResponse> TakeOverCommandAsync(TestHost host, Party caller, string ticket, string? requestId = null)
    {
        var response = await TakeOverAsync(host, caller, ticket, requestId);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.ReadProtobufAsync<CommandResponse>();
    }

    public static Task<HttpResponseMessage> SummaryAsync(TestHost host, Party caller, string ticket) =>
        host.BearerClient(caller.Token).PostProtobufAsync(IdentityModule.LinkConflictRoute, new LinkConflictRequest { ConflictTicket = ticket });

    public static async Task<QueryResponse> SummaryQueryAsync(TestHost host, Party caller, string ticket)
    {
        var response = await SummaryAsync(host, caller, ticket);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.ReadProtobufAsync<QueryResponse>();
    }

    public static ProfileState? Profile(TestHost host, string playerId) =>
        host.Services.GetRequiredService<ProfileCache>().ReadFreshAsync(playerId, CancellationToken.None).GetAwaiter().GetResult();

    public static string? Owner(TestHost host, string pgsId) =>
        host.Store.Peek(new DocumentKey(IdentityCollections.Identities, KeyOf(pgsId)))?["playerId"]?.GetValue<string>();

    /// <summary>Removes a player's profile document in a transaction (a purged holder; the collection is transaction-only).</summary>
    public static Task RemoveProfileAsync(TestHost host, string playerId) =>
        host.Services.GetRequiredService<ITransactionalDocumentStore>().RunTransactionAsync(
            async tx =>
            {
                var key = new DocumentKey(IdentityAggregates.ProfileDescriptor.Collection, playerId);
                await tx.RemoveAsync((await tx.GetManyAsync([key]))[0].ShouldNotBeNull());
                return true;
            },
            new TransactionRunOptions(TimeSpan.FromSeconds(10)));

    /// <summary>
    /// Seeds the mapping a first provider login inserts before it creates the account, and nothing else: the orphan a login leaves when
    /// its profile write failed. Returns the player id the mapping names.
    /// </summary>
    public static string SeedOrphanMapping(TestHost host, string pgsId)
    {
        var playerId = PlayerIds.New();
        host.Store.Seed(
            new DocumentKey(IdentityCollections.Identities, KeyOf(pgsId)),
            new System.Text.Json.Nodes.JsonObject
            {
                ["playerId"] = playerId,
                ["linkedAtUtc"] = GameServer.Platform.Aggregates.AggregateDocumentSerializer.FormatTime(host.Clock.UtcNow),
                ["attributes"] = new System.Text.Json.Nodes.JsonObject(),
            });
        return playerId;
    }

    public static int Receipts(TestHost host) => host.Store.All(GameServer.Platform.Commands.ReceiptDocument.Collection).Count;

    public static LinkConflictTicket Open(TestHost host, string ticket, string callerId) =>
        host.Services.GetRequiredService<LinkConflictTickets>().Open(ticket, callerId).ShouldNotBeNull();
}
