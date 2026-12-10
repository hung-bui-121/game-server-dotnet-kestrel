using System.Net;
using GameServer.Modules.Identity;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>US2 of 002: single session + takeover (ACC-20, IDN-08, IDN-10); one session document per player (019 US5).</summary>
public sealed class SessionTests
{
    private static Task<HttpResponseMessage> SnapshotAsync(TestHost host, string token) =>
        host.BearerClient(token).PostProtobufAsync("/api/v1/player/snapshot", new SnapshotRequest());

    private static void Cache60(Dictionary<string, string?> settings) => settings["Identity:CacheSeconds"] = "60";

    private static async Task ShouldBeRejectedWith(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        response.StatusCode.ShouldBe(status);
        var error = await response.ReadErrorAsync();
        error.Code.ShouldBe(code);
        error.Retryable.ShouldBeFalse();
    }

    [Fact]
    public async Task New_login_replaces_the_previous_session()
    {
        await using var host = await SampleTestHost.StartAsync();
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var first = await host.Client().LoginAsync(localId, secret);
        var second = await host.Client().LoginAsync(localId, secret);

        await ShouldBeRejectedWith(await SnapshotAsync(host, first.SessionToken), HttpStatusCode.Unauthorized, "SESSION_REPLACED");
        (await SnapshotAsync(host, second.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Takeover_on_another_instance_reaches_every_instance_within_the_cache_window()
    {
        var clock = new GameServer.Platform.Testing.FakeClock();
        var store = new GameServer.Platform.LocalStore.InMemoryDocumentStore(clock);
        void Cache60(Dictionary<string, string?> s) => s["Identity:CacheSeconds"] = "60";
        await using var instanceA = await SampleTestHost.StartAsync(settings: Cache60, store: store, clock: clock);
        await using var instanceB = await SampleTestHost.StartAsync(settings: Cache60, store: store, clock: clock);
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();

        var deviceA = await instanceA.Client().LoginAsync(localId, secret);
        (await SnapshotAsync(instanceA, deviceA.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        (await SnapshotAsync(instanceB, deviceA.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK);

        var deviceB = await instanceB.Client().LoginAsync(localId, secret);

        // Instance B learned the new epoch at login; instance A may serve the old session until its cache expires.
        await ShouldBeRejectedWith(await SnapshotAsync(instanceB, deviceA.SessionToken), HttpStatusCode.Unauthorized, "SESSION_REPLACED");
        clock.Advance(TimeSpan.FromSeconds(61));
        await ShouldBeRejectedWith(await SnapshotAsync(instanceA, deviceA.SessionToken), HttpStatusCode.Unauthorized, "SESSION_REPLACED");
        (await SnapshotAsync(instanceA, deviceB.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    /// <summary>
    /// Round 2 I4: a token this deployment issued and the player's session no longer holds can never become valid again (every login
    /// mints a new one), so its answer is remembered for <c>Identity:CacheSeconds</c> instead of costing a store read per request.
    /// </summary>
    [Fact]
    public async Task A_replaced_token_is_answered_from_memory_after_its_first_store_read()
    {
        CountingStore counts = null!;
        await using var host = await SampleTestHost.StartAsync(settings: Cache60, services: s => counts = CountingStore.Install(s));
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var first = await host.Client().LoginAsync(localId, secret);
        await host.Client().LoginAsync(localId, secret);
        counts.Reset();

        await ShouldBeRejectedWith(await SnapshotAsync(host, first.SessionToken), HttpStatusCode.Unauthorized, "SESSION_REPLACED");
        var firstRequest = counts.Reads;
        for (var i = 0; i < 5; i++)
        {
            await ShouldBeRejectedWith(await SnapshotAsync(host, first.SessionToken), HttpStatusCode.Unauthorized, "SESSION_REPLACED");
        }

        firstRequest.ShouldBe(1, "the session document");
        counts.Reads.ShouldBe(1, "five more requests with the replaced token read nothing");
        host.Clock.Advance(TimeSpan.FromSeconds(61));
        counts.Reset();
        var later = await host.Services.GetRequiredService<SessionService>().ValidateAsync(first.SessionToken, CancellationToken.None);
        later.Status.ShouldBe(SessionStatus.Replaced);
        counts.Reads.ShouldBe(1, "after Identity:CacheSeconds the store is asked again");
    }

    [Fact]
    public async Task An_ended_session_token_is_answered_from_memory_after_its_first_store_read()
    {
        CountingStore counts = null!;
        await using var host = await SampleTestHost.StartAsync(settings: Cache60, services: s => counts = CountingStore.Install(s));
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        (await host.Services.GetRequiredService<SessionService>().RemoveAsync(login.PlayerId, SessionTokens.HashOf(login.SessionToken), CancellationToken.None))
            .ShouldBeTrue();
        counts.Reset();

        for (var i = 0; i < 5; i++)
        {
            await ShouldBeRejectedWith(await SnapshotAsync(host, login.SessionToken), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        }

        counts.Reads.ShouldBe(1);
    }

    /// <summary>
    /// A secret of 43 base64url characters whose last one carries bits a 32-byte value cannot have is not a decodable secret: the token
    /// is forged, not a server error (it answered 500 <c>INTERNAL</c> for a player with a session).
    /// </summary>
    [Fact]
    public async Task A_forged_token_with_an_undecodable_secret_is_unauthenticated()
    {
        await using var host = await SampleTestHost.StartAsync();
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var undecodable = login.PlayerId + "." + new string('B', SessionTokens.SecretLength);

        await ShouldBeRejectedWith(await SnapshotAsync(host, undecodable), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        SessionTokens.IsIssuedWith(undecodable, [new byte[32]]).ShouldBeFalse();
    }

    /// <summary>Decision D4: a token whose MAC does not verify keeps one store read per request and is never a cache key.</summary>
    [Fact]
    public async Task A_forged_token_is_never_remembered()
    {
        CountingStore counts = null!;
        await using var host = await SampleTestHost.StartAsync(settings: Cache60, services: s => counts = CountingStore.Install(s));
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var forged = login.PlayerId + "." + new string('A', SessionTokens.SecretLength);
        var stranger = PlayerIds.New() + "." + new string('B', SessionTokens.SecretLength);
        counts.Reset();

        for (var i = 0; i < 3; i++)
        {
            await ShouldBeRejectedWith(await SnapshotAsync(host, forged), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
            await ShouldBeRejectedWith(await SnapshotAsync(host, stranger), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
        }

        counts.Reads.ShouldBe(6, "one session read per request: a forged token with or without a session behind its player id");
        (await SnapshotAsync(host, login.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_transient_store_failure_is_not_remembered()
    {
        await using var host = await SampleTestHost.StartAsync(settings: Cache60);
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var first = await host.Client().LoginAsync(localId, secret);
        var second = await host.Client().LoginAsync(localId, secret);

        host.Store.Faults.TransientReads = true;
        var current = await SnapshotAsync(host, second.SessionToken);
        var replaced = await SnapshotAsync(host, first.SessionToken);
        host.Store.Faults.TransientReads = false;

        current.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        replaced.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await SnapshotAsync(host, second.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK, "the failed read left nothing behind");
        await ShouldBeRejectedWith(await SnapshotAsync(host, first.SessionToken), HttpStatusCode.Unauthorized, "SESSION_REPLACED");
    }

    [Fact]
    public async Task A_remembered_replaced_token_does_not_hide_the_players_current_session()
    {
        await using var host = await SampleTestHost.StartAsync(settings: Cache60);
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        var first = await host.Client().LoginAsync(localId, secret);
        var second = await host.Client().LoginAsync(localId, secret);

        await ShouldBeRejectedWith(await SnapshotAsync(host, first.SessionToken), HttpStatusCode.Unauthorized, "SESSION_REPLACED");
        (await SnapshotAsync(host, second.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        var third = await host.Client().LoginAsync(localId, secret);

        (await SnapshotAsync(host, third.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK, "a login after the remembered answer is not affected");
        await ShouldBeRejectedWith(await SnapshotAsync(host, first.SessionToken), HttpStatusCode.Unauthorized, "SESSION_REPLACED");
    }

    [Fact]
    public async Task Idle_session_expires_after_thirty_days()
    {
        await using var host = await SampleTestHost.StartAsync();
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());

        host.Clock.Advance(TimeSpan.FromDays(29));
        (await SnapshotAsync(host, login.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        host.Clock.Advance(TimeSpan.FromDays(31));

        await ShouldBeRejectedWith(await SnapshotAsync(host, login.SessionToken), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Active_session_still_ends_after_ninety_days()
    {
        await using var host = await SampleTestHost.StartAsync();
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());

        for (var day = 0; day < 4; day++)
        {
            host.Clock.Advance(TimeSpan.FromDays(20));
            (await SnapshotAsync(host, login.SessionToken)).StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        host.Clock.Advance(TimeSpan.FromDays(11));
        await ShouldBeRejectedWith(await SnapshotAsync(host, login.SessionToken), HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }

    [Fact]
    public async Task Use_after_a_day_touches_the_session_lazily()
    {
        await using var host = await SampleTestHost.StartAsync();
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var key = SessionService.KeyOf(login.PlayerId);
        var created = host.Store.Peek(key)!["lastTouchAtUtc"]!.GetValue<string>();

        host.Clock.Advance(TimeSpan.FromHours(2));
        await SnapshotAsync(host, login.SessionToken);
        host.Store.Peek(key)!["lastTouchAtUtc"]!.GetValue<string>().ShouldBe(created);

        host.Clock.Advance(TimeSpan.FromHours(23));
        await SnapshotAsync(host, login.SessionToken);
        host.Store.Peek(key)!["lastTouchAtUtc"]!.GetValue<string>().ShouldNotBe(created);
    }

    [Fact]
    public async Task Token_is_only_accepted_from_the_authorization_header()
    {
        await using var host = await SampleTestHost.StartAsync();
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var client = host.Client();
        client.DefaultRequestHeaders.Add("X-Session-Token", login.SessionToken);

        var response = await client.PostProtobufAsync($"/api/v1/player/snapshot?token={login.SessionToken}", new SnapshotRequest());

        await ShouldBeRejectedWith(response, HttpStatusCode.Unauthorized, "UNAUTHENTICATED");
    }
}
