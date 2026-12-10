using System.Net;
using Couchbase;
using Couchbase.Core.Exceptions;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// T055 M1 without a cluster: the provisioner's cluster-manager calls (scope listing included) retry a 503 with capped exponential
/// backoff and nothing else. The catalog read (<c>system:indexes</c>) retries a transient read failure, within its budget.
/// </summary>
public sealed class CouchbaseManagementRetryTests
{
    private static readonly TimeSpan FastBackoff = TimeSpan.FromMilliseconds(1);

    private static readonly TimeSpan LongBudget = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(60);

    private static CouchbaseException Management(HttpStatusCode status) => new(new ManagementErrorContext { HttpStatus = status });

    [Fact]
    public async Task A_503_is_retried_until_the_call_succeeds()
    {
        var calls = 0;

        var result = await CouchbaseManagementRetry.RunAsync(
            () => ++calls < 3 ? throw Management(HttpStatusCode.ServiceUnavailable) : Task.FromResult("scopes"),
            NullLogger.Instance,
            CancellationToken.None,
            FastBackoff);

        result.ShouldBe("scopes");
        calls.ShouldBe(3);
    }

    [Fact]
    public async Task A_lasting_503_fails_after_the_last_attempt_with_the_original_exception()
    {
        var calls = 0;

        var ex = await Should.ThrowAsync<CouchbaseException>(() => CouchbaseManagementRetry.RunAsync<string>(
            () =>
            {
                calls++;
                throw Management(HttpStatusCode.ServiceUnavailable);
            },
            NullLogger.Instance,
            CancellationToken.None,
            FastBackoff));

        calls.ShouldBe(CouchbaseManagementRetry.Attempts);
        CouchbaseManagementRetry.IsServiceUnavailable(ex).ShouldBeTrue();
    }

    [Fact]
    public async Task Other_errors_are_not_retried()
    {
        var forbidden = 0;
        var other = 0;

        await Should.ThrowAsync<CouchbaseException>(() => CouchbaseManagementRetry.RunAsync<string>(
            () =>
            {
                forbidden++;
                throw Management(HttpStatusCode.Forbidden);
            },
            NullLogger.Instance,
            CancellationToken.None,
            FastBackoff));
        await Should.ThrowAsync<InvalidOperationException>(() => CouchbaseManagementRetry.RunAsync<string>(
            () =>
            {
                other++;
                throw new InvalidOperationException("not a management error");
            },
            NullLogger.Instance,
            CancellationToken.None,
            FastBackoff));

        forbidden.ShouldBe(1);
        other.ShouldBe(1);
    }

    [Fact]
    public void The_backoff_doubles_from_500_ms_and_is_capped_at_5_s()
    {
        var initial = CouchbaseManagementRetry.InitialBackoff;

        Enumerable.Range(1, CouchbaseManagementRetry.Attempts - 1)
            .Select(attempt => CouchbaseManagementRetry.Backoff(attempt, initial).TotalMilliseconds)
            .ShouldBe([500, 1000, 2000, 4000, 5000, 5000, 5000]);
    }

    /// <summary>The catalog read of the provisioner: a busy query service times the read out, the next attempt answers.</summary>
    [Fact]
    public async Task A_read_that_times_out_is_retried_until_it_answers()
    {
        var timeouts = new List<TimeSpan>();

        var result = await CouchbaseManagementRetry.RunReadAsync(
            timeout =>
            {
                timeouts.Add(timeout);
                return timeouts.Count < 3 ? throw new UnambiguousTimeoutException("The request has timed out.") : Task.FromResult("catalog");
            },
            LongBudget,
            AttemptTimeout,
            NullLogger.Instance,
            CancellationToken.None,
            FastBackoff);

        result.ShouldBe("catalog");
        timeouts.ShouldBe([AttemptTimeout, AttemptTimeout, AttemptTimeout]);
    }

