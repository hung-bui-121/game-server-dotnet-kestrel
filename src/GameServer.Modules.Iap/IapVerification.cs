using GameServer.Errors;

namespace GameServer.Modules.Iap;

/// <summary>
/// The store verifiers the IAP module selected for this host (slice 023 FR-020, FG-044): the fake ones only where
/// <c>IapOptions.UsesFakeVerifier</c> is true (Development/Test), the Google and Apple verifiers everywhere else. Registered as a
/// singleton by <c>IapModule</c>; a game route that verifies a purchase resolves it instead of building a verifier.
/// </summary>
public interface IStoreReceiptVerifiers
{
    /// <summary>Store ids served (<c>apple</c>, <c>google</c>), ordinal order.</summary>
    IReadOnlyCollection<string> Stores { get; }

    /// <summary>True when the fake verifiers serve (Development/Test only; never in Staging, even with the cheat switch).</summary>
    bool UsesFakeVerifiers { get; }

    /// <summary>The verifier of <paramref name="store"/>, or null for a store the module does not serve.</summary>
    IStoreReceiptVerifier? Find(string store);
}

/// <summary>
/// The budget of verifications that call the store (<c>Iap:VerifyPerPlayerPerMinute</c>), entered by <see cref="IapVerification"/>
/// before each of them. The registry <c>IapModule</c> registers implements it, which is how a game route that calls
/// <see cref="IapVerification.VerifyAsync(IStoreReceiptVerifiers, string, string, string, CancellationToken)"/> is counted without
/// naming the player.
/// </summary>
internal interface IStoreCallGate
{
    /// <summary>Counts one store call for the player of the current request; no player, nothing counted.</summary>
    /// <exception cref="GameServerException"><c>RATE_LIMITED</c> with <c>retry_after_ms</c> above the budget.</exception>
    void Enter();
}

/// <summary>
/// Receipt verification with the answers of <c>POST /api/v1/iap/purchase</c> (slice 023 FR-024): <c>BAD_REQUEST</c> for a missing or
/// too long product id, an empty payload or an unknown store; <c>STORE_UNAVAILABLE</c> (503, retryable, <c>retry_after_ms</c>
/// <see cref="StoreRetryAfterMs"/>) when the store cannot answer. Call it <b>only before the runner</b> (in the <c>toDomainAsync</c> of
/// <c>MapPlayerCommand</c>): the SDK reads <c>STORE_UNAVAILABLE</c> as "nothing committed" (slice 022), which holds only because no
/// transaction has started.
/// <para>
/// With the registry <c>IapModule</c> registered, a verification that calls the store (<see cref="IStoreReceiptVerifier.CallsStore"/>) is
/// counted against <c>Iap:VerifyPerPlayerPerMinute</c> for the player of the current request, on every route that calls this helper
/// (the framework's purchase route and a game's own): above the budget it answers <c>RATE_LIMITED</c> (429, <c>retry_after_ms</c> at
/// most 30 000) before the store is called. Called outside a player's request, or with a registry the game built itself, nothing is
/// counted.
/// </para>
/// </summary>
public static class IapVerification
{
    /// <summary>The <c>retry_after_ms</c> of <c>STORE_UNAVAILABLE</c>.</summary>
    public const int StoreRetryAfterMs = 2000;

    /// <summary>Verifies <paramref name="receiptPayload"/> with the verifier of <paramref name="store"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="verifiers"/> is null.</exception>
    /// <exception cref="GameServerException"><c>BAD_REQUEST</c>, <c>RATE_LIMITED</c> or <c>STORE_UNAVAILABLE</c> (see the type's summary).</exception>
    public static Task<VerifiedPurchase> VerifyAsync(
        IStoreReceiptVerifiers verifiers,
        string store,
        string productId,
        string receiptPayload,
        CancellationToken cancellationToken) =>
        VerifyAsync(verifiers, verifiers as IStoreCallGate, store, productId, receiptPayload, cancellationToken);

    /// <summary>
    /// The public overload with the gate given: <paramref name="gate"/> is entered once, after the request checks and before the store
    /// call, only for a verifier that calls the store. The framework's purchase route passes the module's gate, so it is counted
    /// whatever registry the host registered.
    /// </summary>
    internal static async Task<VerifiedPurchase> VerifyAsync(
        IStoreReceiptVerifiers verifiers,
        IStoreCallGate? gate,
        string store,
        string productId,
        string receiptPayload,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(verifiers);
        if (string.IsNullOrEmpty(productId) || productId.Length > IapConfigRules.MaxProductIdLength || string.IsNullOrEmpty(receiptPayload))
        {
            throw new GameServerException(CoreErrorCodes.BadRequest, "product_id and receipt_payload are required.");
        }

        var verifier = verifiers.Find(store ?? string.Empty)
            ?? throw new GameServerException(CoreErrorCodes.BadRequest, $"Unknown store '{store}'.");
        if (verifier.CallsStore)
        {
            gate?.Enter();
        }

        try
        {
            return await verifier.VerifyAsync(productId, receiptPayload, cancellationToken).ConfigureAwait(false);
        }
        catch (StoreUnavailableException ex)
        {
            throw new GameServerException(IapErrors.StoreUnavailable, ex.Message, ex) { RetryAfterMs = StoreRetryAfterMs };
        }
    }
}
