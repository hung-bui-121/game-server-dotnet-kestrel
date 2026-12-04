using GameServer.Config;

namespace GameServer.Commands;

/// <summary>
/// The aggregates one execution of a command loads (<see cref="Touches"/> ∪ <see cref="Reads"/>) and may write (<see cref="Touches"/>):
/// a subset of the command's <see cref="CommandDescriptor"/>, its <b>bound</b> (slice 024, FG-057 D1-a). Touches: 1 to
/// <see cref="CommandDescriptor.MaxTouches"/> distinct ids of the bound's Touches. Reads: distinct ids of the bound's Touches or Reads, none
/// also in Touches. The runner keeps the bound's order whatever order these lists have.
/// </summary>
public sealed record CommandScope(IReadOnlyList<string> Touches, IReadOnlyList<string> Reads);

/// <summary>
/// Narrows a command to the aggregates one request needs (slice 024, D1-a), registered with
/// <c>Command.Define&lt;TReq, TRes&gt;(bound).HandledBy&lt;THandler&gt;().ScopedBy&lt;TScope&gt;()</c>. The runner calls
/// <see cref="Resolve"/> once per execution, outside the transaction, after the replay and guard checks: a replay never runs it, and every
/// transaction attempt and insert-race round of the execution reuses its answer. A scope outside the command's bound is a module bug:
/// <c>INTERNAL</c> before anything is read or written.
/// </summary>
/// <remarks>
/// <see cref="Resolve"/> must be pure over <c>request</c> and <c>config</c>: no store, no clock, no randomness, no I/O (the scope cannot
/// depend on player state, which is only read inside the transaction). A <see cref="GameServer.Errors.GameServerException"/> it throws is answered as
/// is (nothing read or written); any other exception answers <c>INTERNAL</c>. Created from DI per execution; its constructor follows the
/// query-handler rule (no store, runner, writer or service provider).
/// </remarks>
public interface ICommandScopeResolver<in TRequest>
{
    CommandScope Resolve(TRequest request, IGameConfig config);
}
