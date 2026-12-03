#nullable enable
using System;
using System.Security.Cryptography;
using System.Text;
using GameServer.Modules.Iap.Protocol.V1;

namespace GameServer.Client
{
    /// <summary>
    /// Store purchase rules of the IAP module (slice 023). The server never acknowledges (Google) or finishes (Apple) a purchase:
    /// the game does it after the answer of <c>FrameworkRoutes.IapPurchase</c>, and only when the server kept the payment.
    /// </summary>
    public static class IapPurchases
    {
        /// <summary>Key of <c>ALREADY_GRANTED</c>'s details from the IAP purchase: who holds the claim (slice 023).</summary>
        public const string GrantedToDetail = "granted_to";

        /// <summary>An earlier purchase of this player holds the claim (a restore or a store re-delivery): acknowledge.</summary>
        public const string GrantedToThisPlayer = "this_player";

        /// <summary>Another account holds the claim: acknowledge, and show the support path (the goods are on that account).</summary>
        public const string GrantedToOtherPlayer = "other_player";

        private const string AccountHashPrefix = "gameserver.iap.account:";
        private const int UuidBytes = 16;
        private const int VersionByte = 6;
        private const int VariantByte = 8;

        /// <summary>
        /// The store account token of <paramref name="playerId"/> (slice 023): pass it when starting the purchase (Google Play Billing
        /// <c>SetObfuscatedAccountId</c>, Apple <c>appAccountToken</c>) so a server with <c>Iap:AccountBinding=IfPresent</c> refuses the
        /// purchase for any other account. Same derivation as the server's <c>IapAccountToken.For</c>: the first 16 bytes of SHA-256 over
        /// UTF-8 <c>"gameserver.iap.account:" + playerId</c>, version nibble 8, RFC 4122 variant, lowercase UUID text.
        /// </summary>
        /// <exception cref="ArgumentException"><paramref name="playerId"/> is null, empty or white space.</exception>
        public static string AccountToken(string playerId)
        {
            if (string.IsNullOrWhiteSpace(playerId))
            {
                throw new ArgumentException("The player id is required.", nameof(playerId));
            }

            byte[] hash;
            using (var sha256 = SHA256.Create())
            {
                hash = sha256.ComputeHash(Encoding.UTF8.GetBytes(AccountHashPrefix + playerId));
            }

            hash[VersionByte] = (byte)(0x80 | (hash[VersionByte] & 0x0F));
            hash[VariantByte] = (byte)(0x80 | (hash[VariantByte] & 0x3F));
            var text = new StringBuilder(36);
            for (var i = 0; i < UuidBytes; i++)
            {
                if (i == 4 || i == 6 || i == 8 || i == 10)
                {
                    text.Append('-');
                }

                text.Append(hash[i].ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            }

            return text.ToString();
        }

        /// <summary>
        /// <c>details["granted_to"]</c> of an <see cref="ErrorCodes.AlreadyGranted"/> answer (<see cref="GrantedToThisPlayer"/> or
        /// <see cref="GrantedToOtherPlayer"/>), or null when the server did not say (another answer, or an owner it cannot tell).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="result"/> is null.</exception>
        public static string? GrantedTo(CommandResult<IapPurchaseResult> result)
        {
            if (result == null)
            {
                throw new ArgumentNullException(nameof(result));
            }

            return result.Code == ErrorCodes.AlreadyGranted && result.Response.Details.TryGetValue(GrantedToDetail, out var owner) ? owner : null;
        }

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
