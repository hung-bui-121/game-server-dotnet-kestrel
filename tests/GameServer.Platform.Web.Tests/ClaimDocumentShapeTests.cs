using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Shouldly;
using PlayGames = GameServer.Modules.Identity.Protocol.V1.PlayGamesCredential;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 019 FR-023: identity mappings and command claim markers store only the fields a reader uses (no copy of the key, the
/// game or the environment; no marker time), and documents written by <c>v0.7.0</c> with those fields still log in.
/// </summary>
public sealed class ClaimDocumentShapeTests : IAsyncLifetime
{
    private TestHost _host = null!;

    public async ValueTask InitializeAsync() => _host = await SampleTestHost.StartAsync();

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static ProviderCredential Pgs(string id) => new() { PlayGames = new PlayGames { ServerAuthCode = FakeIdentityAdapter.Prefix + id } };

    private static string NewPgsId() => "g" + Guid.NewGuid().ToString("N")[..20];

    private static string[] FieldsOf(JsonObject document) => [.. document.Select(p => p.Key).Order(StringComparer.Ordinal)];

    private JsonObject Identity(string mappingKey) =>
        _host.Store.Peek(new DocumentKey(IdentityCollections.Identities, mappingKey)).ShouldNotBeNull();

    private async Task<LoginResponse> ProviderLoginAsync(ProviderCredential credential)
    {
        var response = await _host.Client().PostProtobufAsync(IdentityModule.ProviderLoginRoute, new ProviderLoginRequest { Credential = credential });
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        return await response.ReadProtobufAsync<LoginResponse>();
    }

    [Fact]
    public async Task A_guest_mapping_holds_the_player_link_time_and_secret_hash()
    {
        var localId = IdentityHttp.NewLocalId();

        var login = await _host.Client().LoginAsync(localId, IdentityHttp.NewSecret());

        var mapping = Identity(GuestCredentials.MappingKey(localId));
        FieldsOf(mapping).ShouldBe(["linkedAtUtc", "playerId", "providerAttributes"]);
        mapping["playerId"]!.GetValue<string>().ShouldBe(login.PlayerId);
    }

    [Fact]
    public async Task A_provider_mapping_and_a_link_marker_hold_no_key_game_environment_or_marker_time()
    {
        var loginId = NewPgsId();
        var login = await ProviderLoginAsync(Pgs(loginId));
        FieldsOf(Identity("pgs:" + loginId)).ShouldBe(["attributes", "linkedAtUtc", "playerId"]);

        var guest = await _host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var linkId = NewPgsId();
        var link = await (await _host.BearerClient(guest.SessionToken)
                .PostProtobufAsync(IdentityModule.LinkRoute, new LinkIdentityRequest { Credential = Pgs(linkId) }, ProtobufHttp.NewRequestId()))
            .ReadProtobufAsync<CommandResponse>();

        link.Code.ShouldBe("OK");
        var marker = Identity("pgs:" + linkId);
        FieldsOf(marker).ShouldBe(["playerId", "receiptId"]);
        marker["playerId"]!.GetValue<string>().ShouldBe(guest.PlayerId);
        marker["receiptId"]!.GetValue<string>().ShouldBe(link.ReceiptId);
        login.PlayerId.ShouldNotBe(guest.PlayerId);
    }

    [Fact]
    public async Task Mappings_written_by_v070_with_key_game_and_environment_still_log_in()
    {
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var guestPlayer = PlayerIds.New();
        _host.Store.Seed(new DocumentKey(IdentityCollections.Identities, GuestCredentials.MappingKey(localId)), Legacy(GuestCredentials.MappingKey(localId), guestPlayer, new JsonObject
        {
            ["providerAttributes"] = new JsonObject
            {
                ["secretHash"] = GuestCredentials.Hash(Encoding.UTF8.GetBytes(IdentityOptions.DevelopmentPepper), secret),
            },
        }));
        var pgsId = NewPgsId();
        var pgsPlayer = PlayerIds.New();
        _host.Store.Seed(new DocumentKey(IdentityCollections.Identities, "pgs:" + pgsId), Legacy("pgs:" + pgsId, pgsPlayer, new JsonObject { ["attributes"] = new JsonObject() }));

        (await _host.Client().LoginAsync(localId, secret)).PlayerId.ShouldBe(guestPlayer);
        (await ProviderLoginAsync(Pgs(pgsId))).PlayerId.ShouldBe(pgsPlayer);

        // Read as stored: nothing rewrites a mapping, so its v0.7.0 fields stay until the account is purged.
        Identity("pgs:" + pgsId).Select(p => p.Key).ShouldContain("gameId");
    }

    private JsonObject Legacy(string mappingKey, string playerId, JsonObject extra)
    {
        var document = new JsonObject
        {
            ["mappingKey"] = mappingKey,
            ["playerId"] = playerId,
            ["gameId"] = "test",
            ["environmentId"] = "test",
            ["linkedAtUtc"] = AggregateDocumentSerializer.FormatTime(_host.Clock.UtcNow),
        };
        foreach (var (name, value) in extra.ToArray())
        {
            extra.Remove(name);
            document[name] = value;
        }

        return document;
    }
}
