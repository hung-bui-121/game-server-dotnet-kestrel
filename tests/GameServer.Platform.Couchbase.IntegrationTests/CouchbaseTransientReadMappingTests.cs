using Couchbase;
using Couchbase.Core.Exceptions;
using Couchbase.Core.Exceptions.KeyValue;
using Couchbase.Core.Retry;
using Shouldly;
using CbTimeoutException = Couchbase.Core.Exceptions.TimeoutException;

namespace GameServer.Platform.Couchbase.IntegrationTests;

/// <summary>
/// Which SDK failures of a key-value read the store reports as a transient read (<c>TransientStoreException</c>, answered the retryable
/// <c>REQUEST_TIMEOUT</c>): timeouts, a temporary failure and a request the SDK cancelled — unless the caller's own token is cancelled.
/// Needs no server: the SDK exceptions are constructed here, so this runs in every suite, also without Couchbase.
/// </summary>
public sealed class CouchbaseTransientReadMappingTests
{
    public static TheoryData<Exception> Transient =>
    [
        new UnambiguousTimeoutException("The operation timed out."),
        new AmbiguousTimeoutException("The operation timed out."),
        new CbTimeoutException("The operation timed out."),
        new TemporaryFailureException("The server is busy."),
        new RequestCanceledException("The request was cancelled."),
    ];

    public static TheoryData<Exception> NotTransient =>
    [
        new DocumentNotFoundException(),
        new CasMismatchException(),
        new AuthenticationFailureException("Wrong credentials."),
        new CouchbaseException("Anything else of the SDK."),
        new System.TimeoutException("Not the SDK's timeout."),
        new OperationCanceledException(),
        new InvalidOperationException("A bug."),
        UnknownCollection(RetryReason.CollectionNotFound),
        UnknownCollection(RetryReason.ScopeNotFound),
    ];

    [Theory]
    [MemberData(nameof(Transient))]
    public void A_timeout_a_temporary_failure_and_a_cancelled_request_are_transient(Exception exception)
    {
        CouchbaseErrors.IsTransient(exception).ShouldBeTrue();
        CouchbaseErrors.IsTransientRead(exception, CancellationToken.None).ShouldBeTrue();
    }

    [Theory]
    [MemberData(nameof(NotTransient))]
    public void Any_other_failure_and_a_timeout_on_an_unknown_collection_are_not_transient(Exception exception)
    {
        CouchbaseErrors.IsTransient(exception).ShouldBeFalse();
        CouchbaseErrors.IsTransientRead(exception, CancellationToken.None).ShouldBeFalse();
    }

    [Theory]
    [MemberData(nameof(Transient))]
    public void A_failure_after_the_callers_token_was_cancelled_is_not_wrapped(Exception exception)
    {
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        CouchbaseErrors.IsTransientRead(exception, cancelled.Token).ShouldBeFalse("a client that went away is not a store failure");
    }

    /// <summary>
    /// A failed transaction is marked transient (<c>TransactionFailedException.IsTransient</c>) when a transient failure is anywhere in
    /// its chain, and only then: the read-only re-read of split aggregates answers the retryable code for these and <c>INTERNAL</c> for
    /// the rest.
    /// </summary>
    [Fact]
    public void A_chain_is_transient_only_when_it_holds_a_transient_failure()
    {
        CouchbaseErrors.ContainsTransient(new InvalidOperationException("outer", new CouchbaseException("mid", new TemporaryFailureException("busy")))).ShouldBeTrue();
        CouchbaseErrors.ContainsTransient(new UnambiguousTimeoutException("The operation timed out.")).ShouldBeTrue();
        CouchbaseErrors.ContainsTransient(new InvalidOperationException("outer", new AuthenticationFailureException("Wrong credentials."))).ShouldBeFalse();
        CouchbaseErrors.ContainsTransient(new InvalidOperationException("outer", UnknownCollection(RetryReason.CollectionNotFound))).ShouldBeFalse();
    }

    /// <summary>The form an unknown collection or scope takes on SDK 3.10 (<c>CouchbaseCollectionProbe</c>): a provisioning fault.</summary>
    private static UnambiguousTimeoutException UnknownCollection(RetryReason reason)
    {
        // The SDK fills RetryReasons through an internal setter.
        var context = new KeyValueErrorContext();
        typeof(KeyValueErrorContext).GetProperty(nameof(KeyValueErrorContext.RetryReasons))!.SetValue(context, new List<RetryReason> { reason });
        context.RetryReasons.ShouldBe([reason]);
        return new UnambiguousTimeoutException("The operation timed out.") { Context = context };
    }
}
