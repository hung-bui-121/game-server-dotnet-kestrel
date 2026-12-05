using System.Text.Json.Nodes;
using GameServer.Modules.Identity;
using GameServer.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T030 (FR-012): <see cref="IdentityMappings"/> reads a provider login's mapping, an <c>identity.link</c> claim and a moved
/// claim; a missing mapping reads null.
/// </summary>
public sealed class IdentityMappingsTests
{
    [Fact]
    public async Task Both_stored_shapes_and_a_moved_claim_read_as_one_mapping()
    {
        await using var host = await TestHost.StartAsync();
        Seed(host, "pgs:login", new JsonObject
        {
            ["playerId"] = "p_login",
            ["linkedAtUtc"] = "2026-10-01T08:00:00.000Z",
            ["attributes"] = new JsonObject { ["email"] = "a@example.com", ["verified"] = true },
        });
        Seed(host, "pgs:claim", new JsonObject { ["receiptId"] = "r1", ["playerId"] = "p_claim", ["attributes"] = new JsonObject() });
        Seed(host, "pgs:moved", new JsonObject
        {
            ["receiptId"] = "r2",
            ["playerId"] = "p_new",
            ["linkedAtUtc"] = "2026-10-01T08:00:00.000Z",
            ["reassignedAtUtc"] = "2026-11-02T09:30:00.000Z",
        });
        var mappings = host.Services.GetRequiredService<IdentityMappings>();

        var login = (await mappings.GetAsync("pgs:login", CancellationToken.None)).ShouldNotBeNull();
        var claim = (await mappings.GetAsync("pgs:claim", CancellationToken.None)).ShouldNotBeNull();
        var moved = (await mappings.GetAsync("pgs:moved", CancellationToken.None)).ShouldNotBeNull();

        login.ShouldBe(login with { MappingKey = "pgs:login", PlayerId = "p_login", LinkedAtUtc = DateTimeOffset.Parse("2026-10-01T08:00:00Z") });
        login.Attributes.ShouldBe(new Dictionary<string, string> { ["email"] = "a@example.com" }, "only string attributes are read");
        claim.PlayerId.ShouldBe("p_claim");
        claim.LinkedAtUtc.ShouldBeNull();
        claim.Attributes.ShouldBeEmpty();
        moved.PlayerId.ShouldBe("p_new");
        moved.LinkedAtUtc.ShouldBe(DateTimeOffset.Parse("2026-11-02T09:30:00Z"), "a moved mapping is linked when it moved");
        (await mappings.GetAsync("pgs:nobody", CancellationToken.None)).ShouldBeNull();
    }

    private static void Seed(TestHost host, string mappingKey, JsonObject content) => host.Store.Seed(IdentityMappings.KeyOf(mappingKey), content);
}