    [Fact]
    public async Task A_read_that_keeps_timing_out_fails_after_the_last_attempt_with_the_original_exception()
    {
        var calls = 0;

        await Should.ThrowAsync<UnambiguousTimeoutException>(() => CouchbaseManagementRetry.RunReadAsync<string>(
            _ =>
            {
                calls++;
                throw new UnambiguousTimeoutException("The request has timed out.");
            },
            LongBudget,
            AttemptTimeout,
            NullLogger.Instance,
            CancellationToken.None,
            FastBackoff));

        calls.ShouldBe(CouchbaseManagementRetry.Attempts);
    }

    /// <summary>Wrong credentials or a statement error do not pass on their own: retrying them would only delay the failure.</summary>
    [Fact]
    public async Task A_read_failure_that_is_not_transient_is_not_retried()
    {
        var authentication = 0;
        var other = 0;

        await Should.ThrowAsync<AuthenticationFailureException>(() => CouchbaseManagementRetry.RunReadAsync<string>(
            _ =>
            {
                authentication++;
                throw new AuthenticationFailureException("Wrong credentials.");
            },
            LongBudget,
            AttemptTimeout,
            NullLogger.Instance,
            CancellationToken.None,
            FastBackoff));
        await Should.ThrowAsync<ParsingFailureException>(() => CouchbaseManagementRetry.RunReadAsync<string>(
            _ =>
            {
                other++;
                throw new ParsingFailureException("syntax error");
            },
            LongBudget,
            AttemptTimeout,
            NullLogger.Instance,
            CancellationToken.None,
            FastBackoff));

        authentication.ShouldBe(1);
        other.ShouldBe(1);
    }

    /// <summary>Cancellation stops the read at once, whatever exception the SDK reports it with.</summary>
    [Fact]
    public async Task A_read_is_not_retried_after_the_callers_token_was_cancelled()
    {
        using var cancellation = new CancellationTokenSource();
        var calls = 0;

        await Should.ThrowAsync<UnambiguousTimeoutException>(() => CouchbaseManagementRetry.RunReadAsync<string>(
            _ =>
            {
                calls++;
                cancellation.Cancel();
                throw new UnambiguousTimeoutException("The request has timed out.");
            },
            LongBudget,
            AttemptTimeout,
            NullLogger.Instance,
            cancellation.Token,
            FastBackoff));

        calls.ShouldBe(1);
    }

    /// <summary>The startup path has no outer timeout: a retry whose backoff would end after the budget does not start.</summary>
    [Fact]
    public async Task A_read_is_not_retried_past_its_budget()
    {
        var calls = 0;

        await Should.ThrowAsync<UnambiguousTimeoutException>(() => CouchbaseManagementRetry.RunReadAsync<string>(
            _ =>
            {
                calls++;
                throw new UnambiguousTimeoutException("The request has timed out.");
            },
            budget: TimeSpan.FromMilliseconds(100),
            AttemptTimeout,
            NullLogger.Instance,
            CancellationToken.None,
            initialBackoff: TimeSpan.FromSeconds(1)));

        calls.ShouldBe(1);
    }

    [Fact]
    public void An_attempt_gets_its_timeout_or_what_is_left_of_the_budget_and_never_under_the_minimum()
    {
        var minimum = CouchbaseManagementRetry.MinReadAttemptTimeout;

        CouchbaseManagementRetry.ReadAttemptTimeout(TimeSpan.FromSeconds(600), AttemptTimeout).ShouldBe(AttemptTimeout);
        CouchbaseManagementRetry.ReadAttemptTimeout(TimeSpan.FromSeconds(12), AttemptTimeout).ShouldBe(TimeSpan.FromSeconds(12));
        CouchbaseManagementRetry.ReadAttemptTimeout(TimeSpan.FromMilliseconds(10), AttemptTimeout).ShouldBe(minimum);
        CouchbaseManagementRetry.ReadAttemptTimeout(TimeSpan.FromSeconds(-2), AttemptTimeout).ShouldBe(minimum);
    }
}
