using System.Net;
using System.Text;
using GameServer.Modules.Identity;
using GameServer.Platform.Persistence;
using GameServer.Protocol.Core.V1;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using static GameServer.Platform.Web.Tests.LinkTakeOverHttp;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T042 (FR-021, FR-022): the 409 <c>IDENTITY_CONFLICT</c> of <c>identity.link</c> carries <c>provider</c> and a
/// <c>conflict_ticket</c> naming the holder at its current session epoch (0 without a profile) and never the holder's id in clear; a
/// failed holder read answers the 409 without a ticket and a Warning; the success path and <c>PROVIDER_ALREADY_LINKED</c> are unchanged.
/// </summary>
public sealed class LinkConflictHttpTests
{
    [Fact]
    public async Task The_conflict_carries_the_provider_and_a_ticket_bound_to_the_caller_and_the_holders_epoch()
    {
        await using var host = await SampleTestHost.StartAsync();
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);

        var refused = await LinkAsync(host, caller, pgsId);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var bytes = await refused.Content.ReadAsByteArrayAsync();
        Encoding.UTF8.GetString(bytes).ShouldNotContain(holder.PlayerId);
        var error = ErrorEnvelope.Parser.ParseFrom(bytes);
        error.Code.ShouldBe("IDENTITY_CONFLICT");
        error.Details["provider"].ShouldBe(Provider);
        var ticket = Open(host, error.Details["conflict_ticket"], caller.PlayerId);
        ticket.HolderId.ShouldBe(holder.PlayerId);
        ticket.MappingKey.ShouldBe(KeyOf(pgsId));
        ticket.HolderSessionEpoch.ShouldBe(Profile(host, holder.PlayerId)!.SessionEpoch);
        ticket.ExpiresAtUtc.ShouldBe(host.Clock.UtcNow.AddSeconds(300));
        host.Services.GetRequiredService<LinkConflictTickets>().Open(error.Details["conflict_ticket"], holder.PlayerId).ShouldBeNull();
    }

    [Fact]
    public async Task A_holder_without_a_profile_is_named_at_epoch_zero()
    {
        await using var host = await SampleTestHost.StartAsync();
        var (holder, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);
        await RemoveProfileAsync(host, holder.PlayerId);

        var ticket = Open(host, await ConflictTicketAsync(host, caller, pgsId), caller.PlayerId);

        ticket.HolderId.ShouldBe(holder.PlayerId);
        ticket.HolderSessionEpoch.ShouldBe(0);
    }

    [Fact]
    public async Task A_failed_holder_read_answers_the_conflict_without_a_ticket_and_a_warning()
    {
        await using var host = await SampleTestHost.StartAsync(services: s => s.AddSingleton(new IdentityMappings(new UnreadableStore())));
        var (_, pgsId) = await HolderAsync(host);
        var caller = await GuestAsync(host);

        var refused = await LinkAsync(host, caller, pgsId);

        refused.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var error = await refused.ReadErrorAsync();
        error.Code.ShouldBe("IDENTITY_CONFLICT");
        error.Details["provider"].ShouldBe(Provider);
        error.Details.ContainsKey("conflict_ticket").ShouldBeFalse();
        host.LogEntries.ShouldContain(e => e.Level == Microsoft.Extensions.Logging.LogLevel.Warning
            && e.Message.Contains("answered without a conflict ticket", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_success_path_and_provider_already_linked_are_unchanged()
    {
        await using var host = await SampleTestHost.StartAsync();
        var player = await GuestAsync(host);

        var linked = await (await LinkAsync(host, player, NewPgsId())).ReadProtobufAsync<CommandResponse>();
        var second = await (await LinkAsync(host, player, NewPgsId())).ReadProtobufAsync<CommandResponse>();

        linked.Code.ShouldBe("OK");
        linked.Details.ShouldBeEmpty();
        second.Code.ShouldBe("PROVIDER_ALREADY_LINKED");
        second.Details.ShouldBeEmpty();
    }

    private sealed class UnreadableStore : IKeyValueStore
    {
        public Task<StoredDocument?> GetAsync(DocumentKey key, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("store down");

        public Task<bool> InsertAsync(DocumentKey key, System.Text.Json.Nodes.JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("store down");

        public Task<bool> ReplaceAsync(StoredDocument existing, System.Text.Json.Nodes.JsonObject content, TimeSpan? expiry, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("store down");

        public Task RemoveAsync(DocumentKey key, CancellationToken cancellationToken) => throw new InvalidOperationException("store down");

        public Task<bool> RemoveAsync(StoredDocument existing, CancellationToken cancellationToken) => throw new InvalidOperationException("store down");

        public Task<bool> TouchAsync(DocumentKey key, TimeSpan? expiry, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("store down");
    }
}
