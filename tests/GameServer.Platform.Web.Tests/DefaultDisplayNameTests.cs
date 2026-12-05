using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using GameServer.Modules.Identity;
using GameServer.Modules.Identity.Protocol.V1;
using GameServer.Platform.Persistence;
using GameServer.TestKit;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T033 (FR-070..FR-073, US6, FG-054): a registered <see cref="IDefaultDisplayName"/> names accounts without a name at their
/// next login (the first included); a named account keeps its name; a rejected default leaves the name empty, the login succeeds, the
/// Error line is written once per process and every rejection is counted.
/// </summary>
public sealed class DefaultDisplayNameTests
{
    private const string Rejected = "identity_default_display_name_rejected_total";

    [Fact]
    public async Task A_new_account_has_the_default_name_from_its_first_login()
    {
        await using var host = await StartAsync(new NumberedName());

        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());

        StoredName(host, login.PlayerId).ShouldBe("PLAYER_" + login.PlayerId[^6..]);
    }

    [Fact]
    public async Task An_empty_name_is_filled_at_the_next_login_and_a_set_name_is_kept()
    {
        var store = new GameServer.Platform.LocalStore.InMemoryDocumentStore(new GameServer.Platform.Testing.FakeClock());
        var localId = IdentityHttp.NewLocalId();
        var secret = IdentityHttp.NewSecret();
        string playerId;
        await using (var before = await TestHost.StartAsync(store: store))
        {
            playerId = (await before.Client().LoginAsync(localId, secret)).PlayerId;
            StoredName(before, playerId).ShouldBeEmpty("no registration: logins are unchanged");
        }

        await using var host = await StartAsync(new NumberedName(), store);
        await host.Client().LoginAsync(localId, secret);
        StoredName(host, playerId).ShouldBe("PLAYER_" + playerId[^6..]);

        var named = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var player = new GamePlayer(host.BearerClient(named.SessionToken), named.PlayerId);
        (await player.CommandAsync(IdentityModule.DisplayNameRoute, new SetDisplayNameRequest { DisplayName = "Chosen" })).Code.ShouldBe("OK");
        await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());

        StoredName(host, named.PlayerId).ShouldBe("Chosen");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("invalid")]
    [InlineData("refused")]
    [InlineData("throws")]
    public async Task A_rejected_default_leaves_the_name_empty_logs_once_and_counts_every_login(string kind)
    {
        var counted = new ConcurrentQueue<long>();
        using var listener = Listen(counted);
        await using var host = await StartAsync(new BadName(kind), policy: kind == "refused" ? new RefuseAll() : null);

        var first = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        var second = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());

        StoredName(host, first.PlayerId).ShouldBeEmpty();
        StoredName(host, second.PlayerId).ShouldBeEmpty();
        counted.Sum().ShouldBe(2);
        var line = host.Logs.Where(l => l.Contains("Default display name provider", StringComparison.Ordinal)).ShouldHaveSingleItem();
        line.ShouldContain(typeof(BadName).FullName!);
        line.ShouldNotContain(BadName.Secret);
    }

    private static Task<TestHost> StartAsync(IDefaultDisplayName name, GameServer.Platform.LocalStore.InMemoryDocumentStore? store = null, IDisplayNamePolicy? policy = null) =>
        TestHost.StartAsync(
            store: store,
            services: s =>
            {
                s.AddSingleton(name);
                if (policy is not null)
                {
                    s.AddSingleton(policy);
                }
            });

    private static string StoredName(TestHost host, string playerId) =>
        host.Store.Peek(new DocumentKey(IdentityAggregates.ProfileDescriptor.Collection, playerId))!["state"]!["displayName"]?.GetValue<string>() ?? string.Empty;

    private static MeterListener Listen(ConcurrentQueue<long> sink)
    {
        var listener = new MeterListener
        {
            InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == IdentityMetrics.MeterName && instrument.Name == Rejected)
                {
                    l.EnableMeasurementEvents(instrument);
                }
            },
        };
        listener.SetMeasurementEventCallback<long>((_, value, _, _) => sink.Enqueue(value));
        listener.Start();
        return listener;
    }

    private sealed class NumberedName : IDefaultDisplayName
    {
        public string For(string playerId) => "PLAYER_" + playerId[^6..];
    }

    private sealed class BadName(string kind) : IDefaultDisplayName
    {
        public const string Secret = "Bad  Name";

        public string For(string playerId) => kind switch
        {
            "null" => null!,
            "invalid" => Secret,
            "refused" => "Fine",
            _ => throw new InvalidOperationException(Secret),
        };
    }

    private sealed class RefuseAll : IDisplayNamePolicy
    {
        public bool IsAllowed(string displayName) => false;
    }
}
