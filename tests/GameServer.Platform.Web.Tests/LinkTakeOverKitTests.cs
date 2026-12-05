using GameServer.Analytics;
using GameServer.Commands;
using GameServer.Modules.Identity;
using GameServer.TestKit;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 028 T047 (module-authoring example, consumer guide §21): a command that changes another player, tested with the kit's
/// <see cref="CommandContextDouble"/> — seed the counterparty's state and the claim it holds, run the handler, read what it would write
/// for both players, the claim it moves and the outbox entries of each player, and check the commit rules.
/// </summary>
public sealed class LinkTakeOverKitTests
{
    private const string Caller = "p_caller";
    private const string Holder = "p_holder";
    private const string Key = "pgs:g-kit";

    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task The_take_over_handler_moves_the_claim_and_writes_both_players_on_the_double()
    {
        var context = CommandContextDouble.Create(TakeOverLinkHandler.Operation, new IdentityModule())
            .AsPlayer(Caller)
            .At(Now)
            .WithCounterparty(Holder)
            .Seed(IdentityAggregates.Profile, new ProfileState { Identities = ["guest:caller"] })
            .SeedCounterparty(IdentityAggregates.Profile, new ProfileState { SessionEpoch = 3, Identities = ["guest:holder", Key] })
            .SeedClaim(IdentityCollections.Identities, Key, Holder);
        var ticket = new LinkConflictTicket(Caller, Key, "pgs", Holder, 3, Now.AddMinutes(5));
        var handler = new TakeOverLinkHandler(new LinkTakeOverPolicy(FormerHolderPolicy.RequestDeletion, GraceDays: 30), []);

        var outcome = await handler.HandleAsync(new TakeOverLinkCommand(ticket), context);

        outcome.IsOk.ShouldBeTrue();
        outcome.Result.ShouldBe(new TakeOverLinkResult("pgs", AlreadyLinked: false, Now.AddDays(30)));
        context.Written<ProfileState>(IdentityAggregates.Profile)!.Identities.ShouldBe(["guest:caller", Key]);
        var holder = context.WrittenCounterparty<ProfileState>(IdentityAggregates.Profile)!;
        holder.Identities.ShouldBe(["guest:holder"]);
        holder.SessionEpoch.ShouldBe(4);
        holder.Deleted!.PurgeAfterUtc.ShouldBe(Now.AddDays(30));
        context.ReassignedClaims.ShouldBe([new RecordedReassignment(IdentityCollections.Identities, Key, Holder, Caller)]);
        context.Outbox.Select(e => (e.Kind, e.PlayerId)).ShouldBe([(AnalyticsOutbox.Kind, null), (AnalyticsOutbox.Kind, Holder)]);
        context.CheckCommit(outcome).ShouldBeEmpty();
    }

    [Fact]
    public async Task A_stale_ticket_is_refused_on_the_double_without_writes()
    {
        var context = CommandContextDouble.Create(TakeOverLinkHandler.Operation, new IdentityModule())
            .AsPlayer(Caller)
            .At(Now)
            .WithCounterparty(Holder)
            .SeedCounterparty(IdentityAggregates.Profile, new ProfileState { SessionEpoch = 4, Identities = [Key] })
            .SeedClaim(IdentityCollections.Identities, Key, Holder);
        var handler = new TakeOverLinkHandler(new LinkTakeOverPolicy(FormerHolderPolicy.RequestDeletion, GraceDays: 30), []);

        var outcome = await handler.HandleAsync(new TakeOverLinkCommand(new LinkConflictTicket(Caller, Key, "pgs", Holder, 3, Now.AddMinutes(5))), context);

        outcome.IsOk.ShouldBeFalse();
        outcome.Error.ShouldBe(IdentityErrors.LinkNotConflicted);
        outcome.Details![LinkTakeOverRules.StateDetail].ShouldBe(LinkTakeOverRules.StateChanged);
        context.Writes.ShouldBeEmpty();
        context.CounterpartyWrites.ShouldBeEmpty();
    }
}
