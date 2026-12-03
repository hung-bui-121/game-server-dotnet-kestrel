using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Persistence;
using GameServer.Platform.Testing;
using GameServer.Platform.Web.Security;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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

    /// <summary>
    /// A well-formed token of <paramref name="playerId"/> with a random secret: a forgery, or a token a review r1 build issued
    /// (never shipped) — its MAC does not verify.
    /// </summary>
    private static string ForgedToken(string playerId) =>
        playerId + "." + System.Buffers.Text.Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(SessionTokens.SecretBytes));

    private static DataProtectionSettings MasterKeys(string current, string currentId = "k1", Dictionary<string, string>? previous = null) =>
        new() { MasterKey = current, MasterKeyId = currentId, PreviousMasterKeys = previous ?? [] };

    private static SessionService Sessions(InMemoryDocumentStore store, FakeClock clock, DataProtectionSettings keys) =>
        new(store, clock, Options.Create(new IdentityOptions()), keys, new GameServerOptions { DeploymentEnvironment = "Production" });

    /// <summary>Review r2 M1: every older login's token answers SESSION_REPLACED, not only the one right before the current one.</summary>
    [Fact]
    public async Task Five_logins_leave_one_document_and_every_older_token_answers_session_replaced()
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

        foreach (var older in tokens.Take(Logins - 1))
        {
            (await CodeOfAsync(host, older)).ShouldBe("SESSION_REPLACED");
        }

        (await CodeOfAsync(host, tokens[^1])).ShouldBe("OK");
    }

    [Fact]
    public async Task Token_carries_the_player_id_and_a_32_byte_secret()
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

    /// <summary>
    /// Review r1 M3, r2 M1: a forged <c>{playerId}.{random}</c> (its MAC does not verify) answers like a token of a player without a
    /// session, so the answer does not disclose whether the player has one (a presence oracle); also after a second login, and for
    /// a genuine secret moved onto another player's id (the MAC covers the player id).
    /// </summary>
    [Fact]
    public async Task A_forged_secret_answers_unauthenticated_whether_or_not_the_player_has_a_session()
    {
        await using var host = await SampleTestHost.StartAsync();
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var first = await host.Client().LoginAsync(localId, secret);
        var other = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());

        (await CodeOfAsync(host, ForgedToken(first.PlayerId))).ShouldBe("UNAUTHENTICATED");
        (await CodeOfAsync(host, ForgedToken(PlayerIds.New()))).ShouldBe("UNAUTHENTICATED");

        var second = await host.Client().LoginAsync(localId, secret);
        (await CodeOfAsync(host, ForgedToken(first.PlayerId))).ShouldBe("UNAUTHENTICATED");
        (await CodeOfAsync(host, other.PlayerId + first.SessionToken[PlayerIds.Length..])).ShouldBe("UNAUTHENTICATED");
        (await CodeOfAsync(host, first.SessionToken)).ShouldBe("SESSION_REPLACED");
        (await CodeOfAsync(host, second.SessionToken)).ShouldBe("OK");
        (await CodeOfAsync(host, other.SessionToken)).ShouldBe("OK");
    }

    /// <summary>
    /// Review r2 M1: a device idle while the player logged in on other devices several times still answers SESSION_REPLACED (with
    /// only the previous token remembered it answered UNAUTHENTICATED, and the client's re-login silently took the session over).
    /// </summary>
    [Fact]
    public async Task An_idle_device_token_after_several_newer_logins_answers_session_replaced()
    {
        await using var host = await SampleTestHost.StartAsync();
        var sessions = host.Services.GetRequiredService<SessionService>();
        var playerId = PlayerIds.New();
        var (idle, _) = await sessions.CreateAsync(playerId, 1, CancellationToken.None);
        var (second, _) = await sessions.CreateAsync(playerId, 2, CancellationToken.None);
        var (third, _) = await sessions.CreateAsync(playerId, 3, CancellationToken.None);

        (await sessions.ValidateAsync(idle, CancellationToken.None)).Status.ShouldBe(SessionStatus.Replaced);
        (await sessions.ValidateAsync(second, CancellationToken.None)).Status.ShouldBe(SessionStatus.Replaced);
        (await sessions.ValidateAsync(third, CancellationToken.None)).Status.ShouldBe(SessionStatus.Valid);

        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var device = await host.Client().LoginAsync(localId, secret);
        for (var i = 0; i < 3; i++)
        {
            await host.Client().LoginAsync(localId, secret);
        }

        (await CodeOfAsync(host, device.SessionToken)).ShouldBe("SESSION_REPLACED");
    }

    /// <summary>
    /// Review r2 M1: after a master-key rotation (new key current, old key in <c>PreviousMasterKeys</c>) a token signed with the old
    /// key is still told replaced; once the old key is dropped it is unknown. New tokens are signed with the new key.
    /// </summary>
    [Fact]
    public async Task A_master_key_rotation_keeps_old_tokens_classifiable_while_the_old_key_is_kept()
    {
        var oldKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var newKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var clock = new FakeClock();
        var store = new InMemoryDocumentStore(clock);
        var before = Sessions(store, clock, MasterKeys(oldKey));
        var rotated = Sessions(store, clock, MasterKeys(newKey, "k2", new() { ["k1"] = oldKey }));
        var oldKeyDropped = Sessions(store, clock, MasterKeys(newKey, "k2"));
        var playerId = PlayerIds.New();

        var (signedWithOld, _) = await before.CreateAsync(playerId, 1, CancellationToken.None);
        var (signedWithNew, _) = await rotated.CreateAsync(playerId, 2, CancellationToken.None);
        var (current, _) = await rotated.CreateAsync(playerId, 3, CancellationToken.None);

        (await rotated.ValidateAsync(signedWithOld, CancellationToken.None)).Status.ShouldBe(SessionStatus.Replaced);
        (await rotated.ValidateAsync(signedWithNew, CancellationToken.None)).Status.ShouldBe(SessionStatus.Replaced);
        (await rotated.ValidateAsync(current, CancellationToken.None)).Status.ShouldBe(SessionStatus.Valid);
        (await oldKeyDropped.ValidateAsync(signedWithOld, CancellationToken.None)).Status.ShouldBe(SessionStatus.Unknown);
        (await oldKeyDropped.ValidateAsync(signedWithNew, CancellationToken.None)).Status.ShouldBe(SessionStatus.Replaced);
        (await before.ValidateAsync(signedWithNew, CancellationToken.None)).Status.ShouldBe(SessionStatus.Unknown);
    }

    /// <summary>Outside Development/Test without a master key no token is issued (startup refuses that configuration first).</summary>
    [Fact]
    public async Task No_token_is_issued_without_a_master_key_outside_development()
    {
        var clock = new FakeClock();
        var sessions = Sessions(new InMemoryDocumentStore(clock), clock, new DataProtectionSettings());

        (await Should.ThrowAsync<InvalidOperationException>(() => sessions.CreateAsync(PlayerIds.New(), 1, CancellationToken.None)))
            .Message.ShouldContain("DataProtection:MasterKey");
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

        // Every loser answers SESSION_REPLACED, a token born replaced (a lower epoch that lost the write) too (review r2 M1).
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

        // The older login's token was never stored, yet this deployment issued it: replaced (review r2 M1).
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
