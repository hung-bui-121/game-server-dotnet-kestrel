using System.Net;
using GameServer.Actors;
using GameServer.Aggregates;
using GameServer.Config;
using GameServer.Modules;
using GameServer.Modules.Identity;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Commands;
using GameServer.Platform.Persistence;
using GameServer.Platform.Queries;
using GameServer.Platform.Web.Aggregates;
using GameServer.Platform.Web.Commands;
using GameServer.Platform.Web.Queries;
using GameServer.Platform.Web.Routing;
using GameServer.Protocol.Core.V1;
using GameServer.Queries;
using GameServer.Routing;
using GameServer.Tests.Shared;
using GameServer.Time;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using CounterWire = Sample.Counter.Protocol.V1;
using IdentityWire = GameServer.Modules.Identity.Protocol.V1;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 020 T002, T005, T011 (FR-001, FR-010, FR-021, FR-030, FR-031): the startup rules of query descriptors, query settings and
/// query routes, and the per-player query limiter.
/// </summary>
public sealed class QueryStartupAndLimitTests
{
    [Fact]
    public async Task A_query_that_may_read_any_player_and_declares_a_server_only_aggregate_fails_startup_naming_both()
    {
        var ex = await StartFailsAsync(new QueryShapes(new QueryDescriptor("qshape.leak", [QueryProbeModule.Secret], QueryTarget.AnyPlayer)));

        ex.Violations.ShouldContain(
            "[module test.query_shapes] query 'qshape.leak' may read any player but declares server-only aggregate 'qp_secret'. " +
            "Fix: read only client-visible aggregates of other players, or use QueryTarget.Self (FR-021).");
    }

    [Fact]
    public async Task Query_descriptor_faults_are_one_line_each()
    {
        var ex = await StartFailsAsync(new QueryShapes(
            new QueryDescriptor("qshape.unknown", ["nope"]),
            new QueryDescriptor("counter.increment", [QueryProbeModule.Card]),
            new QueryDescriptor("qshape.none", []),
            new QueryDescriptor("qshape.many", ["a", "b", "c", "d", "e", "f", "g", "h", "i"]),
            new QueryDescriptor("qshape.gm", [QueryProbeModule.Card], profile: SecurityProfile.Gm),
            new QueryDescriptor("Bad-Name", [QueryProbeModule.Card])));

        ex.Violations.ShouldContain("[module test.query_shapes] query 'qshape.unknown' reads unknown aggregate 'nope'. Fix: register the aggregate or fix Reads.");
        ex.Violations.ShouldContain(
            "[module test.query_shapes] query 'counter.increment' has the name of a command of module 'sample.counter'. " +
            "Fix: commands and queries share one operation namespace; rename the query (FR-001).");
        ex.Violations.ShouldContain("[module test.query_shapes] query 'qshape.none' reads 0 aggregates. Fix: declare 1..8 distinct aggregates in Reads (FR-001).");
        ex.Violations.ShouldContain("[module test.query_shapes] query 'qshape.many' reads 9 aggregates. Fix: declare 1..8 distinct aggregates in Reads (FR-001).");
        ex.Violations.ShouldContain("[module test.query_shapes] query 'qshape.gm' uses profile Gm. Fix: queries are Player only; GM reads use the GM API (FR-001).");
        ex.Violations.ShouldContain("[module test.query_shapes] query 'Bad-Name' has an invalid name. Fix: use '<module>.<query>' in lowercase.");
    }

