using System.Diagnostics.CodeAnalysis;
using GameServer.Errors;

namespace GameServer.Modules.Identity;

/// <summary>
/// What a link take-over does to the former holder's account besides removing the identity and ending its sessions (slice 028 FR-045,
/// setting <c>Identity:LinkTakeOver:FormerHolder</c>).
/// </summary>
public enum FormerHolderPolicy
{
    /// <summary>Request the deletion of the former holder (grace period of <c>Identity:Deletion:GraceDays</c>); an earlier request is kept.</summary>
    RequestDeletion,

    /// <summary>Keep the former holder's account; it can still log in with its other identities (a guest credential).</summary>
    Keep,
}

/// <summary>
/// The opened conflict ticket of a refused <c>identity.link</c> (slice 028 FR-020): the caller verified the identity
/// <see cref="MappingKey"/>, which <see cref="HolderId"/> held at session epoch <see cref="HolderSessionEpoch"/>, until
/// <see cref="ExpiresAtUtc"/>. Sealed by the identity adapters (authenticated encryption); the client never reads it.
/// </summary>
public sealed record LinkConflictTicket(
    string CallerId,
    string MappingKey,
    string Provider,
    string HolderId,
    long HolderSessionEpoch,
    DateTimeOffset ExpiresAtUtc);

/// <summary>Who holds the claim of the ticket's identity, as the take-over attempt read it in its transaction.</summary>
public enum LinkClaimHolder
{
    /// <summary>No claim: nobody holds the identity.</summary>
    Nobody,

    /// <summary>The caller (a take-over that committed earlier, or another link).</summary>
    Caller,

    /// <summary>The holder the ticket names.</summary>
    TicketHolder,

    /// <summary>A third player.</summary>
    Other,
}

/// <summary>Settings of the take-over: <c>Identity:LinkTakeOver:FormerHolder</c> and <c>Identity:Deletion:GraceDays</c>.</summary>
public sealed record LinkTakeOverPolicy(FormerHolderPolicy FormerHolder, int GraceDays);

/// <summary>What a game rule sees (slice 028 FR-046): both profiles as the attempt read them, the provider and the attempt time.</summary>
public sealed record LinkTakeOverFacts(ProfileState Caller, ProfileState Holder, string Provider, DateTimeOffset Now);

/// <summary>
/// Optional game veto of a take-over (slice 028 FR-046), registered with <c>services.AddSingleton&lt;ILinkTakeOverRule, T&gt;()</c>. Runs
/// inside the transaction after every framework check, on every attempt: pure, no I/O. Null allows the move; a code refuses it and must
/// be a business code (HTTP 200) of the game's error-code set, else the command fails <c>INTERNAL</c>.
/// </summary>
public interface ILinkTakeOverRule
{
    ErrorCode? Check(LinkTakeOverFacts facts);
}

/// <summary>
/// The decision of one take-over attempt. A <see cref="Rejection"/> writes nothing. Without one: <see cref="AlreadyLinked"/> = nothing to
/// move (a non-null <see cref="NewCaller"/> only adds the mapping key the caller's profile lacked, the self-heal); otherwise the move writes
/// <see cref="NewCaller"/> and <see cref="NewHolder"/> and <see cref="FormerHolderPurgeAfterUtc"/> is the holder's purge date under
/// <see cref="FormerHolderPolicy.RequestDeletion"/>.
/// </summary>
public sealed record LinkTakeOverDecision(
    ErrorCode? Rejection,
    IReadOnlyDictionary<string, string>? RejectionDetails,
    bool AlreadyLinked,
    ProfileState? NewCaller,
    ProfileState? NewHolder,
    DateTimeOffset? FormerHolderPurgeAfterUtc)
{
    public static LinkTakeOverDecision Reject(ErrorCode code, IReadOnlyDictionary<string, string>? details = null) =>
        new(code, details, AlreadyLinked: false, null, null, null);
}

/// <summary>
/// Pure rules of the link take-over (slice 028 FR-042, FR-043, FR-045, FR-046): the identity G moves from its holder B to the caller A,
/// B loses G, B's sessions end and, by policy, B is put on the deletion path. Re-run by every transaction attempt on what it read, so a
/// concurrent login, purge, ban or other take-over is decided on the state that won.
/// </summary>
public static class LinkTakeOverRules
{
    /// <summary>Details key of <see cref="IdentityErrors.LinkNotConflicted"/>.</summary>
    public const string StateDetail = "state";

    /// <summary>Nobody holds the identity any more: link it again.</summary>
    public const string StateUnlinked = "unlinked";

    /// <summary>The caller holds it (summary only; the take-over answers OK <c>already_linked</c>).</summary>
    public const string StateSelf = "self";

    /// <summary>The ticket is unreadable, of another player, or the holder or its session epoch differ from what the ticket names.</summary>
    public const string StateChanged = "changed";

    /// <summary>The ticket is older than <c>Identity:LinkConflict:TicketSeconds</c>.</summary>
    public const string StateExpired = "expired";

