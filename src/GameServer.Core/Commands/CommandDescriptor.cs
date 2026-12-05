using GameServer.Actors;

namespace GameServer.Commands;

/// <summary>
/// Description of a state-changing command (DAT-09, PLY-06) and its <b>bound</b>: the aggregates any request of the command may load
/// (<see cref="Touches"/> ∪ <see cref="Reads"/>) and write (<see cref="Touches"/>). The scope of a request is the bound itself, or the
/// narrower set its scope resolver returns (<see cref="CommandRegistration{TRequest, TResult}.ScopedBy{TScope}"/>, slice 024); the runner
/// loads that scope once per attempt and may only write its Touches.
/// </summary>
public sealed class CommandDescriptor
{
    public const int MaxTouches = 4;
    public const int MaxClaimMarkersLimit = 2;

    public CommandDescriptor(
        string operation,
        IReadOnlyList<string> touches,
        IReadOnlyList<string>? reads = null,
        int maxClaimMarkers = 0,
        SecurityProfile profile = SecurityProfile.Player,
        string? permission = null,
        IReadOnlyList<string>? counterpartyTouches = null)
    {
        Operation = operation;
        Touches = touches;
        Reads = reads ?? [];
        MaxClaimMarkers = maxClaimMarkers;
        Profile = profile;
        Permission = permission;
        CounterpartyTouches = counterpartyTouches ?? [];
    }

    /// <summary>Unique operation name, <c>&lt;module&gt;.&lt;command&gt;</c>.</summary>
    public string Operation { get; }

    /// <summary>Aggregates the command may write (1..4, together with <see cref="CounterpartyTouches"/>).</summary>
    public IReadOnlyList<string> Touches { get; }

    /// <summary>Aggregates the command only reads.</summary>
    public IReadOnlyList<string> Reads { get; }

    /// <summary>Maximum number of claim markers inserted per execution (0..2).</summary>
    public int MaxClaimMarkers { get; }

    public SecurityProfile Profile { get; }

    /// <summary>GM permission required when <see cref="Profile"/> is <see cref="SecurityProfile.Gm"/>.</summary>
    public string? Permission { get; }

    /// <summary>
    /// Aggregates of the command's <b>counterparty</b> (slice 028, FG-047 a): one other player, named per request by the registration's
    /// <see cref="ICounterpartyResolver{TRequest}"/>, whose aggregates the command reads and may write in the same transaction
    /// (<see cref="ICommandContext.GetCounterparty{TState}"/>, <see cref="ICommandContext.SetCounterparty{TState}"/>). Empty = no counterparty.
    /// Startup rules: 0..2 distinct registered ids, <see cref="Touches"/> + these ≤ <see cref="MaxTouches"/>, set exactly when the command has a
    /// counterparty resolver, never on a scoped command, never a split target.
    /// </summary>
    public IReadOnlyList<string> CounterpartyTouches { get; }
}
