using System.Text.Json.Nodes;
using GameServer.Accounts;
using GameServer.Actors;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using Shouldly;

namespace GameServer.Platform.Tests.Commands;

/// <summary>
/// Slice 023 T050 (FR-050): <c>TryClaimWithOwnerAsync</c> reserves a fresh marker, and for an existing one reads the <c>playerId</c>
/// the marker was written with: this actor's player, another player (a purged account's anonymized marker included), or unknown (no
/// player recorded). The account-creation view forwards it under its own claim limit; a hand-written context gets the default.
/// </summary>
public sealed class ClaimOwnerTests : IDisposable
{
    private const string PlayerId = "p_owner";
    private const string OtherPlayerId = "p_other";

    private readonly RunnerHarness _h = new(null, SeedModules.Module(new SeedScript()));

    [Fact]
    public async Task A_fresh_marker_is_claimed_and_stored_with_the_actors_player()
    {
        await InAttemptAsync(async context =>
        {
            (await context.TryClaimWithOwnerAsync(SeedModules.ClaimCollection, "fresh")).ShouldBe(ClaimOwner.Claimed);
            (await context.TryClaimWithOwnerAsync(SeedModules.ClaimCollection, "fresh")).ShouldBe(ClaimOwner.ThisPlayer, "held by this command");
            context.Claims[new DocumentKey(SeedModules.ClaimCollection, "fresh")]["playerId"]!.GetValue<string>().ShouldBe(PlayerId);
        });
    }

    [Fact]
    public async Task An_existing_marker_reports_its_owner()
    {
        await SeedMarkerAsync("mine", PlayerId);
        await SeedMarkerAsync("theirs", OtherPlayerId);
        await SeedMarkerAsync("anonymized", "anon_0123456789abcdef");
        await SeedMarkerAsync("legacy", playerId: null);

        await InAttemptAsync(async context =>
        {
            (await context.TryClaimWithOwnerAsync(SeedModules.ClaimCollection, "mine")).ShouldBe(ClaimOwner.ThisPlayer);
            (await context.TryClaimWithOwnerAsync(SeedModules.ClaimCollection, "theirs")).ShouldBe(ClaimOwner.OtherPlayer);
            (await context.TryClaimWithOwnerAsync(SeedModules.ClaimCollection, "anonymized")).ShouldBe(ClaimOwner.OtherPlayer);
            (await context.TryClaimWithOwnerAsync(SeedModules.ClaimCollection, "legacy")).ShouldBe(ClaimOwner.Unknown);
            (await context.TryClaimAsync(SeedModules.ClaimCollection, "mine")).ShouldBeFalse("TryClaimAsync keeps its answer");
            context.Claims.ShouldBeEmpty();
        });
    }

    [Fact]
    public async Task The_account_creation_view_forwards_the_owner_under_its_own_limit()
    {
        await SeedMarkerAsync("theirs", OtherPlayerId);

        await InAttemptAsync(async context =>
        {
            var view = new InitializerContext(
                context, SeedModules.FirstOf([SeedAggregates.A], maxClaimMarkers: 1), new Dictionary<string, string>(StringComparer.Ordinal));

            (await view.TryClaimWithOwnerAsync(SeedModules.ClaimCollection, "theirs")).ShouldBe(ClaimOwner.OtherPlayer);
            (await view.TryClaimWithOwnerAsync(SeedModules.ClaimCollection, "one")).ShouldBe(ClaimOwner.Claimed);
            (await Should.ThrowAsync<InvalidOperationException>(async () => await view.TryClaimWithOwnerAsync(SeedModules.ClaimCollection, "two")))
                .Message.ShouldBe("Command 'identity.create_account (initializer seed.first)' exceeded MaxClaimMarkers = 1 (DAT-04).");
        });
    }

    [Fact]
    public async Task A_hand_written_context_gets_the_default_owner_answer()
    {
        ICommandContext context = new HandWrittenContext(existing: "taken");

        (await context.TryClaimWithOwnerAsync("claims", "taken")).ShouldBe(ClaimOwner.Unknown);
        (await context.TryClaimWithOwnerAsync("claims", "free")).ShouldBe(ClaimOwner.Claimed);
    }

    public void Dispose() => _h.Dispose();

    private Task SeedMarkerAsync(string claimKey, string? playerId) =>
        _h.Store.RunTransactionAsync(
            async tx =>
            {
                var marker = new JsonObject { ["receiptId"] = "earlier" };
                if (playerId is not null)
                {
                    marker["playerId"] = playerId;
                }

                await tx.InsertAsync(new DocumentKey(SeedModules.ClaimCollection, claimKey), marker);
                return true;
            },
            new TransactionRunOptions(TimeSpan.FromSeconds(10)));

    /// <summary>Runs <paramref name="body"/> with a creation-shaped context of <see cref="PlayerId"/> inside a store transaction.</summary>
    private Task InAttemptAsync(Func<CommandContext, Task> body) =>
        _h.Store.RunTransactionAsync(
            async tx =>
            {
                var loaded = new Dictionary<string, LoadedAggregate>(StringComparer.Ordinal)
                {
                    [SeedAggregates.A] = _h.Serializer.Load(SeedAggregates.ADescriptor, PlayerId, null),
                };
                var actor = new ActorContext(PlayerId, ActorType.Player, PlayerId, "test", "dev", new HashSet<string>(), "corr");
                var descriptor = new CommandDescriptor(AccountCreation.Operation, [SeedAggregates.A], maxClaimMarkers: 3);
                await body(new CommandContext(actor, _h.Clock.UtcNow, _h.Config, loaded, descriptor, tx, "receipt-1"));
                return true;
            },
            new TransactionRunOptions(TimeSpan.FromSeconds(10)));

    /// <summary>A game's own double written before slice 023: it implements no owner member and still compiles.</summary>
    private sealed class HandWrittenContext(string existing) : ICommandContext
    {
        public ActorContext Actor => throw new NotSupportedException();

        public DateTimeOffset Now => DateTimeOffset.UnixEpoch;

        public string ConfigVersion => "test";

        public IGameConfig Config => throw new NotSupportedException();

        public TState Get<TState>(string aggregateId)
            where TState : class => throw new NotSupportedException();

        public void Set<TState>(string aggregateId, TState state)
            where TState : class => throw new NotSupportedException();

        public ValueTask<bool> TryClaimAsync(string collection, string claimKey) => ValueTask.FromResult(claimKey != existing);

        public void AddOutbox(string kind, object payload) => throw new NotSupportedException();

        public string NewId(string purpose) => purpose;

        public long NewSeed(string purpose) => 0;
    }
}
