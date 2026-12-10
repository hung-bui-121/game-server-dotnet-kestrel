using GameServer.Commands;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules.Economy;

namespace GameServer.Modules.Iap;

/// <summary>
/// A game's products that it grants with its own code (slice 024, FG-057), registered with
/// <c>new IapModule(o =&gt; o.UseSelfGrantingResolver&lt;T&gt;(mayTouch: [...], mayRead: [...]))</c>. For a product
/// <see cref="Plan"/> answers, <c>iap.purchase</c> verifies the receipt, checks the account binding, claims the purchase once (the same
/// <c>extref::iap_{store}::{reference}</c> claim as <c>iap.json</c> products), then calls <see cref="GrantAsync"/> with a writable context;
/// the framework counts the purchase and writes the <c>payment</c> record after the resolver's outbox entries. Such a product must not be
/// in <c>iap.json</c> (startup check). A product <see cref="Plan"/> does not answer for goes the <c>iap.json</c> way of slice 023.
/// </summary>
public interface IIapSelfGrantingResolver
{
    /// <summary>
    /// The aggregates the purchase of <paramref name="productId"/> loads and may write (plus <c>iap</c>, which the framework adds), or null
    /// when the game does not sell the product itself. Reads config only, and answers the same on every call in a process: it runs
    /// before the transaction (for the request's scope) and again in the handler, and both must agree. Build Touches from the product's
    /// resources with <c>EconomyAggregates.TouchesFor</c>; a plan that omits an aggregate <see cref="GrantAsync"/> writes fails at the first
    /// purchase (DAT-09, <c>INTERNAL</c>).
    /// </summary>
    IapGrantPlan? Plan(string store, string productId, IGameConfig config);

    /// <summary>Every product <see cref="Plan"/> answers for, read from config; the startup check plans each one (FR-050).</summary>
    IEnumerable<IapProductKey> Products(IGameConfig config);

    /// <summary>
    /// Grants the purchase through <paramref name="context"/> (e.g. <c>EconomyOperations.Grant</c> or game code) with
    /// <see cref="IapSelfGrantRequest.Ledger"/>. Pure like a handler (CMD-04): it runs once per transaction attempt. Must not claim (the
    /// framework holds the purchase's one claim) and must not write <c>iap</c>. <see cref="IapSelfGrantOutcome.Ok"/> commits with
    /// <c>OK</c>; <see cref="IapSelfGrantOutcome.Reject"/> rolls back everything, claim included (never parked: the client does not
    /// acknowledge, the store presents the purchase again or refunds it). An exception answers <c>INTERNAL</c> with nothing committed.
    /// </summary>
    ValueTask<IapSelfGrantOutcome> GrantAsync(IapSelfGrantRequest request, ICommandContext context);
}

/// <summary>A product key: <c>{store}:{productId}</c> as in <c>iap.json</c>.</summary>
public sealed record IapProductKey(string Store, string ProductId);

/// <summary>
/// The aggregates of a self-granted product's purchase: <paramref name="Touches"/> (1..3, the framework adds <c>iap</c>) and
/// <paramref name="Reads"/>, all declared with <c>UseSelfGrantingResolver</c> or touched by <c>iap.purchase</c> (<c>wallet</c>,
/// <c>inventory</c>). Neither list may name <c>iap</c>.
/// </summary>
public sealed record IapGrantPlan(IReadOnlyList<string> Touches, IReadOnlyList<string>? Reads = null);

/// <summary>
/// What the resolver grants for: the verified purchase, its plan, the ledger source to grant with (<c>iap</c>, the transaction id of the
/// purchase's <c>payment</c> record, the store order id; never the purchase token) and the player's earlier committed purchases of the
/// product (both kinds of products count, from slice 023 on).
/// </summary>
public sealed record IapSelfGrantRequest(VerifiedPurchase Purchase, IapGrantPlan Plan, LedgerSource Ledger, long PurchaseCount);

/// <summary>The answer of <see cref="IIapSelfGrantingResolver.GrantAsync"/>.</summary>
public readonly record struct IapSelfGrantOutcome
{
    private IapSelfGrantOutcome(bool isOk, IReadOnlyList<IapGrant> granted, ErrorCode? error, IReadOnlyDictionary<string, string>? details)
    {
        IsOk = isOk;
        Granted = granted;
        Error = error;
        Details = details;
    }

    /// <summary>True for <see cref="Ok"/>; false for <see cref="Reject"/> and for <c>default</c> (a programming error, <c>INTERNAL</c>).</summary>
    public bool IsOk { get; }

    /// <summary>
    /// What the purchase granted, as the client shows it (<c>IapPurchaseResult.granted</c>); empty for a rejection. A line may be a
    /// label of the game; a line that names a <c>resources.json</c> resource with <c>"ledger": false</c> is a programming error
    /// (<c>INTERNAL</c>, nothing commits): a paid grant keeps its ledger record.
    /// </summary>
    public IReadOnlyList<IapGrant> Granted { get; }

    /// <summary>The rejection code; null for <see cref="Ok"/>.</summary>
    public ErrorCode? Error { get; }

    /// <summary>Details of the rejection, sent in <c>CommandResponse.details</c>.</summary>
    public IReadOnlyDictionary<string, string>? Details { get; }

    /// <summary>
    /// Commits the purchase. <paramref name="granted"/>: at most <see cref="IapGrantRequest.MaxGrants"/> lines, each a non-empty resource
    /// label and a quantity of at least 1 (not checked against <c>resources.json</c>: a game may report an unlock); empty is allowed.
    /// </summary>
    public static IapSelfGrantOutcome Ok(IReadOnlyList<IapGrant> granted)
    {
        ArgumentNullException.ThrowIfNull(granted);
        return new(true, granted, null, null);
    }

    /// <summary>
    /// Rolls back the purchase (claim, state, outbox) and answers <paramref name="code"/>: a business code (HTTP 200) other than <c>OK</c>,
    /// <c>ALREADY_GRANTED</c> and <c>PURCHASE_PARKED</c> (those would make the client acknowledge a purchase nothing was committed for);
    /// any other code answers <c>INTERNAL</c>.
    /// </summary>
    public static IapSelfGrantOutcome Reject(ErrorCode code, IReadOnlyDictionary<string, string>? details = null)
    {
        ArgumentNullException.ThrowIfNull(code);
        return new(false, [], code, details);
    }
}
