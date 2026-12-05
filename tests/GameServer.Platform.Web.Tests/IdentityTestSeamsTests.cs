using System.Net;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.TestKit;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T034 (FR-084) and T032 (FR-051): the kit pauses a login after its mapping read and after its profile write until disposed;
/// a provider identity moved during the first pause answers <c>CONCURRENT_UPDATE</c> with <c>reason=identity_moved</c>.
/// </summary>
public sealed class IdentityTestSeamsTests
{
    [Fact]
    public async Task Both_pauses_run_in_order_until_disposed()
    {
        await using var host = await TestHost.StartAsync();
        var steps = new List<string>();
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        string playerId;
        using (IdentityTestSeams.PauseAfterMappingRead(host.Services, p => Step(steps, "mapping " + p)))
        using (IdentityTestSeams.PauseAfterProfileWritten(host.Services, p => Step(steps, "profile " + p)))
        {
            playerId = (await host.Client().LoginAsync(localId, secret)).PlayerId;
            Should.Throw<InvalidOperationException>(() => IdentityTestSeams.PauseAfterMappingRead(host.Services, _ => Task.CompletedTask))
                .Message.ShouldContain("already set");
        }

        await host.Client().LoginAsync(localId, secret);

        steps.ShouldBe(["mapping " + playerId, "profile " + playerId], "disposed pauses no longer run");
    }

    [Fact]
    public async Task A_provider_identity_moved_after_the_mapping_read_answers_concurrent_update_identity_moved()
    {
        await using var host = await TestHost.StartAsync();
        var pgs = FakeIdentityAdapter.Prefix + "seam" + Guid.NewGuid().ToString("N")[..12];
        var first = await LoginAsync(host, pgs);
        first.StatusCode.ShouldBe(HttpStatusCode.OK);
        var playerId = (await first.ReadProtobufAsync<LoginResponse>()).PlayerId;
        var (mapping, stored) = host.Store.All(IdentityCollections.Identities).Single(d => d.Content["playerId"]?.GetValue<string>() == playerId);

        HttpResponseMessage moved;
        using (IdentityTestSeams.PauseAfterMappingRead(host.Services, _ =>
        {
            var taken = stored.DeepClone().AsObject();
            taken["playerId"] = "p_taker";
            host.Store.Seed(mapping, taken);
            return Task.CompletedTask;
        }))
        {
            moved = await LoginAsync(host, pgs);
        }

        var error = await moved.ReadErrorAsync();
        error.Code.ShouldBe("CONCURRENT_UPDATE");
        error.Details["reason"].ShouldBe(LoginCompletion.IdentityMovedReason);
    }

    private static Task Step(List<string> steps, string step)
    {
        steps.Add(step);
        return Task.CompletedTask;
    }

    private static Task<HttpResponseMessage> LoginAsync(TestHost host, string pgs) =>
        host.Client().PostProtobufAsync(
            IdentityModule.ProviderLoginRoute,
            new ProviderLoginRequest { Credential = new ProviderCredential { PlayGames = new GameServer.Modules.Identity.Protocol.V1.PlayGamesCredential { ServerAuthCode = pgs } } });
}
