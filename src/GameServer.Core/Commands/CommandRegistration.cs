using GameServer.Config;

namespace GameServer.Commands;

/// <summary>Binds a <see cref="CommandDescriptor"/> to its request/result types and handler type.</summary>
public abstract class CommandRegistration
{
    protected CommandRegistration(CommandDescriptor descriptor, Type requestType, Type resultType, Type handlerType)
        : this(descriptor, requestType, resultType, handlerType, scopeResolverType: null)
    {
    }

    /// <param name="descriptor">The command's bound (slice 024): the scope of a request is the bound or the narrower set of its scope resolver.</param>
    /// <param name="requestType">Request type.</param>
    /// <param name="resultType">Result type.</param>
    /// <param name="handlerType">Handler type.</param>
    /// <param name="scopeResolverType">The <c>ICommandScopeResolver&lt;TRequest&gt;</c> of a scoped command; null runs every request on the bound.</param>
    protected CommandRegistration(CommandDescriptor descriptor, Type requestType, Type resultType, Type handlerType, Type? scopeResolverType)
        : this(descriptor, requestType, resultType, handlerType, scopeResolverType, counterpartyResolverType: null)
    {
    }

    /// <param name="descriptor">The command's bound.</param>
    /// <param name="requestType">Request type.</param>
    /// <param name="resultType">Result type.</param>
    /// <param name="handlerType">Handler type.</param>
    /// <param name="scopeResolverType">The scope resolver of a scoped command; null runs every request on the bound.</param>
    /// <param name="counterpartyResolverType">
    /// The <c>ICounterpartyResolver&lt;TRequest&gt;</c> of a command with a counterparty (slice 028); null = no counterparty.
    /// </param>
    protected CommandRegistration(
        CommandDescriptor descriptor,
        Type requestType,
        Type resultType,
        Type handlerType,
        Type? scopeResolverType,
        Type? counterpartyResolverType)
    {
        Descriptor = descriptor;
        RequestType = requestType;
        ResultType = resultType;
        HandlerType = handlerType;
        ScopeResolverType = scopeResolverType;
        CounterpartyResolverType = counterpartyResolverType;
    }

    /// <summary>The command's bound: every aggregate a request may load or write (slice 024).</summary>
    public CommandDescriptor Descriptor { get; }

    public Type RequestType { get; }

    public Type ResultType { get; }

    /// <summary>Handler type, activated from DI per execution.</summary>
    public Type HandlerType { get; }

    /// <summary>
    /// The <see cref="ICommandScopeResolver{TRequest}"/> that narrows <see cref="Descriptor"/> per request (slice 024, D1-a), created from
    /// DI once per execution; null for an unscoped command (every request runs on <see cref="Descriptor"/>). Startup refuses a type that
    /// does not resolve scopes for <see cref="RequestType"/>.
    /// </summary>
    public Type? ScopeResolverType { get; }

    /// <summary>
    /// The <see cref="ICounterpartyResolver{TRequest}"/> that names the counterparty of each request (slice 028, FG-047 a), created from DI once
    /// per execution; null for a command without a counterparty. Startup refuses a type that does not resolve counterparties for
    /// <see cref="RequestType"/>, and a command whose <see cref="CommandDescriptor.CounterpartyTouches"/> and resolver are not both set.
    /// </summary>
    public Type? CounterpartyResolverType { get; }

    public abstract ValueTask<ICommandOutcome> InvokeAsync(object handler, object request, ICommandContext context);

    /// <summary>
    /// Calls <paramref name="scopeResolver"/> (an instance of <see cref="ScopeResolverType"/>) for <paramref name="request"/>. The base
    /// registration knows no request type and throws <see cref="NotSupportedException"/>.
    /// </summary>
    public virtual CommandScope ResolveScope(object scopeResolver, object request, IGameConfig config) =>
        throw new NotSupportedException($"{GetType().Name} of '{Descriptor.Operation}' cannot resolve a command scope.");

    /// <summary>
    /// Calls <paramref name="counterpartyResolver"/> (an instance of <see cref="CounterpartyResolverType"/>) for <paramref name="request"/>.
    /// The base registration knows no request type and throws <see cref="NotSupportedException"/>.
    /// </summary>
    public virtual string? ResolveCounterparty(object counterpartyResolver, object request) =>
        throw new NotSupportedException($"{GetType().Name} of '{Descriptor.Operation}' cannot resolve a counterparty.");

