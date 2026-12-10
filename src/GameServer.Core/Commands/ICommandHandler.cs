using GameServer.Actors;
using GameServer.Config;
using GameServer.Errors;

namespace GameServer.Commands;

/// <summary>
/// Business logic of a command. It must be pure with respect to <see cref="ICommandContext"/>:
/// no HTTP calls or other side effects, because the transaction may run it several times (CMD-04).
/// </summary>
public interface ICommandHandler<in TRequest, TResult>
{
    ValueTask<CommandOutcome<TResult>> HandleAsync(TRequest request, ICommandContext context);
}

/// <summary>Untyped view of a command outcome.</summary>
public interface ICommandOutcome
{
    /// <summary>True when the changes are committed (with or without a business code).</summary>
    bool IsOk { get; }

    object? Result { get; }

    /// <summary>
    /// Business code returned with HTTP 200: the rejection reason when <see cref="IsOk"/> is false, or the code of a
    /// committed outcome (e.g. BATTLE_EXPIRED); null means OK.
    /// </summary>
    ErrorCode? Error { get; }

    /// <summary>
    /// Details of a rejection. A code that is not HTTP 200 sends them in the error envelope (e.g. IDENTITY_CONFLICT). A business
    /// code (HTTP 200) sends them in <c>CommandResponse.details</c> (since 0.7.0, BC-11). They reach the client: keep them safe to
    /// show (no secrets, no other player's data).
    /// </summary>
    IReadOnlyDictionary<string, string>? Details => null;
}

/// <summary>Result of a handler: success with a result, or a business rejection (HTTP 200 + code).</summary>
public readonly record struct CommandOutcome<TResult> : ICommandOutcome
{
    private CommandOutcome(bool isOk, TResult? result, ErrorCode? error, IReadOnlyDictionary<string, string>? details = null)
    {
        IsOk = isOk;
        Result = result;
        Error = error;
        Details = details;
    }

    public bool IsOk { get; }

    public TResult? Result { get; }

    public ErrorCode? Error { get; }

    public IReadOnlyDictionary<string, string>? Details { get; }

    object? ICommandOutcome.Result => Result;

    public static CommandOutcome<TResult> Ok(TResult result) => new(true, result, null);

    /// <summary>Commits the changes but reports a business code (HTTP 200), e.g. an expired battle that is cleared.</summary>
    public static CommandOutcome<TResult> Commit(TResult result, ErrorCode code) => new(true, result, code);

    /// <summary>
    /// Rejects the command: nothing is written and no receipt is created. A business code (HTTP 200) is returned in the
    /// command response with <paramref name="details"/> in <c>CommandResponse.details</c>; any other code (e.g. 409
    /// IDENTITY_CONFLICT) as an error envelope carrying <paramref name="details"/>.
    /// </summary>
    public static CommandOutcome<TResult> Reject(ErrorCode error, IReadOnlyDictionary<string, string>? details = null) =>
        new(false, default, error, details);
}

/// <summary>Everything a handler may use. Writes are buffered and committed in one transaction (DAT-04).</summary>
public interface ICommandContext
{
    ActorContext Actor { get; }

    /// <summary>Server time fixed for this attempt.</summary>
    DateTimeOffset Now { get; }

    string ConfigVersion { get; }

    IGameConfig Config { get; }

    /// <summary>
    /// The aggregates this request loads and may write when the command is scoped per request (slice 024,
    /// <see cref="ICommandScopeResolver{TRequest}"/>): the effective Touches and Reads, in the bound's order. Null for an unscoped command
    /// and for a context that does not know its scope (default member). A handler that plans its aggregates again (the IAP self-granting
    /// path) compares its plan with it, so a resolver that answers differently fails with a clear line (024 review N4).
    /// </summary>
    CommandScope? Scope => null;

    /// <summary>Returns a fresh copy of an aggregate declared in Touches or Reads (default state if missing).</summary>
    TState Get<TState>(string aggregateId)
        where TState : class;

    /// <summary>Replaces the state of an aggregate declared in Touches.</summary>
    void Set<TState>(string aggregateId, TState state)
        where TState : class;

    /// <summary>
    /// Whether an aggregate declared in Touches or Reads is stored (slice 026): "never stored" versus "stored with a default-looking state".
    /// Reflects the read at the start of this attempt (a <see cref="Set{TState}"/> does not change it). An undeclared id throws like
    /// <see cref="Get{TState}"/>. The default member (a context that cannot report it) throws <see cref="NotSupportedException"/>.
    /// </summary>
    AggregatePresence Presence(string aggregateId) =>
        throw new NotSupportedException("This command context cannot report aggregate presence.");

    /// <summary>
    /// Reserves an insert-only claim marker. Returns false if the marker already exists.
    /// The marker is inserted only if the command commits.
    /// </summary>
    ValueTask<bool> TryClaimAsync(string collection, string claimKey);

    /// <summary>
    /// <see cref="TryClaimAsync(string, string)"/> storing <paramref name="attributes"/> in the marker (e.g. the provider
    /// attributes of an identity mapping, IDN-04). Contexts that cannot store attributes refuse non-empty ones.
    /// </summary>
    ValueTask<bool> TryClaimAsync(string collection, string claimKey, IReadOnlyDictionary<string, string>? attributes) =>
        attributes is { Count: > 0 }
            ? throw new NotSupportedException("This command context cannot store claim attributes.")
            : TryClaimAsync(collection, claimKey);