    /// <summary>
    /// In this order (US2): no readable ticket of this caller → <c>changed</c>; the caller holds the claim → already linked (the caller's
    /// profile gains the key if missing); nobody holds it → <c>unlinked</c>; ticket expired at <paramref name="now"/> → <c>expired</c>; a
    /// third player holds it → <c>changed</c>; the caller has another identity of the provider → <c>PROVIDER_ALREADY_LINKED</c>; the
    /// holder's profile is gone or its purge started → <c>LINK_HOLDER_PURGING</c>; the holder's session epoch is not the ticket's →
    /// <c>changed</c>; the holder has an active ban of any scope → <c>LINK_HOLDER_SUSPENDED</c>; the caller's own deletion was requested →
    /// <c>ACCOUNT_DELETED</c>; a game rule's code; else the move. Throws <see cref="InvalidOperationException"/> when a rule answers a code
    /// that is not HTTP 200 (a game bug: <c>INTERNAL</c>).
    /// </summary>
    public static LinkTakeOverDecision Decide(
        string callerId,
        LinkClaimHolder claim,
        ProfileState caller,
        ProfileState? holder,
        LinkConflictTicket? ticket,
        DateTimeOffset now,
        LinkTakeOverPolicy policy,
        IEnumerable<ILinkTakeOverRule>? rules = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(callerId);
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(policy);
        if (ticket is null || !string.Equals(ticket.CallerId, callerId, StringComparison.Ordinal))
        {
            return NotConflicted(StateChanged);
        }

        var key = ticket.MappingKey;
        switch (claim)
        {
            case LinkClaimHolder.Caller:
                var healed = caller.Identities.Contains(key, StringComparer.Ordinal) ? null : WithKey(caller, key);
                return new LinkTakeOverDecision(null, null, AlreadyLinked: true, healed, null, null);
            case LinkClaimHolder.Nobody:
                return NotConflicted(StateUnlinked);
        }

        if (now >= ticket.ExpiresAtUtc)
        {
            return NotConflicted(StateExpired);
        }

        if (claim != LinkClaimHolder.TicketHolder)
        {
            return NotConflicted(StateChanged);
        }

        if (caller.Identities.Any(existing => !string.Equals(existing, key, StringComparison.Ordinal)
                && string.Equals(ProviderIdentities.ProviderOf(existing), ticket.Provider, StringComparison.Ordinal)))
        {
            return LinkTakeOverDecision.Reject(IdentityErrors.ProviderAlreadyLinked);
        }

        if (IsHolderPurging(holder))
        {
            return LinkTakeOverDecision.Reject(IdentityErrors.LinkHolderPurging);
        }

        if (holder.SessionEpoch != ticket.HolderSessionEpoch)
        {
            return NotConflicted(StateChanged);
        }

        if (IsHolderSuspended(holder, now))
        {
            return LinkTakeOverDecision.Reject(IdentityErrors.LinkHolderSuspended);
        }

        if (caller.Deleted is { } deleted)
        {
            return LinkTakeOverDecision.Reject(CoreErrorCodes.AccountDeleted, AccountChecks.DeletionDetails(deleted));
        }

        if (GameRefusal(rules, new LinkTakeOverFacts(caller, holder, ticket.Provider, now)) is { } refusal)
        {
            return LinkTakeOverDecision.Reject(refusal);
        }

        var deletion = policy.FormerHolder == FormerHolderPolicy.RequestDeletion
            ? holder.Deleted ?? new DeletionInfo { RequestedAtUtc = now, PurgeAfterUtc = now.AddDays(policy.GraceDays), PurgeStartedAtUtc = null }
            : holder.Deleted;
        var newHolder = holder with
        {
            Identities = [.. holder.Identities.Where(existing => !string.Equals(existing, key, StringComparison.Ordinal))],
            SessionEpoch = holder.SessionEpoch + 1,
            Deleted = deletion,
        };
        var purgeAfter = policy.FormerHolder == FormerHolderPolicy.RequestDeletion ? deletion?.PurgeAfterUtc : null;
        var newCaller = caller.Identities.Contains(key, StringComparer.Ordinal) ? caller : WithKey(caller, key);
        return new LinkTakeOverDecision(null, null, AlreadyLinked: false, newCaller, newHolder, purgeAfter);
    }

    /// <summary>The holder is being purged: its profile is gone (null) or its purge started. Shared by the summary and the take-over.</summary>
    public static bool IsHolderPurging([NotNullWhen(false)] ProfileState? holder) =>
        holder is null || holder.Deleted?.PurgeStartedAtUtc is not null;

    /// <summary>The holder has a ban of any scope still active at <paramref name="now"/>. Shared by the summary and the take-over.</summary>
    public static bool IsHolderSuspended(ProfileState holder, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(holder);
        return holder.Ban is { } ban && ban.IsActive(now);
    }

    /// <summary><see cref="IdentityErrors.LinkNotConflicted"/> details for <paramref name="state"/>.</summary>
    public static IReadOnlyDictionary<string, string> StateDetails(string state) =>
        new Dictionary<string, string>(StringComparer.Ordinal) { [StateDetail] = state };

    private static ErrorCode? GameRefusal(IEnumerable<ILinkTakeOverRule>? rules, LinkTakeOverFacts facts)
    {
        foreach (var rule in rules ?? [])
        {
            if (rule.Check(facts) is not { } code)
            {
                continue;
            }

            if (code.HttpStatus != 200)
            {
                throw new InvalidOperationException(
                    $"Link take-over rule {rule.GetType().FullName} answered {code.Name} (HTTP {code.HttpStatus}); a rule may only answer a " +
                    "business code (HTTP 200) of the game's error-code set (slice 028 FR-046).");
            }

            return code;
        }

        return null;
    }

    private static LinkTakeOverDecision NotConflicted(string state) =>
        LinkTakeOverDecision.Reject(IdentityErrors.LinkNotConflicted, StateDetails(state));

    private static ProfileState WithKey(ProfileState profile, string key) => profile with { Identities = [.. profile.Identities, key] };
}
