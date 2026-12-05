using GameServer.Errors;
using GameServer.Modules.Identity;
using Shouldly;

namespace GameServer.Platform.Tests.Identity;

/// <summary>
/// Slice 028 T043 (FR-042, FR-043, FR-045, FR-046): <see cref="LinkTakeOverRules.Decide"/> applies the US2 checks in order, both former
/// holder policies, the epoch raise, the self-heal and the game rule.
/// </summary>
public sealed class LinkTakeOverRulesTests
{
    private const string Caller = "p_a";
    private const string Holder = "p_b";
    private const string Key = "pgs:g1";

    private static readonly DateTimeOffset Now = new(2026, 12, 6, 10, 0, 0, TimeSpan.Zero);
    private static readonly LinkTakeOverPolicy Deletion = new(FormerHolderPolicy.RequestDeletion, GraceDays: 30);
    private static readonly LinkTakeOverPolicy Keep = new(FormerHolderPolicy.Keep, GraceDays: 30);
    private static readonly ErrorCode GameCode = new(90001, "GAME_SAYS_NO", 200, false, "No.");

    private static LinkConflictTicket Ticket(long epoch = 4, DateTimeOffset? expires = null, string caller = Caller) =>
        new(caller, Key, "pgs", Holder, epoch, expires ?? Now.AddMinutes(5));

    private static ProfileState HolderProfile(long epoch = 4) => new() { SessionEpoch = epoch, Identities = ["guest:b", Key] };

    private static ProfileState CallerProfile(params string[] identities) => new() { SessionEpoch = 9, Identities = ["guest:a", .. identities] };

    [Fact]
    public void The_move_gives_the_key_to_the_caller_and_ends_the_holders_sessions_with_a_deletion_request()
    {
        var decision = LinkTakeOverRules.Decide(Caller, LinkClaimHolder.TicketHolder, CallerProfile(), HolderProfile(), Ticket(), Now, Deletion);

        decision.Rejection.ShouldBeNull();
        decision.AlreadyLinked.ShouldBeFalse();
        decision.NewCaller!.Identities.ShouldBe(["guest:a", Key]);
        decision.NewCaller.SessionEpoch.ShouldBe(9, "the caller keeps its sessions");
        decision.NewHolder!.Identities.ShouldBe(["guest:b"]);
        decision.NewHolder.SessionEpoch.ShouldBe(5);
        decision.NewHolder.Deleted.ShouldBe(new DeletionInfo { RequestedAtUtc = Now, PurgeAfterUtc = Now.AddDays(30) });
        decision.FormerHolderPurgeAfterUtc.ShouldBe(Now.AddDays(30));
    }

    [Fact]
    public void An_earlier_deletion_request_of_the_holder_is_kept_and_keep_leaves_the_deletion_unchanged()
    {
        var earlier = new DeletionInfo { RequestedAtUtc = Now.AddDays(-3), PurgeAfterUtc = Now.AddDays(27) };
        var pending = HolderProfile() with { Deleted = earlier };

        var requested = LinkTakeOverRules.Decide(Caller, LinkClaimHolder.TicketHolder, CallerProfile(), pending, Ticket(), Now, Deletion);
        var kept = LinkTakeOverRules.Decide(Caller, LinkClaimHolder.TicketHolder, CallerProfile(), pending, Ticket(), Now, Keep);
        var keptActive = LinkTakeOverRules.Decide(Caller, LinkClaimHolder.TicketHolder, CallerProfile(), HolderProfile(), Ticket(), Now, Keep);

        requested.NewHolder!.Deleted.ShouldBe(earlier);
        requested.FormerHolderPurgeAfterUtc.ShouldBe(earlier.PurgeAfterUtc);
        kept.NewHolder!.Deleted.ShouldBe(earlier);
        kept.FormerHolderPurgeAfterUtc.ShouldBeNull();
        keptActive.NewHolder!.Deleted.ShouldBeNull();
        keptActive.NewHolder.SessionEpoch.ShouldBe(5, "both policies end the holder's sessions");
        keptActive.NewHolder.Identities.ShouldBe(["guest:b"]);
    }

    [Fact]
    public void A_claim_of_the_caller_is_already_linked_and_heals_a_missing_key_before_any_other_check()
    {
        var expired = Ticket(expires: Now.AddSeconds(-1));
        var deletedCaller = CallerProfile() with { Deleted = new DeletionInfo { RequestedAtUtc = Now, PurgeAfterUtc = Now.AddDays(1) } };

        var healed = LinkTakeOverRules.Decide(Caller, LinkClaimHolder.Caller, CallerProfile(), null, expired, Now, Deletion);
        var whole = LinkTakeOverRules.Decide(Caller, LinkClaimHolder.Caller, CallerProfile(Key), null, expired, Now, Deletion);
        var deleted = LinkTakeOverRules.Decide(Caller, LinkClaimHolder.Caller, deletedCaller, null, Ticket(), Now, Deletion);

        healed.AlreadyLinked.ShouldBeTrue();
        healed.Rejection.ShouldBeNull();
        healed.NewCaller!.Identities.ShouldBe(["guest:a", Key]);
        healed.NewHolder.ShouldBeNull();
        whole.AlreadyLinked.ShouldBeTrue();
        whole.NewCaller.ShouldBeNull("nothing to write");
        deleted.AlreadyLinked.ShouldBeTrue("US2 1 comes before the caller's deletion check");
    }

