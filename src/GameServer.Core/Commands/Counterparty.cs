namespace GameServer.Commands;

/// <summary>
/// Names the <b>counterparty</b> of one request of a command (slice 028, FG-047 a): the one other player whose
/// <see cref="CommandDescriptor.CounterpartyTouches"/> the command reads and may write in the same transaction. Registered with
/// <c>Command.Define&lt;TReq, TRes&gt;(descriptor).HandledBy&lt;THandler&gt;().WithCounterparty&lt;TResolver&gt;()</c>. The runner calls
/// <see cref="Resolve"/> once per execution, outside the transaction, after the replay and guard checks: a replay never runs it, and every
/// transaction attempt and insert-race round of the execution reuses its answer.
/// </summary>
/// <remarks>
/// <see cref="Resolve"/> must be pure over <c>request</c>: no store, no clock, no randomness, no I/O (the counterparty's state is only read
/// inside the transaction). Null runs the request without a counterparty (<see cref="ICommandContext.CounterpartyPlayerId"/> null). A
/// <see cref="GameServer.Errors.GameServerException"/> it throws is answered as is (nothing read or written); any other exception, the
/// actor's own player id or a value that is not a player id answers <c>INTERNAL</c> before anything is read. Created from DI per execution;
/// its constructor follows the query-handler rule (no store, runner, writer or service provider). The counterparty is not leased by the
/// per-player command limiter and not checked by the command guards (bans): the handler decides what the counterparty's state allows.
/// </remarks>
public interface ICounterpartyResolver<in TRequest>
{
    string? Resolve(TRequest request);
}

/// <summary>The answer of <see cref="ICommandContext.ReassignClaimAsync"/> (slice 028, FG-047 b).</summary>
public enum ClaimReassignment
{
    /// <summary>The marker named the expected owner; its replace (new owner, this receipt, reassignment time) commits with the command.</summary>
    Reassigned,

    /// <summary>No marker exists under the key; nothing is staged.</summary>
    Missing,

    /// <summary>The marker names another owner than the expected one and the new one (or none); nothing is staged.</summary>
    OtherOwner,

    /// <summary>The marker already names the new owner (an earlier command moved it); nothing is staged.</summary>
    AlreadyNewOwner,
}
