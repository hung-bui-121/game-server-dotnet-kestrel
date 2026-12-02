using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>019 US5 (FG-053): one session document per player, keyed by player id (FR-040..FR-045).</summary>
public sealed class SessionDocumentTests
{
    private const int Logins = 5;

    private static Task<HttpResponseMessage> SnapshotAsync(TestHost host, string token) =>
        host.BearerClient(token).PostProtobufAsync("/api/v1/player/snapshot", new SnapshotRequest());

    private static async Task<string> CodeOfAsync(TestHost host, string token)
    {
        var response = await SnapshotAsync(host, token);
        if (response.StatusCode == HttpStatusCode.OK)
        {
            return "OK";
        }

        response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        return (await response.ReadErrorAsync()).Code;
    }

    private static IReadOnlyList<(DocumentKey Key, JsonObject Content)> SessionsOf(TestHost host, string playerId) =>
        host.Store.All(SessionService.Collection).Where(d => d.Content["playerId"]?.GetValue<string>() == playerId).ToArray();

    /// <summary>A token as <c>v0.7.0</c> issued it: 256 random bits in unpadded base64url, no player id.</summary>
    private static string OldFormatToken() => System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));

    [Fact]
    public async Task Five_logins_leave_one_document_and_only_the_last_token_works()
    {
        await using var host = await SampleTestHost.StartAsync();
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var tokens = new List<string>();
        string playerId = "";
        for (var i = 0; i < Logins; i++)
        {
            var login = await host.Client().LoginAsync(localId, secret);
            tokens.Add(login.SessionToken);
            playerId = login.PlayerId;
        }

        var session = SessionsOf(host, playerId).ShouldHaveSingleItem();
        session.Key.ShouldBe(SessionService.KeyOf(playerId));
        session.Content.Select(p => p.Key).Order(StringComparer.Ordinal).ToArray()
            .ShouldBe(new[] { "createdAtUtc", "epoch", "lastTouchAtUtc", "playerId", "tokenHash" });
        session.Content["tokenHash"]!.GetValue<string>().ShouldBe(SessionTokens.HashOf(tokens[^1]));

        foreach (var replaced in tokens.Take(Logins - 1))
        {
            (await CodeOfAsync(host, replaced)).ShouldBe("SESSION_REPLACED");
        }

        (await CodeOfAsync(host, tokens[^1])).ShouldBe("OK");
    }

    [Fact]
    public async Task Token_carries_the_player_id_and_256_random_bits()
    {
        await using var host = await SampleTestHost.StartAsync();
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());

        login.SessionToken.Length.ShouldBe(SessionTokens.Length);
        login.SessionToken.ShouldMatch($"^{login.PlayerId}\\.[A-Za-z0-9_-]{{43}}$");
        SessionTokens.TryGetPlayerId(login.SessionToken, out var playerId).ShouldBeTrue();
        playerId.ShouldBe(login.PlayerId);
    }

    [Fact]
    public async Task Logout_removes_the_document_and_a_replaced_token_removes_nothing()
    {
        await using var host = await SampleTestHost.StartAsync();
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var first = await host.Client().LoginAsync(localId, secret);
        var second = await host.Client().LoginAsync(localId, secret);

        // Through the API the replaced token never reaches the logout handler; the service refuses it too (CAS on the hash).
        var logoutWithFirst = await host.BearerClient(first.SessionToken).PostProtobufAsync("/api/v1/identity/logout", new LogoutRequest());
        (await logoutWithFirst.ReadErrorAsync()).Code.ShouldBe("SESSION_REPLACED");
        var sessions = host.Services.GetRequiredService<SessionService>();
        (await sessions.RemoveAsync(first.PlayerId, SessionTokens.HashOf(first.SessionToken), CancellationToken.None)).ShouldBeFalse();
        SessionsOf(host, first.PlayerId).ShouldHaveSingleItem();
        (await CodeOfAsync(host, second.SessionToken)).ShouldBe("OK");

        (await host.BearerClient(second.SessionToken).PostProtobufAsync("/api/v1/identity/logout", new LogoutRequest())).StatusCode.ShouldBe(HttpStatusCode.OK);

        SessionsOf(host, first.PlayerId).ShouldBeEmpty();
        (await CodeOfAsync(host, second.SessionToken)).ShouldBe("UNAUTHENTICATED");
    }

    [Fact]
    public async Task A_v070_token_and_its_document_answer_unauthenticated()
    {
        await using var host = await SampleTestHost.StartAsync();
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());

        // The v0.7.0 document of an old token is still stored (it expires on its own TTL, FR-044) and still unusable.
        var oldToken = OldFormatToken();
        var oldKey = new DocumentKey(SessionService.Collection, SessionTokens.HashOf(oldToken));
        var oldDocument = new JsonObject
        {
            ["playerId"] = login.PlayerId,
            ["epoch"] = 1,
            ["gameId"] = "g_test",
            ["environmentId"] = "e_test",
            ["createdAtUtc"] = "2026-01-01T00:00:00.000Z",
            ["lastTouchAtUtc"] = "2026-01-01T00:00:00.000Z",
        };
        (await host.Services.GetRequiredService<IKeyValueStore>().InsertAsync(oldKey, oldDocument, TimeSpan.FromDays(30), CancellationToken.None)).ShouldBeTrue();

        (await CodeOfAsync(host, oldToken)).ShouldBe("UNAUTHENTICATED");
        (await CodeOfAsync(host, login.SessionToken)).ShouldBe("OK");
    }

    [Fact]
    public async Task Malformed_tokens_answer_unauthenticated()
    {
        await using var host = await SampleTestHost.StartAsync();
        const string id = "p_0123456789abcdefghjkmnpqrs";
        var secret = new string('A', SessionTokens.SecretLength);
        string[] malformed =
        [
            id,
            id + ".short",
            id + "." + secret + "A",
            id.ToUpperInvariant() + "." + secret, // upper case is not a player id
            "x_" + id[2..] + "." + secret,
            "p_0123456789abcdefghjkmnpqri." + secret, // 'i' is not Crockford base32
            id + "." + secret[1..] + "=", // padding is not base64url
            id + "-" + secret,
        ];

        SessionTokens.TryGetPlayerId(id + "." + secret, out _).ShouldBeTrue();
        foreach (var token in malformed)
        {
            SessionTokens.TryGetPlayerId(token, out _).ShouldBeFalse(token);
            (await CodeOfAsync(host, token)).ShouldBe("UNAUTHENTICATED", token);
        }
    }

    [Fact]
    public async Task A_forged_secret_for_a_known_player_is_replaced_and_for_an_unknown_player_unauthenticated()
    {
        await using var host = await SampleTestHost.StartAsync();
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());

        // Accepted in research R4: player ids are not secret; the answer discloses that the player has a session, nothing more.
        (await CodeOfAsync(host, SessionTokens.New(login.PlayerId))).ShouldBe("SESSION_REPLACED");
        (await CodeOfAsync(host, SessionTokens.New(PlayerIds.New()))).ShouldBe("UNAUTHENTICATED");
        (await CodeOfAsync(host, login.SessionToken)).ShouldBe("OK");
    }

    [Fact]
    public async Task Concurrent_logins_leave_exactly_one_usable_token()
    {
        await using var host = await SampleTestHost.StartAsync();
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var playerId = (await host.Client().LoginAsync(localId, secret)).PlayerId;

        var logins = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => host.Client().LoginAsync(localId, secret)));

        SessionsOf(host, playerId).ShouldHaveSingleItem();
        var codes = new List<string>();
        foreach (var login in logins)
        {
            codes.Add(await CodeOfAsync(host, login.SessionToken));
        }

        codes.Count(c => c == "OK").ShouldBe(1);
        codes.Count(c => c == "SESSION_REPLACED").ShouldBe(logins.Length - 1);
    }

    [Fact]
    public async Task A_late_session_write_of_an_older_login_does_not_replace_the_newer_session()
    {
        await using var host = await SampleTestHost.StartAsync();
        var sessions = host.Services.GetRequiredService<SessionService>();
        var playerId = PlayerIds.New();

        // Two logins raised the epoch to 7 then 8; their session writes arrive in the opposite order.
        var (newer, _) = await sessions.CreateAsync(playerId, 8, CancellationToken.None);
        var (older, _) = await sessions.CreateAsync(playerId, 7, CancellationToken.None);

        (await sessions.ValidateAsync(newer, CancellationToken.None)).Status.ShouldBe(SessionStatus.Valid);
        (await sessions.ValidateAsync(older, CancellationToken.None)).Status.ShouldBe(SessionStatus.Replaced);
        host.Store.Peek(SessionService.KeyOf(playerId))!["epoch"]!.GetValue<long>().ShouldBe(8);
    }

    [Fact]
    public async Task Touch_of_a_replaced_session_leaves_the_newer_document_alone()
    {
        await using var host = await SampleTestHost.StartAsync();
        var sessions = host.Services.GetRequiredService<SessionService>();
        var playerId = PlayerIds.New();
        var (first, _) = await sessions.CreateAsync(playerId, 1, CancellationToken.None);
        var stale = (await sessions.ValidateAsync(first, CancellationToken.None)).Session.ShouldNotBeNull();
        var (second, _) = await sessions.CreateAsync(playerId, 2, CancellationToken.None);

        host.Clock.Advance(TimeSpan.FromDays(2));
        await sessions.TouchIfDueAsync(stale, CancellationToken.None);

        host.Store.Peek(SessionService.KeyOf(playerId))!["tokenHash"]!.GetValue<string>().ShouldBe(SessionTokens.HashOf(second));
        (await sessions.ValidateAsync(first, CancellationToken.None)).Status.ShouldBe(SessionStatus.Replaced);
    }
}
