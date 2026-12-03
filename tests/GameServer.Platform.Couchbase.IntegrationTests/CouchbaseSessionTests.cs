using System.Net;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Couchbase.IntegrationTests.Infrastructure;
using GameServer.Platform.Persistence;
using GameServer.Platform.Testing;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>019 US5 on a real Couchbase: one session document per player, CAS touch and CAS logout (FR-040..FR-043, SC-004).</summary>
public sealed class CouchbaseSessionTests(CouchbaseGameFixture fixture) : IClassFixture<CouchbaseGameFixture>
{
    private const int Logins = 5;

    private static readonly FakeClock Clock = new();

    private Task<CouchbaseGameHost> StartHostAsync()
    {
        fixture.RequireCouchbase();
        return CouchbaseGameHost.StartAsync(fixture, Clock);
    }

    private static async Task<string> CodeOfAsync(CouchbaseGameHost host, string token)
    {
        var response = await host.BearerClient(token).PostProtobufAsync("/api/v1/player/snapshot", new SnapshotRequest());
        return response.StatusCode == HttpStatusCode.OK ? "OK" : (await response.ReadErrorAsync()).Code;
    }

    private static Task<StoredDocument?> SessionAsync(CouchbaseGameHost host, string playerId) =>
        host.Services.GetRequiredService<IKeyValueStore>().GetAsync(SessionService.KeyOf(playerId), CancellationToken.None);

    [Fact]
    public async Task Five_logins_leave_one_document_and_logout_removes_it()
    {
        await using var host = await StartHostAsync();
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var logins = new List<LoginResponse>();
        for (var i = 0; i < Logins; i++)
        {
            logins.Add(await host.Client().LoginAsync(localId, secret));
        }

        var playerId = logins[^1].PlayerId;
        var session = (await SessionAsync(host, playerId)).ShouldNotBeNull();
        session.Content["tokenHash"]!.GetValue<string>().ShouldBe(SessionTokens.HashOf(logins[^1].SessionToken));
        session.Content["previousTokenHash"]!.GetValue<string>().ShouldBe(SessionTokens.HashOf(logins[^2].SessionToken));
        session.Content["gameId"].ShouldBeNull();

        // Review r1 M3: only the token right before the current one is replaced; older and forged ones are unknown.
        foreach (var older in logins.Take(Logins - 2))
        {
            (await CodeOfAsync(host, older.SessionToken)).ShouldBe("UNAUTHENTICATED");
        }

        (await CodeOfAsync(host, logins[^2].SessionToken)).ShouldBe("SESSION_REPLACED");
        (await CodeOfAsync(host, SessionTokens.New(playerId))).ShouldBe("UNAUTHENTICATED");

        // Lazy touch through the CAS replace, then logout through the CAS remove.
        Clock.Advance(TimeSpan.FromDays(2));
        (await CodeOfAsync(host, logins[^1].SessionToken)).ShouldBe("OK");
        (await SessionAsync(host, playerId)).ShouldNotBeNull().Content["lastTouchAtUtc"]!.GetValue<string>()
            .ShouldNotBe(session.Content["lastTouchAtUtc"]!.GetValue<string>());
        var sessions = host.Services.GetRequiredService<SessionService>();
        (await sessions.RemoveAsync(playerId, SessionTokens.HashOf(logins[0].SessionToken), CancellationToken.None)).ShouldBeFalse();
        (await SessionAsync(host, playerId)).ShouldNotBeNull();

        (await host.BearerClient(logins[^1].SessionToken).PostProtobufAsync("/api/v1/identity/logout", new LogoutRequest()))
            .StatusCode.ShouldBe(HttpStatusCode.OK);

        (await SessionAsync(host, playerId)).ShouldBeNull();
        (await CodeOfAsync(host, logins[^1].SessionToken)).ShouldBe("UNAUTHENTICATED");
    }
}
