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
