using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using GameServer.Actors;
using GameServer.Modules;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Config;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Outbox;
using GameServer.Platform.Persistence;
using GameServer.Platform.Registry;
using GameServer.Platform.Testing;
using GameServer.Time;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace GameServer.Platform.Tests.Infrastructure;

/// <summary>Wires the platform runtime on the in-memory store without ASP.NET Core.</summary>
public sealed class RunnerHarness : IDisposable
{
    public RunnerHarness(Action<GameServerOptions>? configure = null, params IGameModule[] extraModules)
        : this(configure, null, extraModules)
    {
    }

    /// <summary>Uses <paramref name="externalStore"/> (e.g. Couchbase) instead of the in-memory store.</summary>
    public RunnerHarness(Action<GameServerOptions>? configure, ITransactionalDocumentStore? externalStore, params IGameModule[] extraModules)
    {
        Options = new GameServerOptions { GameId = "test", EnvironmentId = "dev" };
        Options.Outbox.SweeperEnabled = false;
        configure?.Invoke(Options);

        Registry = new ModuleRegistry();
        var services = new ServiceCollection();
        var context = new ModuleContext(Options.GameId, Options.EnvironmentId, Options.DeploymentEnvironment);
        foreach (var module in new IGameModule[] { TestModules.Identity(), TestModules.Counter(), TestModules.Probe() }.Concat(extraModules))
        {
            Registry.Add(module, serviceOnly: false);
            module.ConfigureServices(services, context);
        }

        Services = services.BuildServiceProvider();
        Store = new InMemoryDocumentStore(Clock);
        Store.UseCollections(Registry.RequiredCollections());
        TransactionalStore = externalStore ?? Store;
        Config = new GameConfig("test", new Dictionary<string, byte[]>(), []);
        Metrics = new PlatformMetrics();
        Serializer = new AggregateDocumentSerializer(Metrics);
        Relay = new OutboxRelay([], Registry, TransactionalStore, Clock, Options, Metrics, NullLogger<OutboxRelay>.Instance);
        Finisher = new ReceiptFinisher(Relay, Options, Metrics, NullLogger<ReceiptFinisher>.Instance);
        Runner = CreateRunner();
        Sweeper = new OutboxSweeper(TransactionalStore, Relay, Clock, Options, Metrics, NullLogger<OutboxSweeper>.Instance);
        Snapshots = new PlayerSnapshotReader(Registry, TransactionalStore, Serializer, Clock);
    }

    public GameServerOptions Options { get; }

    public ModuleRegistry Registry { get; }

    /// <summary>In-memory store (only meaningful when no external store was given).</summary>
    public InMemoryDocumentStore Store { get; }

    /// <summary>Store used by the runner: external if given, otherwise <see cref="Store"/>.</summary>
    public ITransactionalDocumentStore TransactionalStore { get; }

    public FakeClock Clock { get; } = new();

    public GameConfig Config { get; }

    public PlatformMetrics Metrics { get; }

    public ServiceProvider Services { get; }

    public AggregateDocumentSerializer Serializer { get; }

    public OutboxRelay Relay { get; }

    /// <summary>
    /// Not started: with <c>Outbox.FinishQueueCapacity</c> above 0 a test empties the queue with
    /// <see cref="ReceiptFinisher.DrainOnceAsync"/> (the default on this store is 0: finished before the command answers).
    /// </summary>
    public ReceiptFinisher Finisher { get; }

    public CommandRunner Runner { get; }

    public OutboxSweeper Sweeper { get; }

    public PlayerSnapshotReader Snapshots { get; }

    public List<ICommandGuard> Guards { get; } = [];

    /// <summary>Messages logged by every runner of this harness, as "Level: message".</summary>
    public ConcurrentQueue<string> RunnerLogs { get; } = new();

    /// <summary>A runner with its own per-player limiter, as on a second instance sharing the store.</summary>
    public CommandRunner CreateRunner() => CreateRunner(TransactionalStore);

    /// <summary>A runner on <paramref name="store"/> (e.g. a <see cref="RecordingStore"/> staging spy over the harness store).</summary>
    public CommandRunner CreateRunner(ITransactionalDocumentStore store) =>
        new(Registry, store, Serializer, Config, Clock, Options, new PerPlayerCommandLimiter(Options), Relay, Finisher, Metrics, Guards, Services, new QueueLoggerFactory(RunnerLogs));

    /// <summary>Logs of the account writers made by <see cref="CreateAccountWriter"/>.</summary>
    public CapturingLoggerFactory Logs { get; } = new();

    /// <summary>The login writer on <paramref name="store"/> (default: the harness store), logging into <see cref="Logs"/>.</summary>
    internal AccountWriter CreateAccountWriter(ITransactionalDocumentStore? store = null) =>
        new(Registry, store ?? TransactionalStore, Serializer, Config, Clock, Options, Relay, Metrics, Services, Logs);

    public static ActorContext Player(string playerId) =>
        new(playerId, ActorType.Player, playerId, "test", "dev", new HashSet<string>(), "corr-" + playerId);

    public Task<CommandExecution> RunAsync(
        string operation,
        object request,
        string playerId = "p1",
        string? requestId = null,
        string? body = null,
        CommandRunner? runner = null,
        Func<object, byte[]>? encode = null)
    {
        var bodyBytes = Encoding.UTF8.GetBytes(body ?? JsonSerializer.Serialize(request, request.GetType()));
        var invocation = new CommandInvocation(
            operation,
            Player(playerId),
            requestId ?? Guid.NewGuid().ToString("D"),
            ReceiptIds.BodyHash(bodyBytes),
            request,
            encode ?? (result => JsonSerializer.SerializeToUtf8Bytes(result, result.GetType())));
        return (runner ?? Runner).ExecuteAsync(invocation, CancellationToken.None);
    }

    public void Dispose()
    {
        Finisher.Dispose();
        Services.Dispose();
        Metrics.Dispose();
    }

    /// <summary>Every category into one queue (the runner logs under its type and under <c>GameServer.Commands</c>).</summary>
    private sealed class QueueLoggerFactory(ConcurrentQueue<string> logs) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new QueueLogger(logs);

        public void AddProvider(ILoggerProvider provider)
        {
        }

        public void Dispose()
        {
        }
    }

    private sealed class QueueLogger(ConcurrentQueue<string> logs) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            logs.Enqueue($"{logLevel}: {formatter(state, exception)}");
    }
}
