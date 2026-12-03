using System.Security.Claims;
using System.Text.Encodings.Web;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Web.Auth;
using GameServer.Time;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GameServer.Modules.Identity;

/// <summary>
/// Player scheme <c>PlayerBearer</c> (SEC-02, IDN-09, IDN-10): <c>Authorization: Bearer</c> → session → profile checks in
/// the order deleted → suspended → replaced (epoch); unknown, malformed (every pre-019 token) or expired token →
/// UNAUTHENTICATED; a token this deployment issued that the player's current session no longer holds (any older login, the loser
/// of concurrent logins) → SESSION_REPLACED (FR-041, review r2 M1), a forged one → UNAUTHENTICATED (review r1 M3: no presence
/// oracle). A session whose profile document
/// is missing belongs to a purged account: ACCOUNT_DELETED without details (research R9, D9). A profile that cannot be read fails
/// with its typed code (<c>AGGREGATE_VERSION_AHEAD</c> / <c>AGGREGATE_UNREADABLE</c>, details <c>aggregate</c>; FG-029).
/// </summary>
public sealed class PlayerBearerAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    SessionService sessions,
    ProfileCache profiles,
    IClock clock,
    IdentityMetrics metrics,
    LoginAnalytics analytics) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "PlayerBearer";
    public const string SessionClaim = "gs:session";
    private const string Prefix = "Bearer ";

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Request.Headers.Authorization.ToString();
        if (!header.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var token = header[Prefix.Length..].Trim();
        if (token.Length is 0 or > 128)
        {
            return Fail(CoreErrorCodes.Unauthenticated);
        }

        var validation = await sessions.ValidateAsync(token, Context.RequestAborted);
        if (validation.Status == SessionStatus.Replaced)
        {
            // A later login overwrote the player's session (FR-041). Answered before the profile checks: the token's secret did
            // not match, so nothing about the account (ban details, deletion date) is disclosed to its holder.
            metrics.SessionReplaced();
            return Fail(CoreErrorCodes.SessionReplaced);
        }

        if (validation.Session is not { } session)
        {
            return Fail(CoreErrorCodes.Unauthenticated);
        }

        ProfileState? profile;
        try
        {
            profile = await profiles.GetAsync(session.PlayerId, Context.RequestAborted);
        }
        catch (GameServerException ex) when (AggregateReadFailure.TryGet(ex, out var failure))
        {
            // A broken profile (FG-029): the scheme may run before the pipeline on a single-scheme host (VERIFY V5), so the typed
            // code travels as an authentication failure; the envelope gets the retry delay of a retryable code from the writer.
            return Fail(failure.Code, ex.Details);
        }

        if (profile is null)
        {
            return Fail(CoreErrorCodes.AccountDeleted);
        }

        if (AccountChecks.CheckAccess(profile, clock.UtcNow) is { } denial)
        {
            return Fail(denial.Code, denial.Details);
        }

        if (session.Epoch < profile.SessionEpoch)
        {
            metrics.SessionReplaced();
            return Fail(CoreErrorCodes.SessionReplaced);
        }

        await sessions.TouchIfDueAsync(session, Context.RequestAborted);

        // Every check passed: the first such request of the local day is a resume (FR-017; counted even if refused later, SD8).
        analytics.Authenticated(session.PlayerId);

        var identity = new ClaimsIdentity(
            [
                new Claim(ActorClaims.ActorType, ActorClaims.PlayerType),
                new Claim(ActorClaims.ActorId, session.PlayerId),
                new Claim(SessionClaim, session.TokenHash),
            ],
            SchemeName);
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    private AuthenticateResult Fail(ErrorCode code, IReadOnlyDictionary<string, string>? details = null)
    {
        AuthenticationFailures.Report(Context, code, details);
        return AuthenticateResult.Fail(code.Name);
    }
}
