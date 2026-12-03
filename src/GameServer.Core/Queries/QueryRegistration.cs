namespace GameServer.Queries;

/// <summary>Binds a <see cref="QueryDescriptor"/> to its request/result types and handler type (slice 020).</summary>
public abstract class QueryRegistration
{
    protected QueryRegistration(QueryDescriptor descriptor, Type requestType, Type resultType, Type handlerType)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        Descriptor = descriptor;
        RequestType = requestType;
        ResultType = resultType;
        HandlerType = handlerType;
    }

    public QueryDescriptor Descriptor { get; }

    public Type RequestType { get; }

    public Type ResultType { get; }

    /// <summary>Handler type, activated from DI per call.</summary>
    public Type HandlerType { get; }

    public abstract ValueTask<IQueryOutcome> InvokeAsync(object handler, IQueryContext context, object request, CancellationToken cancellationToken);
}

/// <summary>Typed registration.</summary>
public sealed class QueryRegistration<TRequest, TResult> : QueryRegistration
{
    public QueryRegistration(QueryDescriptor descriptor, Type handlerType)
        : base(descriptor, typeof(TRequest), typeof(TResult), handlerType)
    {
        if (!typeof(IQueryHandler<TRequest, TResult>).IsAssignableFrom(handlerType))
        {
            throw new ArgumentException(
                $"{handlerType} does not implement IQueryHandler<{typeof(TRequest).Name}, {typeof(TResult).Name}>.",
                nameof(handlerType));
        }
    }

    public override async ValueTask<IQueryOutcome> InvokeAsync(object handler, IQueryContext context, object request, CancellationToken cancellationToken)
    {
        var typed = (IQueryHandler<TRequest, TResult>)handler;
        return await typed.HandleAsync(context, (TRequest)request, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>Fluent entry point: <c>Query.Define&lt;TReq, TRes&gt;(descriptor).HandledBy&lt;THandler&gt;()</c>.</summary>
public static class Query
{
    public static QueryDefinition<TRequest, TResult> Define<TRequest, TResult>(QueryDescriptor descriptor) => new(descriptor);
}

public readonly struct QueryDefinition<TRequest, TResult>(QueryDescriptor descriptor)
{
    public QueryRegistration<TRequest, TResult> HandledBy<THandler>()
        where THandler : IQueryHandler<TRequest, TResult> =>
        new(descriptor, typeof(THandler));
}