    /// <summary>
    /// <see cref="TryClaimAsync(string, string)"/> that also says who holds a marker that already exists (slice 023 FR-050):
    /// <see cref="ClaimOwner.ThisPlayer"/> when it records <see cref="ActorContext.PlayerId"/>, <see cref="ClaimOwner.OtherPlayer"/>
    /// otherwise. The default (a context that cannot read markers) answers <see cref="ClaimOwner.Unknown"/> for an existing marker.
    /// </summary>
    async ValueTask<ClaimOwner> TryClaimWithOwnerAsync(string collection, string claimKey) =>
        await TryClaimAsync(collection, claimKey).ConfigureAwait(false) ? ClaimOwner.Claimed : ClaimOwner.Unknown;

    /// <summary>Adds an outbox entry committed inside the receipt (JOB-02).</summary>
    void AddOutbox(string kind, object payload);

    /// <summary>
    /// <see cref="AddOutbox(string, object)"/> for the player the entry is about (slice 028, FG-047 d): the actor's player, or the
    /// <see cref="CounterpartyPlayerId"/>. The delivery then names that player (<c>OutboxDelivery.PlayerId</c>; the analytics
    /// <c>userID</c>, the GM audit <c>playerId</c>), and an analytics record of the counterparty carries no <c>actorId</c>. Any other id is a
    /// module bug (<see cref="InvalidOperationException"/> → <c>INTERNAL</c>). The default member forwards the actor's own player and throws
    /// <see cref="NotSupportedException"/> for any other.
    /// </summary>
    void AddOutbox(string kind, object payload, string forPlayerId)
    {
        if (!string.Equals(forPlayerId, Actor.PlayerId, StringComparison.Ordinal))
        {
            throw new NotSupportedException("This command context cannot add an outbox entry for another player.");
        }

        AddOutbox(kind, payload);
    }

    /// <summary>
    /// The counterparty of this execution (slice 028): the player the registration's <see cref="ICounterpartyResolver{TRequest}"/> named, or
    /// null (no resolver, or it answered null). The default member answers null.
    /// </summary>
    string? CounterpartyPlayerId => null;

    /// <summary>
    /// A fresh copy of the counterparty's aggregate <paramref name="aggregateId"/> (declared in
    /// <see cref="CommandDescriptor.CounterpartyTouches"/>), or null when the document does not exist: another player's data is never
    /// created. An undeclared id or a run without a counterparty throws <see cref="InvalidOperationException"/>. The default member throws
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    TState? GetCounterparty<TState>(string aggregateId)
        where TState : class =>
        throw new NotSupportedException("This command context has no counterparty.");

    /// <summary>
    /// Replaces the state of the counterparty's aggregate <paramref name="aggregateId"/>, committed with the actor's writes in the same
    /// transaction (the same size and revision rules). The document must exist (<see cref="GetCounterparty{TState}"/> not null); an undeclared
    /// id, a missing document or a run without a counterparty throws <see cref="InvalidOperationException"/>. The default member throws
    /// <see cref="NotSupportedException"/>.
    /// </summary>
    void SetCounterparty<TState>(string aggregateId, TState state)
        where TState : class =>
        throw new NotSupportedException("This command context has no counterparty.");

    /// <summary>
    /// Moves an existing claim marker from <paramref name="expectedOwnerPlayerId"/> to <paramref name="newOwnerPlayerId"/> (slice 028,
    /// FG-047 b), both the actor's player or the <see cref="CounterpartyPlayerId"/>, distinct. Reads the marker in the transaction:
    /// <see cref="ClaimReassignment.Reassigned"/> stages its replace (<c>playerId</c> = new owner, <c>receiptId</c> = this command's receipt,
    /// <c>reassignedAtUtc</c> = <see cref="Now"/>, every other field kept), <see cref="ClaimReassignment.Missing"/>,
    /// <see cref="ClaimReassignment.AlreadyNewOwner"/> and <see cref="ClaimReassignment.OtherOwner"/> stage nothing. Same collection rules as <see cref="TryClaimAsync(string, string)"/>; counts
    /// toward <see cref="CommandDescriptor.MaxClaimMarkers"/>; one claim operation per key per command. A third owner id is a module bug
    /// (<see cref="InvalidOperationException"/>). The default member throws <see cref="NotSupportedException"/>.
    /// <para>
    /// A commit that moves a claim re-reads the counterparty documents its first read found missing and re-runs the command when one
    /// exists now, so a decision on "the counterparty has no such document" is serialized with a writer that creates the document and
    /// writes this marker in one transaction (an account creation anchored on the marker). A writer that does not write the marker is
    /// not serialized with it.
    /// </para>
    /// </summary>
    ValueTask<ClaimReassignment> ReassignClaimAsync(string collection, string claimKey, string expectedOwnerPlayerId, string newOwnerPlayerId) =>
        throw new NotSupportedException("This command context cannot reassign claim markers.");

    /// <summary>
    /// Deterministic id for <paramref name="purpose"/>: identical across transaction attempts and request retries of this
    /// command (derived from the receipt), different for every other command.
    /// </summary>
    string NewId(string purpose);

    /// <summary>Deterministic 64-bit seed for <paramref name="purpose"/> (PLY-05: server-issued randomness).</summary>
    long NewSeed(string purpose);
}