    /// <summary>Returns a copy bound to another handler type (EXT-02, ReplaceHandler); the scope and counterparty resolvers are kept.</summary>
    public abstract CommandRegistration WithHandler(Type handlerType);
}

/// <summary>Typed registration.</summary>
public sealed class CommandRegistration<TRequest, TResult> : CommandRegistration
{
    public CommandRegistration(CommandDescriptor descriptor, Type handlerType)
        : this(descriptor, handlerType, scopeResolverType: null)
    {
    }

    /// <summary>
    /// A registration whose requests are narrowed by <paramref name="scopeResolverType"/> (slice 024); null = unscoped. The scope type is
    /// checked at startup (one line), not here.
    /// </summary>
    public CommandRegistration(CommandDescriptor descriptor, Type handlerType, Type? scopeResolverType)
        : this(descriptor, handlerType, scopeResolverType, counterpartyResolverType: null)
    {
    }

    /// <summary>
    /// A registration with a scope resolver (slice 024) and / or a counterparty resolver (slice 028); null = none. Both types are checked at
    /// startup (one line each), not here.
    /// </summary>
    public CommandRegistration(CommandDescriptor descriptor, Type handlerType, Type? scopeResolverType, Type? counterpartyResolverType)
        : base(descriptor, typeof(TRequest), typeof(TResult), handlerType, scopeResolverType, counterpartyResolverType)
    {
        if (!typeof(ICommandHandler<TRequest, TResult>).IsAssignableFrom(handlerType))
        {
            throw new ArgumentException(
                $"{handlerType} does not implement ICommandHandler<{typeof(TRequest).Name}, {typeof(TResult).Name}>.",
                nameof(handlerType));
        }
    }

    public override async ValueTask<ICommandOutcome> InvokeAsync(object handler, object request, ICommandContext context)
    {
        var typed = (ICommandHandler<TRequest, TResult>)handler;
        return await typed.HandleAsync((TRequest)request, context).ConfigureAwait(false);
    }

    public override CommandScope ResolveScope(object scopeResolver, object request, IGameConfig config) =>
        ((ICommandScopeResolver<TRequest>)scopeResolver).Resolve((TRequest)request, config);

    public override string? ResolveCounterparty(object counterpartyResolver, object request) =>
        ((ICounterpartyResolver<TRequest>)counterpartyResolver).Resolve((TRequest)request);

    public override CommandRegistration WithHandler(Type handlerType) =>
        new CommandRegistration<TRequest, TResult>(Descriptor, handlerType, ScopeResolverType, CounterpartyResolverType);

    /// <summary>
    /// This registration with its requests narrowed by <typeparamref name="TScope"/> (slice 024, D1-a): <see cref="CommandRegistration.Descriptor"/>
    /// becomes the bound, and each execution loads and may write only the scope the resolver returns.
    /// </summary>
    public CommandRegistration<TRequest, TResult> ScopedBy<TScope>()
        where TScope : class, ICommandScopeResolver<TRequest> =>
        new(Descriptor, HandlerType, typeof(TScope), CounterpartyResolverType);

    /// <summary>
    /// This registration with a counterparty named per request by <typeparamref name="TResolver"/> (slice 028, FG-047 a): the runner reads the
    /// counterparty's <see cref="CommandDescriptor.CounterpartyTouches"/> with the actor's aggregates and commits its writes with them.
    /// </summary>
    public CommandRegistration<TRequest, TResult> WithCounterparty<TResolver>()
        where TResolver : class, ICounterpartyResolver<TRequest> =>
        new(Descriptor, HandlerType, ScopeResolverType, typeof(TResolver));
}

/// <summary>
/// Fluent entry point: <c>Command.Define&lt;TReq, TRes&gt;(descriptor).HandledBy&lt;THandler&gt;()</c>, optionally
/// <c>.ScopedBy&lt;TScope&gt;()</c> or <c>.WithCounterparty&lt;TResolver&gt;()</c>.
/// </summary>
public static class Command
{
    public static CommandDefinition<TRequest, TResult> Define<TRequest, TResult>(CommandDescriptor descriptor) => new(descriptor);
}

public readonly struct CommandDefinition<TRequest, TResult>(CommandDescriptor descriptor)
{
    public CommandRegistration<TRequest, TResult> HandledBy<THandler>()
        where THandler : ICommandHandler<TRequest, TResult> =>
        new(descriptor, typeof(THandler));
}
