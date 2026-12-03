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
/// Receipt verification with the answers of <c>POST /api/v1/iap/purchase</c> (slice 023 FR-024): <c>BAD_REQUEST</c> for a missing or
/// too long product id, an empty payload or an unknown store; <c>STORE_UNAVAILABLE</c> (503, retryable, <c>retry_after_ms</c>
/// <see cref="StoreRetryAfterMs"/>) when the store cannot answer. Call it <b>only before the runner</b> (in the <c>toDomainAsync</c> of
/// <c>MapPlayerCommand</c>): the SDK reads <c>STORE_UNAVAILABLE</c> as "nothing committed" (slice 022), which holds only because no
/// transaction has started.
/// </summary>
public static class IapVerification
{
    /// <summary>The <c>retry_after_ms</c> of <c>STORE_UNAVAILABLE</c>.</summary>
    public const int StoreRetryAfterMs = 2000;

    /// <summary>Verifies <paramref name="receiptPayload"/> with the verifier of <paramref name="store"/>.</summary>
    /// <exception cref="ArgumentNullException"><paramref name="verifiers"/> is null.</exception>
    /// <exception cref="GameServerException"><c>BAD_REQUEST</c> or <c>STORE_UNAVAILABLE</c> (see the type's summary).</exception>
    public static async Task<VerifiedPurchase> VerifyAsync(
        IStoreReceiptVerifiers verifiers,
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
