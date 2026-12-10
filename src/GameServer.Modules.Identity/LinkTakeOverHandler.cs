using GameServer.Actors;
using GameServer.Analytics;
using GameServer.Commands;

namespace GameServer.Modules.Identity;

/// <summary><c>identity.take_over_link</c>: the opened conflict ticket, null when it was unreadable or of another player.</summary>
public sealed record TakeOverLinkCommand(LinkConflictTicket? Ticket);

/// <param name="Provider">Provider of the identity.</param>
/// <param name="AlreadyLinked">The caller held the identity already (a resend after a lost answer, or another link).</param>
/// <param name="FormerHolderPurgeAfterUtc">
/// When the former holder is purged; null when nothing moved, the holder is kept, or the identity had no account behind it (an orphan
/// mapping).
/// </param>
public sealed record TakeOverLinkResult(string Provider, bool AlreadyLinked, DateTimeOffset? FormerHolderPurgeAfterUtc);

/// <summary>The counterparty of a take-over: the holder the ticket names (none without a readable ticket).</summary>
public sealed class TakeOverCounterparty : ICounterpartyResolver<TakeOverLinkCommand>
{
    public string? Resolve(TakeOverLinkCommand request)
    {
        ArgumentNullException.ThrowIfNull(request);
        return request.Ticket?.HolderId;
    }
}

/// <summary>Fields of <c>identity_link</c> v1 (slice 028 FR-047): no provider subject, never the other player's id.</summary>
public sealed record IdentityLinkFields(string Action, string Role, string Provider, string LinkChangeId);

/// <summary>
/// <c>identity.take_over_link</c> (slice 028 FR-040..FR-047, FG-047 a): moves the identity of the ticket from its holder (the
/// counterparty) to the caller in one transaction — the claim names the caller, the caller's profile gains the key, the holder's
/// profile loses it with its session epoch + 1 and, by policy, a deletion request — with one <c>identity_link</c> analytics event per
/// player, committed with the receipt. Every attempt decides with <see cref="LinkTakeOverRules.Decide"/> on what it read. Invariant
/// (FR-052): a move always writes the former holder's profile, so a concurrent login, purge, ban or take-over of that player conflicts
/// with it and one of them re-runs on the other's result. The one exception is an orphan mapping
/// (<see cref="LinkTakeOverRules.IsOrphanMapping"/>): the holder has no profile, a command never creates another player's data, so the
/// move writes the claim and the caller only, with the receiver's analytics event alone. The mapping document, which the account
/// creation rewrites and this move replaces, serializes it with that player's first login only from the claim read on: a first login
/// that commits between this attempt's bundle read (no holder profile) and its claim read leaves the mapping as the claim read sees
/// it. The runner closes that window for every command that moves a claim (review r2 C1): after it staged the move it re-reads the
/// counterparty documents the bundle read found missing and re-runs the attempt when one exists now, so the re-run decides on the
/// profile the login created (<c>changed</c>). The order argument for both stores is on <c>CommandRunner</c>'s
/// <c>EnsureMissingCounterpartyDocumentsAsync</c>.
/// </summary>
public sealed class TakeOverLinkHandler(LinkTakeOverPolicy policy, IEnumerable<ILinkTakeOverRule> rules)
    : ICommandHandler<TakeOverLinkCommand, TakeOverLinkResult>
{
    public const string Operation = "identity.take_over_link";

    public const string TakeOverAction = "take_over";

    public const string ReceiverRole = "receiver";

    public const string GiverRole = "giver";

    public static CommandDescriptor Descriptor { get; } = new(
        Operation,
        touches: [IdentityAggregates.Profile],
        maxClaimMarkers: 1,
        profile: SecurityProfile.Player,
        counterpartyTouches: [IdentityAggregates.Profile]);

    /// <summary><c>("identity_link", 1, "activeTime")</c>.</summary>
    public static AnalyticsEventType IdentityLink { get; } = new("identity_link", 1, "activeTime");

    private readonly ILinkTakeOverRule[] _rules = [.. rules];

    public async ValueTask<CommandOutcome<TakeOverLinkResult>> HandleAsync(TakeOverLinkCommand request, ICommandContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var callerId = context.Actor.PlayerId!;
        var caller = context.Get<ProfileState>(IdentityAggregates.Profile);
        var ticket = request.Ticket;
        var claim = LinkClaimHolder.Nobody;
        ProfileState? holder = null;
        if (ticket is not null && string.Equals(ticket.CallerId, callerId, StringComparison.Ordinal))
        {
            // The reassign reads the claim in this transaction; a refusal below discards what it staged.
            claim = await context.ReassignClaimAsync(IdentityCollections.Identities, ticket.MappingKey, ticket.HolderId, callerId) switch
            {
                ClaimReassignment.Reassigned => LinkClaimHolder.TicketHolder,
                ClaimReassignment.AlreadyNewOwner => LinkClaimHolder.Caller,
                ClaimReassignment.Missing => LinkClaimHolder.Nobody,
                _ => LinkClaimHolder.Other,
            };
            holder = context.GetCounterparty<ProfileState>(IdentityAggregates.Profile);
        }

        var decision = LinkTakeOverRules.Decide(callerId, claim, caller, holder, ticket, context.Now, policy, _rules);
        if (decision.Rejection is { } rejection)
        {
            return CommandOutcome<TakeOverLinkResult>.Reject(rejection, decision.RejectionDetails);
        }

        var provider = ticket!.Provider;
        if (decision.AlreadyLinked)
        {
            if (decision.NewCaller is { } healed)
            {
                context.Set(IdentityAggregates.Profile, healed);
            }

            return CommandOutcome<TakeOverLinkResult>.Ok(new TakeOverLinkResult(provider, AlreadyLinked: true, null));
        }

        context.Set(IdentityAggregates.Profile, decision.NewCaller!);
        var linkChangeId = context.NewId(Operation);
        context.AddAnalyticsEvent(IdentityLink, new IdentityLinkFields(TakeOverAction, ReceiverRole, provider, linkChangeId));
        if (decision.NewHolder is { } newHolder)
        {
            context.SetCounterparty(IdentityAggregates.Profile, newHolder);
            context.AddAnalyticsEvent(IdentityLink, new IdentityLinkFields(TakeOverAction, GiverRole, provider, linkChangeId), ticket.HolderId);
        }

        return CommandOutcome<TakeOverLinkResult>.Ok(new TakeOverLinkResult(provider, AlreadyLinked: false, decision.FormerHolderPurgeAfterUtc));
    }
}
