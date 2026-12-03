#nullable enable
using System;
using GameServer.Modules.Iap.Protocol.V1;

namespace GameServer.Client
{
    /// <summary>
    /// Store purchase rules of the IAP module (slice 023). The server never acknowledges (Google) or finishes (Apple) a purchase:
    /// the game does it after the answer of <c>FrameworkRoutes.IapPurchase</c>, and only when the server kept the payment.
    /// </summary>
    public static class IapPurchases
    {
        /// <summary>
        /// True when the game should acknowledge / finish the store purchase it sent: the server committed the purchase (<c>OK</c>, or
        /// <see cref="ErrorCodes.PurchaseParked"/>: paid and kept until its goods fit), or answered <see cref="ErrorCodes.AlreadyGranted"/>
        /// (the claim was kept earlier). False for every rejection (<c>INVALID_RECEIPT</c>, <see cref="ErrorCodes.ProductNotConfigured"/>,
        /// <c>QUANTITY_LIMIT_EXCEEDED</c>, …): the store presents an unacknowledged purchase again (Google refunds it after 3 days).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="result"/> is null.</exception>
        public static bool ShouldAcknowledge(CommandResult<IapPurchaseResult> result)
        {
            if (result == null)
            {
                throw new ArgumentNullException(nameof(result));
            }

            return result.Committed || result.Code == ErrorCodes.AlreadyGranted;
        }

        /// <summary>
        /// Always false: a thrown error (<c>STORE_UNAVAILABLE</c>, <c>NETWORK_ERROR</c>, <c>INTERNAL</c>, …) never says the server kept the
        /// payment. Keep the purchase unacknowledged and resend it with the same request id (the pending command), or let the store
        /// present it again.
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="exception"/> is null.</exception>
        public static bool ShouldAcknowledge(GameServerException exception)
        {
            if (exception == null)
            {
                throw new ArgumentNullException(nameof(exception));
            }

            return false;
        }
    }
}
