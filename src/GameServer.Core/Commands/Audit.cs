namespace GameServer.Commands;

/// <summary>
/// Audit record of a GM mutation (SEC-14), committed as an outbox entry of the command's receipt. With the projection
/// wrapper (receiptId, committedAtUtc) it carries the 7 required fields: actor, permission/action, target, reason,
/// before/after, UTC time, correlation. The receipt id is a reference only: receipts expire (slice 019).
/// </summary>
public sealed record AuditEntry(
    string ActorId,
    string Permission,
    string Action,
    string TargetPlayerId,
    string Reason,
    object? Before,
    object? After,
    string CorrelationId);

public static class AuditExtensions
{
    /// <summary>Outbox kind projected into collection <c>gm_audit</c> by the GM module.</summary>
    public const string OutboxKind = "gm_audit";

    /// <summary>
    /// Records an audit entry inside the current command. Pass what the mutation changed as <paramref name="before"/> and
    /// <paramref name="after"/> (e.g. <c>economy.adjust</c>: the resource with its balance): the entry must stand alone, since
    /// receipts expire after the replay window and the resource ledger is an analytics stream (slice 019 FR-013).
    /// </summary>
    public static void AddAudit(this ICommandContext context, string permission, string action, string reason, object? before = null, object? after = null) =>
        context.AddOutbox(OutboxKind, new AuditEntry(
            context.Actor.ActorId,
            permission,
            action,
            context.Actor.PlayerId ?? string.Empty,
            reason,
            before,
            after,
            context.Actor.CorrelationId));

    /// <summary>
    /// <see cref="AddAudit(ICommandContext, string, string, string, object?, object?)"/> of a mutation of <paramref name="targetPlayerId"/>
    /// (slice 028, FG-047 d): the actor's player or the command's counterparty; <see cref="AuditEntry.TargetPlayerId"/> and the projected
    /// <c>playerId</c> are that player (so its purge anonymizes the row), the actor stays in <see cref="AuditEntry.ActorId"/>. Any other id
    /// throws <see cref="InvalidOperationException"/> (a module bug: <c>INTERNAL</c>).
    /// </summary>
    public static void AddAudit(
        this ICommandContext context,
        string permission,
        string action,
        string reason,
        object? before,
        object? after,
        string targetPlayerId)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentException.ThrowIfNullOrEmpty(targetPlayerId);
        context.AddOutbox(
            OutboxKind,
            new AuditEntry(context.Actor.ActorId, permission, action, targetPlayerId, reason, before, after, context.Actor.CorrelationId),
            targetPlayerId);
    }
}