    public static TheoryData<string, string, string?> Refusals() => new()
    {
        { "no ticket", "LINK_NOT_CONFLICTED", "changed" },
        { "ticket of another caller", "LINK_NOT_CONFLICTED", "changed" },
        { "unlinked", "LINK_NOT_CONFLICTED", "unlinked" },
        { "unlinked and expired", "LINK_NOT_CONFLICTED", "unlinked" },
        { "expired", "LINK_NOT_CONFLICTED", "expired" },
        { "third holder", "LINK_NOT_CONFLICTED", "changed" },
        { "expired third holder", "LINK_NOT_CONFLICTED", "expired" },
        { "same provider", "PROVIDER_ALREADY_LINKED", null },
        { "holder gone", "LINK_HOLDER_PURGING", null },
        { "holder purging", "LINK_HOLDER_PURGING", null },
        { "purging beats epoch", "LINK_HOLDER_PURGING", null },
        { "holder epoch", "LINK_NOT_CONFLICTED", "changed" },
        { "epoch beats ban", "LINK_NOT_CONFLICTED", "changed" },
        { "holder banned for a group", "LINK_HOLDER_SUSPENDED", null },
        { "ban beats caller deleted", "LINK_HOLDER_SUSPENDED", null },
        { "caller deleted", "ACCOUNT_DELETED", null },
        { "game rule", "GAME_SAYS_NO", null },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public void Each_refusal_comes_in_the_us2_order(string scenario, string code, string? state)
    {
        var claim = LinkClaimHolder.TicketHolder;
        var ticket = (LinkConflictTicket?)Ticket();
        var caller = CallerProfile();
        var holder = (ProfileState?)HolderProfile();
        var rules = new List<ILinkTakeOverRule>();
        var groupBan = new BanInfo { Scope = ["shop"], UntilUtc = Now.AddDays(1) };
        var callerDeleted = new DeletionInfo { RequestedAtUtc = Now, PurgeAfterUtc = Now.AddDays(1) };
        var purging = new DeletionInfo { RequestedAtUtc = Now.AddDays(-31), PurgeAfterUtc = Now.AddDays(-1), PurgeStartedAtUtc = Now };
        switch (scenario)
        {
            case "no ticket": ticket = null; break;
            case "ticket of another caller": ticket = Ticket(caller: "p_other"); break;
            case "unlinked": claim = LinkClaimHolder.Nobody; break;
            case "unlinked and expired": claim = LinkClaimHolder.Nobody; ticket = Ticket(expires: Now); break;
            case "expired": ticket = Ticket(expires: Now); break;
            case "third holder": claim = LinkClaimHolder.Other; break;
            case "expired third holder": claim = LinkClaimHolder.Other; ticket = Ticket(expires: Now.AddSeconds(-5)); break;
            case "same provider": caller = CallerProfile("pgs:another"); holder = null; break;
            case "holder gone": holder = null; break;
            case "holder purging": holder = HolderProfile() with { Deleted = purging }; break;
            case "purging beats epoch": holder = HolderProfile(epoch: 99) with { Deleted = purging }; break;
            case "holder epoch": holder = HolderProfile(epoch: 5); break;
            case "epoch beats ban": holder = HolderProfile(epoch: 5) with { Ban = groupBan }; break;
            case "holder banned for a group": holder = HolderProfile() with { Ban = groupBan }; break;
            case "ban beats caller deleted": holder = HolderProfile() with { Ban = groupBan }; caller = caller with { Deleted = callerDeleted }; break;
            case "caller deleted": caller = caller with { Deleted = callerDeleted }; rules.Add(new Refuse(GameCode)); break;
            case "game rule": rules.Add(new Refuse(null)); rules.Add(new Refuse(GameCode)); break;
        }

        var decision = LinkTakeOverRules.Decide(Caller, claim, caller, holder, ticket, Now, Deletion, rules);

        decision.Rejection.ShouldNotBeNull().Name.ShouldBe(code);
        decision.NewCaller.ShouldBeNull();
        decision.NewHolder.ShouldBeNull();
        if (state is null)
        {
            (decision.RejectionDetails is null || !decision.RejectionDetails.ContainsKey(LinkTakeOverRules.StateDetail)).ShouldBeTrue();
        }
        else
        {
            decision.RejectionDetails![LinkTakeOverRules.StateDetail].ShouldBe(state);
        }

        if (code == "ACCOUNT_DELETED")
        {
            decision.RejectionDetails!["purgeAfter"].ShouldBe("2026-12-07T10:00:00Z");
        }
    }

    [Fact]
    public void An_expired_ban_does_not_refuse_and_the_game_rule_sees_both_profiles()
    {
        var spy = new Refuse(null);
        var holder = HolderProfile() with { Ban = new BanInfo { UntilUtc = Now.AddSeconds(-1) } };

        var decision = LinkTakeOverRules.Decide(Caller, LinkClaimHolder.TicketHolder, CallerProfile(), holder, Ticket(), Now, Deletion, [spy]);

        decision.Rejection.ShouldBeNull();
        var seen = spy.Seen.ShouldNotBeNull();
        seen.Caller.Identities.ShouldBe(["guest:a"]);
        seen.Holder.ShouldBeSameAs(holder);
        seen.Provider.ShouldBe("pgs");
        seen.Now.ShouldBe(Now);
    }

    [Fact]
    public void A_game_rule_answering_a_non_200_code_is_a_game_bug()
    {
        var rule = new Refuse(CoreErrorCodes.Forbidden);

        Should.Throw<InvalidOperationException>(() =>
                LinkTakeOverRules.Decide(Caller, LinkClaimHolder.TicketHolder, CallerProfile(), HolderProfile(), Ticket(), Now, Deletion, [rule]))
            .Message.ShouldContain("may only answer a business code (HTTP 200)");
    }

    private sealed class Refuse(ErrorCode? code) : ILinkTakeOverRule
    {
        public LinkTakeOverFacts? Seen { get; private set; }

        public ErrorCode? Check(LinkTakeOverFacts facts)
        {
            Seen = facts;
            return code;
        }
    }
}
