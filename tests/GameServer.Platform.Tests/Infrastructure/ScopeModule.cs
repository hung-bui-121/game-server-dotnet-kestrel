using GameServer.Aggregates;
using GameServer.Commands;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.Platform.Tests.Infrastructure;

/// <summary>
/// Request of <c>scope.run</c> (slice 024 tests): the scope the resolver returns, the aggregates the handler reads and writes, and how
/// the resolver fails (<see cref="ScopeModule.ThrowBadRequest"/>, <see cref="ScopeModule.ThrowInvalid"/>).
/// </summary>
public sealed record ScopeRequest(string[]? Touches, string[]? Reads, string[] Gets, string[] Writes, string? Throw = null);

public sealed record ScopeResult(int Done);

public sealed record ScopeState
{
    public long N { get; init; }
}

/// <summary>Calls of <see cref="ScopeProbeResolver"/> in one harness (a DI singleton of the module).</summary>
public sealed class ScopeCalls
{
    private int _count;

    public int Count => Volatile.Read(ref _count);

    public void Add() => Interlocked.Increment(ref _count);
}

/// <summary>Returns the scope the request names; counts its calls.</summary>
public sealed class ScopeProbeResolver(ScopeCalls calls) : ICommandScopeResolver<ScopeRequest>
{
    public CommandScope Resolve(ScopeRequest request, IGameConfig config)
    {
        ArgumentNullException.ThrowIfNull(request);
        calls.Add();
        return request.Throw switch
        {
            ScopeModule.ThrowBadRequest => throw new GameServerException(CoreErrorCodes.BadRequest, "Scope refused the request."),
            ScopeModule.ThrowInvalid => throw new InvalidOperationException("Scope resolver bug."),
            _ => new CommandScope(request.Touches!, request.Reads!),
        };
    }
}

/// <summary>Reads <see cref="ScopeRequest.Gets"/>, then writes <c>N + 1</c> to each of <see cref="ScopeRequest.Writes"/>.</summary>
public sealed class ScopeHandler : ICommandHandler<ScopeRequest, ScopeResult>
{
    public ValueTask<CommandOutcome<ScopeResult>> HandleAsync(ScopeRequest request, ICommandContext context)
    {
        foreach (var id in request.Gets)
        {
            _ = context.Get<ScopeState>(id);
        }

        foreach (var id in request.Writes)
        {
            context.Set(id, new ScopeState { N = context.Get<ScopeState>(id).N + 1 });
        }

        return ValueTask.FromResult(CommandOutcome<ScopeResult>.Ok(new ScopeResult(request.Writes.Length)));
    }
}

/// <summary>A scope resolver whose request type is not the command's (registered with the <c>Type</c> constructor).</summary>
public sealed class WrongRequestScope : ICommandScopeResolver<string>
{
    public CommandScope Resolve(string request, IGameConfig config) => new([ScopeModule.A], []);
}

public abstract class AbstractScope : ICommandScopeResolver<ScopeRequest>
{
    public abstract CommandScope Resolve(ScopeRequest request, IGameConfig config);
}

/// <summary>A scope resolver that could read player state: refused at startup (FR-009).</summary>
public sealed class StoreScope(ITransactionalDocumentStore store) : ICommandScopeResolver<ScopeRequest>
{
    public ITransactionalDocumentStore Store { get; } = store;

    public CommandScope Resolve(ScopeRequest request, IGameConfig config) => new([ScopeModule.A], []);
}

/// <summary>
/// Module of the slice 024 scope tests: <c>scope.run</c> with the bound Touches <c>scope_a</c>, <c>scope_b</c>, <c>scope_c</c> and Reads
/// <c>scope_r</c>, <c>scope_s</c>, scoped by <see cref="ScopeProbeResolver"/>. <c>scope_b</c> is server-only.
/// </summary>
public static class ScopeModule
{
    public const string Operation = "scope.run";
    public const string A = "scope_a";
    public const string B = "scope_b";
    public const string C = "scope_c";
    public const string R = "scope_r";
    public const string S = "scope_s";
    public const string ThrowBadRequest = "bad_request";
    public const string ThrowInvalid = "invalid";

    public static CommandDescriptor Bound { get; } = new(Operation, touches: [A, B, C], reads: [R, S]);

    public static CommandRegistration<ScopeRequest, ScopeResult> Registration { get; } =
        Command.Define<ScopeRequest, ScopeResult>(Bound).HandledBy<ScopeHandler>().ScopedBy<ScopeProbeResolver>();

    public static IReadOnlyList<PlayerAggregateDescriptor> Aggregates { get; } =
    [
        new PlayerAggregateDescriptor<ScopeState>(A, 1, clientVisible: true, () => new ScopeState()),
        new PlayerAggregateDescriptor<ScopeState>(B, 1, clientVisible: false, () => new ScopeState()),
        new PlayerAggregateDescriptor<ScopeState>(C, 1, clientVisible: true, () => new ScopeState()),
        new PlayerAggregateDescriptor<ScopeState>(R, 1, clientVisible: true, () => new ScopeState()),
        new PlayerAggregateDescriptor<ScopeState>(S, 1, clientVisible: true, () => new ScopeState()),
    ];

    /// <summary>The module with <paramref name="registration"/> (default: <see cref="Registration"/>) and <paramref name="calls"/> in DI.</summary>
    public static DescriptorModule Create(ScopeCalls calls, CommandRegistration? registration = null) => new(
        new ModuleDescriptor
        {
            Name = "scope",
            DependsOn = ["identity"],
            Aggregates = Aggregates,
            Commands = [registration ?? Registration],
        },
        s => s.AddSingleton(calls));

    /// <summary>A request whose scope is <paramref name="touches"/> / <paramref name="reads"/>.</summary>
    public static ScopeRequest Request(string[]? touches, string[]? reads, string[]? gets = null, string[]? writes = null, string? fail = null) =>
        new(touches, reads, gets ?? [], writes ?? [], fail);
}
