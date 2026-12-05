#nullable enable
using System;

namespace GameServer.Client
{
    /// <summary>The identity take-over flow of slice 028: link → IDENTITY_CONFLICT → summary → take-over.</summary>
    public static class LinkConflicts
    {
        /// <summary>Key of IDENTITY_CONFLICT's details holding the conflict ticket.</summary>
        public const string TicketDetail = "conflict_ticket";

        /// <summary>
        /// The conflict ticket of an IDENTITY_CONFLICT from <c>LinkProviderAsync</c>, to pass to <c>GetLinkConflictAsync</c> and
        /// <c>TakeOverLinkAsync</c>; null for any other error, or when the server could not issue one (an older server, or the holder
        /// could not be read: link again).
        /// </summary>
        /// <exception cref="ArgumentNullException"><paramref name="error"/> is null.</exception>
        public static string? TicketOf(GameServerError error)
        {
            if (error == null)
            {
                throw new ArgumentNullException(nameof(error));
            }

            return error.Code == ErrorCodes.IdentityConflict && error.Details.TryGetValue(TicketDetail, out var ticket) && !string.IsNullOrEmpty(ticket)
                ? ticket
                : null;
        }
    }
}