    [Theory]
    [InlineData("PerPlayerConcurrency", "0", "1..8")]
    [InlineData("PerPlayerConcurrency", "9", "1..8")]
    [InlineData("PerPlayerQueueLimit", "-1", "0..16")]
    [InlineData("PerPlayerQueueLimit", "17", "0..16")]
    public async Task A_query_limit_out_of_range_fails_startup(string key, string value, string range)
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await QueryProbeModule.StartAsync(settings: s => s[$"GameServer:Queries:{key}"] = value);
        });

        ex.Violations.ShouldContain($"[deployment] GameServer:Queries:{key} is {value}; allowed {range} (FR-030).");
    }

    [Fact]
    public async Task A_declared_query_route_that_is_not_mapped_fails_startup()
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(modules: b => b.AddModule<IdentityModule>().AddModule(new QueryProbeModule(mapRoutes: false)));
        });

        ex.Violations.ShouldContain(
            "[route qprobe.card] (POST /api/v1/qprobe/card, owner test.query_probe, surface PlayerApi) is declared but not mapped. " +
            "Fix: map it in the module's MapPlayerApi method or remove the declaration (FG-026).");
    }

    [Fact]
    public async Task A_query_route_mapped_without_its_query_fails_startup()
    {
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                modules: b => b.AddModule<IdentityModule>().AddModule(new QueryProbeModule(mapRoutes: false)),
                afterUseGameServer: app =>
                {
                    app.MapDeclared(QueryProbeModule.CardRoute, () => Microsoft.AspNetCore.Http.Results.Ok()).AsPlayerEndpoint();
                    app.MapPlayerQuery<CounterWire.IncrementRequest, ProbeQuery, string>(
                        QueryProbeModule.SelfRoute,
                        r => new ProbeQuery(r.Note, ProbeMode.Card),
                        r => new IdentityWire.SetDisplayNameResult { DisplayName = r });
                });
        });

        ex.Violations.ShouldContain(
            "[endpoint POST /api/v1/qprobe/card] runs no operation but route qprobe.card declares query 'qprobe.card'. Fix: map a query route with " +
            "MapPlayerQuery(declaration, …) and a command route with MapPlayerCommand/MapDevCommand/MapGmCommand(declaration, …) (FR-010).");
    }

    [Fact]
    public async Task A_query_route_whose_operation_is_a_command_fails_startup()
    {
        var route = RouteDeclaration.Query(new QueryDescriptor("counter.increment", [QueryProbeModule.Card]), "/api/v1/qprobe/increment", name: "qprobe.increment");
        var ex = await Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(
                modules: b =>
                {
                    SampleTestHost.DefaultModules(b);
                    b.AddModule(new QueryProbeModule());
                    b.DeclareRoutes(route);
                },
                afterUseGameServer: app => app.MapPlayerQuery<CounterWire.IncrementRequest, ProbeQuery, string>(
                    route,
                    r => new ProbeQuery(r.Note, ProbeMode.Card),
                    r => new IdentityWire.SetDisplayNameResult { DisplayName = r }));
        });

        ex.Violations.ShouldContain(
            "[endpoint POST /api/v1/qprobe/increment] runs query 'counter.increment' which is a command. " +
            "Fix: declare the route with RouteDeclaration.Command and map it with MapPlayerCommand, or register a query (FR-010).");
    }

    [Fact]
    public void A_query_route_cannot_be_mapped_as_a_command_nor_a_command_route_as_a_query()
    {
        using var app = WebApplication.CreateBuilder().Build();
        var commandRoute = RouteDeclaration.Command(new GameServer.Commands.CommandDescriptor("qprobe.save", [QueryProbeModule.Card]), "/api/v1/qprobe/save");

        Should.Throw<ArgumentException>(() => app.MapPlayerCommand<CounterWire.IncrementRequest, ProbeQuery, string>(
                QueryProbeModule.CardRoute,
                r => new ProbeQuery(r.Note, ProbeMode.Card),
                r => new IdentityWire.SetDisplayNameResult { DisplayName = r }))
            .Message.ShouldStartWith("Route POST /api/v1/qprobe/card (qprobe.card) is a query route: map it with MapPlayerQuery(declaration, …), not as a command (FR-010).");
        Should.Throw<ArgumentException>(() => app.MapPlayerQuery<CounterWire.IncrementRequest, ProbeQuery, string>(
                commandRoute,
                r => new ProbeQuery(r.Note, ProbeMode.Card),
                r => new IdentityWire.SetDisplayNameResult { DisplayName = r }))
            .Message.ShouldStartWith("Route POST /api/v1/qprobe/save (qprobe.save) is not a query route");
        QueryProbeModule.CardRoute.Kind.ShouldBe(RouteKind.Query);
        commandRoute.Kind.ShouldBe(RouteKind.Command);
        RouteDeclaration.Get("x.y", "/v1/x", SecurityProfile.Player).Kind.ShouldBe(RouteKind.None);
    }

    [Fact]
    public async Task A_player_with_every_query_permit_taken_and_the_queue_full_gets_rate_limited()
    {
        CountingStore counts = null!;
        await using var host = await QueryProbeModule.StartAsync(services: s => counts = CountingStore.Install(s));
        var (client, playerId) = await LoginAsync(host);
        var limiter = host.Services.GetRequiredService<PerPlayerQueryLimiter>();
        using var cancel = new CancellationTokenSource();
        var running = new[] { await limiter.AcquireAsync(playerId, CancellationToken.None), await limiter.AcquireAsync(playerId, CancellationToken.None) };
        var queued = Enumerable.Range(0, 4).Select(_ => limiter.AcquireAsync(playerId, cancel.Token).AsTask()).ToArray();
        counts.Reset();

        var http = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(playerId, ProbeMode.Status));

        http.StatusCode.ShouldBe(HttpStatusCode.TooManyRequests);
        var error = await http.ReadErrorAsync();
        error.Code.ShouldBe("RATE_LIMITED");
        error.RetryAfterMs.ShouldBe(500);
        counts.Writes.ShouldBe(0, "review r1 m4: a refused query writes nothing");
        counts.Transactions.ShouldBe(0);

        // Another player is not limited by this one's queue.
        var (other, otherId) = await LoginAsync(host);
        (await other.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(otherId, ProbeMode.Status))).StatusCode.ShouldBe(HttpStatusCode.OK);

        await cancel.CancelAsync();
        foreach (var task in queued)
        {
            await Should.ThrowAsync<OperationCanceledException>(task);
        }

        foreach (var lease in running)
        {
            lease.Dispose();
        }
    }

    [Fact]
    public async Task The_query_limits_are_read_from_configuration()
    {
        await using var host = await QueryProbeModule.StartAsync(settings: s =>
        {
            s["GameServer:Queries:PerPlayerConcurrency"] = "1";
            s["GameServer:Queries:PerPlayerQueueLimit"] = "0";
        });
        var (client, playerId) = await LoginAsync(host);
        using var lease = await host.Services.GetRequiredService<PerPlayerQueryLimiter>().AcquireAsync(playerId, CancellationToken.None);

        var http = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(playerId, ProbeMode.Status));

        (await http.ReadErrorAsync()).Code.ShouldBe("RATE_LIMITED");
    }

    [Fact]
    public async Task Queued_commands_of_a_player_do_not_block_their_queries()
    {
        await using var host = await QueryProbeModule.StartAsync();
        var (client, playerId) = await LoginAsync(host);
        var commands = host.Services.GetRequiredService<PerPlayerCommandLimiter>();
        using var cancel = new CancellationTokenSource();
        using var running = await commands.AcquireAsync(playerId, CancellationToken.None);
        var queued = Enumerable.Range(0, 2).Select(_ => commands.AcquireAsync(playerId, cancel.Token).AsTask()).ToArray();

        var http = await client.PostProtobufAsync(QueryProbeModule.CardRoute.Template, QueryProbeModule.Request(playerId, ProbeMode.Status));

        http.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await http.ReadProtobufAsync<QueryResponse>()).Code.ShouldBe("OK");
        await cancel.CancelAsync();
        foreach (var task in queued)
        {
            await Should.ThrowAsync<OperationCanceledException>(task);
        }
    }

    [Fact]
    public async Task A_query_handler_that_takes_a_store_reader_writer_or_the_provider_fails_startup_one_line_per_parameter()
    {
        var ex = await StartFailsAsync(new HandlerShapes());

        const string Rule =
            ": a query reads only through IQueryContext (declared reads, target rule, hidden members, no writes). " +
            "Fix: read through the context; inject only services that never reach the store (review r1 M2).";
        ex.Violations.ShouldContain($"[module test.handler_shapes] query 'qhandler.store' handler StoreHandler takes IKeyValueStore 'store'{Rule}");
        ex.Violations.ShouldContain($"[module test.handler_shapes] query 'qhandler.store' handler StoreHandler takes PlayerSnapshotReader 'reader'{Rule}");
        ex.Violations.ShouldContain($"[module test.handler_shapes] query 'qhandler.writer' handler WriterHandler takes IPlayerAggregateWriter 'writer'{Rule}");
        ex.Violations.ShouldContain($"[module test.handler_shapes] query 'qhandler.locator' handler LocatorHandler takes IServiceProvider 'services'{Rule}");
        ex.Violations.ShouldContain($"[module test.handler_shapes] query 'qhandler.scan' handler ScanHandler takes IMaintenanceScanStore 'scans'{Rule}");
        ex.Violations.ShouldContain(
            "[module test.handler_shapes] query 'qhandler.scan' handler ScanHandler takes Lazy<IMaintenanceScanStore> 'deferredScans', " +
            $"whose type argument reaches IMaintenanceScanStore{Rule}");
        ex.Violations.ShouldContain(
            "[module test.handler_shapes] query 'qhandler.wrapped' handler WrappedHandler takes CardLookup 'lookup', which reaches " +
            $"ITransactionalDocumentStore through its constructor{Rule}");
        ex.Violations.ShouldNotContain(v => v.Contains("qhandler.fine", StringComparison.Ordinal), "a logger's category is not a dependency");
    }

    [Fact]
    public async Task A_query_handler_that_reaches_the_store_through_a_wrapper_an_initializer_or_raw_access_fails_startup()
    {
        var ex = await StartFailsAsync(new HandlerShapes());

        // Review r2 m2: wrappers resolve their type argument, the store initializer and raw access types reach the store too.
        const string Rule =
            ": a query reads only through IQueryContext (declared reads, target rule, hidden members, no writes). " +
            "Fix: read through the context; inject only services that never reach the store (review r1 M2).";
        const string Module = "[module test.handler_shapes] query";
        ex.Violations.ShouldContain(
            $"{Module} 'qhandler.wrappers' handler WrappersHandler takes IEnumerable<IKeyValueStore> 'stores', whose type argument reaches IKeyValueStore{Rule}");
        ex.Violations.ShouldContain(
            $"{Module} 'qhandler.wrappers' handler WrappersHandler takes Lazy<PlayerSnapshotReader> 'reader', whose type argument reaches PlayerSnapshotReader{Rule}");
        ex.Violations.ShouldContain(
            $"{Module} 'qhandler.wrappers' handler WrappersHandler takes Func<IPlayerAggregateWriter> 'writer', whose type argument reaches IPlayerAggregateWriter{Rule}");
        ex.Violations.ShouldContain(
            $"{Module} 'qhandler.wrappers' handler WrappersHandler takes IKeyValueStore[] 'array', whose element type reaches IKeyValueStore{Rule}");
        ex.Violations.ShouldContain(
            $"{Module} 'qhandler.wrappers' handler WrappersHandler takes Lazy<CardLookup> 'lookup', whose type argument reaches ITransactionalDocumentStore{Rule}");
        ex.Violations.ShouldContain($"{Module} 'qhandler.raw' handler RawHandler takes IStoreInitializer 'initializer'{Rule}");
        ex.Violations.ShouldContain($"{Module} 'qhandler.raw' handler RawHandler takes CouchbaseConnection 'connection'{Rule}");
        ex.Violations.ShouldContain($"{Module} 'qhandler.raw' handler RawHandler takes FileDocumentStore 'files'{Rule}");
        typeof(IRawStoreAccess).IsAssignableFrom(typeof(GameServer.Platform.Couchbase.CouchbaseConnection)).ShouldBeTrue();
        typeof(IRawStoreAccess).IsAssignableFrom(typeof(GameServer.Platform.LocalStore.FileDocumentStore)).ShouldBeTrue();
    }

    [Fact]
    public async Task A_hidden_member_that_cannot_come_back_as_its_default_fails_startup_when_other_players_read_it()
    {
        var ex = await StartFailsAsync(new RequiredHiddenModule(QueryTarget.AnyPlayer));

        ex.Violations.ShouldContain(
            "[aggregate qr_required] hidden member 'Secret' is required, and query 'qrequired.card' reads the aggregate of other players without its " +
            "hidden members. Fix: give the member a default (an initializer, a nullable type, or a defaulted constructor parameter), or read the " +
            "aggregate with QueryTarget.Self (FG-027, review r1 M1).");
        ex.Violations.ShouldContain(v => v.StartsWith(
            "[aggregate qr_positional] hidden member 'Secret' is a constructor parameter of a non-nullable reference type without a default value",
            StringComparison.Ordinal));
        ex.Violations.ShouldNotContain(v => v.Contains("'Note'", StringComparison.Ordinal), "a nullable constructor parameter comes back null");
        ex.Violations.ShouldContain(v => v.StartsWith(
            "[aggregate qr_uninitialized] hidden member 'Secret' is a non-nullable reference member whose default is null, and query 'qrequired.card'",
            StringComparison.Ordinal), "review r2 m3");
        ex.Violations.ShouldNotContain(v => v.Contains("'Kept'", StringComparison.Ordinal), "a member with an initializer comes back as it");
        ex.Violations.ShouldNotContain(v => v.Contains("'Tags'", StringComparison.Ordinal), "a nullable member may come back null");

        // The same aggregates read by a Self query keep their hidden members: nothing is removed, the host starts.
        await using var host = await SampleTestHost.StartAsync(modules: b =>
        {
            SampleTestHost.DefaultModules(b);
            b.AddModule(new QueryProbeModule()).AddModule(new RequiredHiddenModule(QueryTarget.Self));
        });
    }

    private static async Task<(HttpClient Client, string PlayerId)> LoginAsync(TestHost host)
    {
        var login = await host.Client().LoginAsync(IdentityHttp.NewLocalId(), IdentityHttp.NewSecret());
        return (host.BearerClient(login.SessionToken), login.PlayerId);
    }

    private static Task<GameServerStartupException> StartFailsAsync(IGameModule shapes) =>
        Should.ThrowAsync<GameServerStartupException>(async () =>
        {
            await using var host = await SampleTestHost.StartAsync(modules: b =>
            {
                SampleTestHost.DefaultModules(b);
                b.AddModule(new QueryProbeModule()).AddModule(shapes);
            });
        });

    /// <summary>A concrete service of the game that reaches the store through its constructor.</summary>
    public sealed class CardLookup(ITransactionalDocumentStore store)
    {
        public ITransactionalDocumentStore Store { get; } = store;
    }

    public sealed class StoreHandler(IKeyValueStore store, PlayerSnapshotReader reader) : IQueryHandler<ProbeQuery, string>
    {
        public ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(QueryOutcome<string>.Ok($"{store}{reader}"));
    }

    public sealed class WriterHandler(IPlayerAggregateWriter writer) : IQueryHandler<ProbeQuery, string>
    {
        public ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(QueryOutcome<string>.Ok($"{writer}"));
    }

    public sealed class LocatorHandler(IServiceProvider services) : IQueryHandler<ProbeQuery, string>
    {
        public ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(QueryOutcome<string>.Ok($"{services}"));
    }

    /// <summary>Slice 025 FR-018: the key scan is for lease jobs, never for a query, also behind a wrapper (025 review r1 N4).</summary>
    public sealed class ScanHandler(IMaintenanceScanStore scans, Lazy<IMaintenanceScanStore> deferredScans) : IQueryHandler<ProbeQuery, string>
    {
        public ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(QueryOutcome<string>.Ok($"{scans}{deferredScans}"));
    }

    public sealed class WrappedHandler(CardLookup lookup) : IQueryHandler<ProbeQuery, string>
    {
        public ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(QueryOutcome<string>.Ok($"{lookup}"));
    }

    /// <summary>Clock, config and loggers never reach the store, whatever the logger's category: no fault.</summary>
    public sealed class FineHandler(IClock clock, IGameConfig config, ILogger<FineHandler> logger, ILogger<StoreHandler> category)
        : IQueryHandler<ProbeQuery, string>
    {
        public ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(QueryOutcome<string>.Ok($"{clock}{config}{logger}{category}"));
    }

    /// <summary>Review r2 m2: wrappers that resolve a forbidden service.</summary>
    public sealed class WrappersHandler(
        IEnumerable<IKeyValueStore> stores,
        Lazy<PlayerSnapshotReader> reader,
        Func<IPlayerAggregateWriter> writer,
        IKeyValueStore[] array,
        Lazy<CardLookup> lookup) : IQueryHandler<ProbeQuery, string>
    {
        public ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(QueryOutcome<string>.Ok($"{stores}{reader}{writer}{array}{lookup}"));
    }

    /// <summary>Review r2 m2: the store initializer and the public raw-access types of the store packages.</summary>
    public sealed class RawHandler(
        IStoreInitializer initializer,
        GameServer.Platform.Couchbase.CouchbaseConnection connection,
        GameServer.Platform.LocalStore.FileDocumentStore files) : IQueryHandler<ProbeQuery, string>
    {
        public ValueTask<QueryOutcome<string>> HandleAsync(IQueryContext context, ProbeQuery request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(QueryOutcome<string>.Ok($"{initializer}{connection}{files}"));
    }

    /// <summary>Review r1 M2: one query per handler shape, no route.</summary>
    private sealed class HandlerShapes : IGameModule
    {
        public ModuleDescriptor Describe() => new()
        {
            Name = "test.handler_shapes",
            Queries =
            [
                Query.Define<ProbeQuery, string>(new QueryDescriptor("qhandler.store", [QueryProbeModule.Card])).HandledBy<StoreHandler>(),
                Query.Define<ProbeQuery, string>(new QueryDescriptor("qhandler.writer", [QueryProbeModule.Card])).HandledBy<WriterHandler>(),
                Query.Define<ProbeQuery, string>(new QueryDescriptor("qhandler.locator", [QueryProbeModule.Card])).HandledBy<LocatorHandler>(),
                Query.Define<ProbeQuery, string>(new QueryDescriptor("qhandler.wrapped", [QueryProbeModule.Card])).HandledBy<WrappedHandler>(),
                Query.Define<ProbeQuery, string>(new QueryDescriptor("qhandler.fine", [QueryProbeModule.Card])).HandledBy<FineHandler>(),
                Query.Define<ProbeQuery, string>(new QueryDescriptor("qhandler.wrappers", [QueryProbeModule.Card])).HandledBy<WrappersHandler>(),
                Query.Define<ProbeQuery, string>(new QueryDescriptor("qhandler.raw", [QueryProbeModule.Card])).HandledBy<RawHandler>(),
                Query.Define<ProbeQuery, string>(new QueryDescriptor("qhandler.scan", [QueryProbeModule.Card])).HandledBy<ScanHandler>(),
            ],
        };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }
    }

    public sealed record RequiredHiddenState
    {
        public required string Secret { get; init; }

        public long Score { get; init; }
    }

    public sealed record PositionalHiddenState(string Secret, string? Note, long Score);

    /// <summary>Review r2 m3: <c>Secret</c> is declared non-nullable but nothing gives it a value when it is absent.</summary>
    public sealed record UninitializedHiddenState
    {
        public string Secret { get; init; } = null!;

        public string Kept { get; init; } = string.Empty;

        public IReadOnlyList<string>? Tags { get; init; }

        public long Score { get; init; }
    }

    /// <summary>Review r1 M1: client-visible aggregates whose mappers hide a member that cannot come back as its default.</summary>
    private sealed class RequiredHiddenModule(QueryTarget target) : IGameModule
    {
        public ModuleDescriptor Describe() => new()
        {
            Name = "test.required_hidden",
            Aggregates =
            [
                new PlayerAggregateDescriptor<RequiredHiddenState>("qr_required", 1, clientVisible: true, () => new RequiredHiddenState { Secret = string.Empty }),
                new PlayerAggregateDescriptor<PositionalHiddenState>("qr_positional", 1, clientVisible: true, () => new PositionalHiddenState(string.Empty, null, 0)),
                new PlayerAggregateDescriptor<UninitializedHiddenState>("qr_uninitialized", 1, clientVisible: true, () => new UninitializedHiddenState { Secret = string.Empty }),
            ],
            Queries =
            [
                Query.Define<ProbeQuery, string>(new QueryDescriptor("qrequired.card", ["qr_required", "qr_positional", "qr_uninitialized"], target))
                    .HandledBy<ProbeCardHandler>(),
            ],
        };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
            services.AddAggregateWireMapper<RequiredHiddenState, CounterWire.CounterState>(
                "qr_required",
                s => new CounterWire.CounterState { Value = s.Score },
                o => o.Hidden(nameof(RequiredHiddenState.Secret)).MayStayDefault("increments"));
            services.AddAggregateWireMapper<PositionalHiddenState, CounterWire.CounterState>(
                "qr_positional",
                s => new CounterWire.CounterState { Value = s.Score },
                o => o.Hidden(nameof(PositionalHiddenState.Secret), nameof(PositionalHiddenState.Note)).MayStayDefault("increments"));
            services.AddAggregateWireMapper<UninitializedHiddenState, CounterWire.CounterState>(
                "qr_uninitialized",
                s => new CounterWire.CounterState { Value = s.Score },
                o => o.Hidden(nameof(UninitializedHiddenState.Secret), nameof(UninitializedHiddenState.Kept), nameof(UninitializedHiddenState.Tags))
                    .MayStayDefault("increments"));
        }
    }

    /// <summary>A module registering the given query descriptors (handler: the probe's), with no route.</summary>
    private sealed class QueryShapes(params QueryDescriptor[] descriptors) : IGameModule
    {
        public ModuleDescriptor Describe() => new()
        {
            Name = "test.query_shapes",
            Queries = descriptors.Select(d => (QueryRegistration)Query.Define<ProbeQuery, string>(d).HandledBy<ProbeCardHandler>()).ToArray(),
        };

        public void ConfigureServices(IServiceCollection services, ModuleContext context)
        {
        }
    }
}
