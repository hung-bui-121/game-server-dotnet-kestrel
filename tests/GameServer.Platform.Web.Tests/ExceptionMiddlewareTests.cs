using System.Net;
using GameServer.Actors;
using GameServer.Errors;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Web.Middleware;
using GameServer.Platform.Web.Routing;
using GameServer.Routing;
using GameServer.Tests.Shared;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 016 T036 (FR-026, research R5 "Middleware", Planning note 7): a reported read failure gets its typed envelope from the
/// error middleware but no second log line; any other 5xx code is still logged once. Slice 028 T050 (FR-081): a failure asking for a new
/// request id gains <c>retry=new_request</c> merged with its own details; review r1 m1 (FR-080): a failure about another player gains
/// <c>subject=target</c> the same way.
/// </summary>
public sealed class ExceptionMiddlewareTests
{
    private static readonly RouteDeclaration Marked = RouteDeclaration.Post("test.marked", "/api/v1/test/marked", SecurityProfile.Player);
    private static readonly RouteDeclaration Unmarked = RouteDeclaration.Post("test.unmarked", "/api/v1/test/unmarked", SecurityProfile.Player);
    private static readonly RouteDeclaration NewRequest = RouteDeclaration.Post("test.new_request", "/api/v1/test/new-request", SecurityProfile.Player);
    private static readonly RouteDeclaration NewRequestBare = RouteDeclaration.Post("test.new_request_bare", "/api/v1/test/new-request-bare", SecurityProfile.Player);
    private static readonly RouteDeclaration Target = RouteDeclaration.Post("test.target", "/api/v1/test/target", SecurityProfile.Player);
    private static readonly RouteDeclaration TargetBoth = RouteDeclaration.Post("test.target_both", "/api/v1/test/target-both", SecurityProfile.Player);

    private static readonly string MiddlewareCategory = typeof(ExceptionMiddleware).FullName!;

    [Fact]
    public async Task A_marked_read_failure_gets_the_typed_envelope_and_no_middleware_line()
    {
        await using var host = await StartAsync();

        var response = await host.PlayerClient("p1").PostAsync(Marked.Template, null);

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        response.Headers.RetryAfter!.Delta.ShouldBe(TimeSpan.FromSeconds(1));
        var error = await response.ReadErrorAsync();
        error.Code.ShouldBe("AGGREGATE_VERSION_AHEAD");
        error.Retryable.ShouldBeTrue();
        error.RetryAfterMs.ShouldBe(1000);
        error.Details.ShouldBe(new Dictionary<string, string> { ["aggregate"] = "wallet" });
        host.LogEntries.Lines(MiddlewareCategory).ShouldBeEmpty();
        host.LogEntries.ShouldNotContain(e => e.Message == "Unhandled exception.");
    }

    [Fact]
    public async Task An_unmarked_5xx_game_server_exception_is_still_logged_once()
    {
        await using var host = await StartAsync();

        var response = await host.PlayerClient("p1").PostAsync(Unmarked.Template, null);

        response.StatusCode.ShouldBe(HttpStatusCode.InternalServerError);
        (await response.ReadErrorAsync()).Code.ShouldBe("AGGREGATE_UNREADABLE");
        var line = host.LogEntries.Where(e => e.Category == MiddlewareCategory).ShouldHaveSingleItem();
        line.Level.ShouldBe(LogLevel.Error);
        line.Message.ShouldBe("Request failed with AGGREGATE_UNREADABLE: not a reported read failure");
    }

    [Fact]
    public async Task A_new_request_id_failure_merges_retry_new_request_into_its_details_and_others_stay_as_they_are()
    {
        await using var host = await StartAsync();

        var withDetails = await (await host.PlayerClient("p1").PostAsync(NewRequest.Template, null)).ReadErrorAsync();
        var bare = await (await host.PlayerClient("p1").PostAsync(NewRequestBare.Template, null)).ReadErrorAsync();
        var other = await (await host.PlayerClient("p1").PostAsync(Marked.Template, null)).ReadErrorAsync();

        withDetails.Details.ShouldBe(new Dictionary<string, string> { ["provider"] = "pgs", [ErrorDetails.Retry] = ErrorDetails.RetryNewRequest });
        bare.Details.ShouldBe(new Dictionary<string, string> { [ErrorDetails.Retry] = ErrorDetails.RetryNewRequest });
        other.Details.ShouldBe(new Dictionary<string, string> { ["aggregate"] = "wallet" });
    }

    [Fact]
    public async Task A_failure_about_the_target_player_merges_subject_target_into_its_details()
    {
        await using var host = await StartAsync();

        var target = await host.PlayerClient("p1").PostAsync(Target.Template, null);
        var both = await (await host.PlayerClient("p1").PostAsync(TargetBoth.Template, null)).ReadErrorAsync();

        target.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        var error = await target.ReadErrorAsync();
        error.Code.ShouldBe("ACCOUNT_SUSPENDED");
        error.Details.ShouldBe(new Dictionary<string, string> { ["until"] = "never", [ErrorDetails.Subject] = ErrorDetails.SubjectTarget });
        both.Details.ShouldBe(new Dictionary<string, string>
        {
            [ErrorDetails.Retry] = ErrorDetails.RetryNewRequest,
            [ErrorDetails.Subject] = ErrorDetails.SubjectTarget,
        });
    }

    private static Task<TestHost> StartAsync() =>
        SampleTestHost.StartAsync(
            modules: SampleTestHost.WithRoutes(Marked, Unmarked, NewRequest, NewRequestBare, Target, TargetBoth),
            beforeUseGameServer: app =>
            {
                app.MapDeclared(Marked, (Func<IResult>)(() =>
                    throw new AggregateReadFailure("wallet", "p1", AggregateReadFailureReason.VersionAhead, string.Empty, 3, 2).ToException())).AsPlayerEndpoint();
                app.MapDeclared(Unmarked, (Func<IResult>)(() =>
                    throw new GameServerException(CoreErrorCodes.AggregateUnreadable, "not a reported read failure"))).AsPlayerEndpoint();
                app.MapDeclared(NewRequest, (Func<IResult>)(() => throw new GameServerException(CoreErrorCodes.BadRequest)
                {
                    Details = new Dictionary<string, string> { ["provider"] = "pgs" },
                    RetryWithNewRequestId = true,
                })).AsPlayerEndpoint();
                app.MapDeclared(NewRequestBare, (Func<IResult>)(() =>
                    throw new GameServerException(CoreErrorCodes.BadRequest) { RetryWithNewRequestId = true })).AsPlayerEndpoint();
                app.MapDeclared(Target, (Func<IResult>)(() => throw new GameServerException(CoreErrorCodes.AccountSuspended)
                {
                    Details = new Dictionary<string, string> { ["until"] = "never" },
                    AboutTarget = true,
                })).AsPlayerEndpoint();
                app.MapDeclared(TargetBoth, (Func<IResult>)(() =>
                    throw new GameServerException(CoreErrorCodes.BadRequest) { RetryWithNewRequestId = true, AboutTarget = true })).AsPlayerEndpoint();
            });
}
