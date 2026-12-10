namespace GameServer.Modules.Iap;

/// <summary>
/// Store verifier for Development and CI (IAP-01: "CI dùng verifier giả"). Payload conventions:
/// <c>valid:{reference}</c> → valid purchase with that external reference (order <c>GPA.{reference}</c>);
/// <c>noorder:{reference}</c> → valid purchase without an order id (exercises the Google <c>google:h:</c> transaction id);
/// <c>bound:{accountToken}:{reference}</c> → valid purchase whose store account token is <c>{accountToken}</c> (slice 023 FR-054);
/// <c>unavailable</c> → transient store failure; anything else → invalid receipt. Every valid result is a test purchase
/// (<see cref="VerifiedPurchase.IsTest"/> true) without a store purchase time. Only the module builds it (internal constructor, slice
/// 023 FR-023), and only where <see cref="IapOptions.AllowsFakeVerifier"/>; a game reaches it through <see cref="IStoreReceiptVerifiers"/>.
/// </summary>
public sealed class FakeStoreReceiptVerifier : IStoreReceiptVerifier
{
    public const string ValidPrefix = "valid:";
    public const string NoOrderPrefix = "noorder:";
    public const string BoundPrefix = "bound:";
    public const string UnavailablePayload = "unavailable";

    internal FakeStoreReceiptVerifier(string store)
    {
        Store = store;
    }

    public string Store { get; }

    /// <summary>False: the fake reads the payload only, so there is no quota to protect (and tests fire many purchases).</summary>
    public bool CallsStore => false;

    public Task<VerifiedPurchase> VerifyAsync(string productId, string receiptPayload, CancellationToken cancellationToken)
    {
        if (receiptPayload == UnavailablePayload)
        {
            throw new StoreUnavailableException("Fake store unavailable.");
        }

        if (receiptPayload.StartsWith(ValidPrefix, StringComparison.Ordinal) && receiptPayload.Length > ValidPrefix.Length)
        {
            var reference = receiptPayload[ValidPrefix.Length..];
            return Task.FromResult(new VerifiedPurchase(true, Store, productId, reference, "GPA." + reference, null) { IsTest = true });
        }

        if (receiptPayload.StartsWith(NoOrderPrefix, StringComparison.Ordinal) && receiptPayload.Length > NoOrderPrefix.Length)
        {
            var reference = receiptPayload[NoOrderPrefix.Length..];
            return Task.FromResult(new VerifiedPurchase(true, Store, productId, reference, null, null) { IsTest = true });
        }

        if (receiptPayload.StartsWith(BoundPrefix, StringComparison.Ordinal)
            && receiptPayload[BoundPrefix.Length..].Split(':', 2) is [{ Length: > 0 } token, { Length: > 0 } boundReference])
        {
            return Task.FromResult(
                new VerifiedPurchase(true, Store, productId, boundReference, "GPA." + boundReference, null) { IsTest = true, AccountToken = token });
        }

        return Task.FromResult(VerifiedPurchase.Invalid(Store, productId, "fake: invalid payload"));
    }
}
