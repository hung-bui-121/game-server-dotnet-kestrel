using System.Reflection;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Analytics;
using GameServer.Platform.Commands;
using GameServer.Platform.Config;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Jobs;
using GameServer.Platform.Outbox;
using GameServer.Platform.Privacy;
using GameServer.Platform.Queries;
using GameServer.Platform.Registry;
using GameServer.Platform.Web.Aggregates;
using GameServer.Platform.Web.Auth;
using GameServer.Platform.Web.Catalog;
using GameServer.Platform.Web.Errors;
using GameServer.Platform.Web.Middleware;
using GameServer.Platform.Web.Routing;
using GameServer.Platform.Web.Security;
using GameServer.Routing;
using GameServer.Time;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Timeouts;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace GameServer.Platform.Web.Hosting;

/// <summary>Per-module registration switches.</summary>
public sealed class ModuleRegistrationOptions
{
    public bool IsServiceOnly { get; private set; }

    /// <summary>Registers services only; no Player/GM endpoints are mapped (ARC-04).</summary>
    public ModuleRegistrationOptions ServiceOnly()
    {
        IsServiceOnly = true;
        return this;
    }
}

/// <summary>Composition root API of the framework (ARC-03): one call per module.</summary>
public sealed class GameServerBuilder
{
    private readonly HostRouteDeclarations _hostRoutes;
    private readonly DeclaredCatalogBindings _catalogBindings;

    internal GameServerBuilder(
        WebApplicationBuilder host,
        GameServerOptions options,
        ModuleRegistry registry,
        GameServerRuntimeInfo runtime,
        HostRouteDeclarations hostRoutes,
        DeclaredCatalogBindings catalogBindings)
    {
        Host = host;
        Options = options;
        Registry = registry;
        Runtime = runtime;
        _hostRoutes = hostRoutes;
        _catalogBindings = catalogBindings;
    }

    public WebApplicationBuilder Host { get; }

    public IServiceCollection Services => Host.Services;

    public GameServerOptions Options { get; }

    public ModuleRegistry Registry { get; }

    /// <summary>Identity and versions of this host, resolved by <c>AddGameServer</c> (also registered in DI).</summary>
    public GameServerRuntimeInfo Runtime { get; }

    public GameServerBuilder AddModule<TModule>(Action<ModuleRegistrationOptions>? configure = null)
        where TModule : IGameModule, new() =>
        AddModule(new TModule(), configure);

    public GameServerBuilder AddModule(IGameModule module, Action<ModuleRegistrationOptions>? configure = null)
    {
        var registration = new ModuleRegistrationOptions();
        configure?.Invoke(registration);
        Registry.Add(module, registration.IsServiceOnly);
        module.ConfigureServices(Services, new ModuleContext(Options.GameId, Options.EnvironmentId, Options.DeploymentEnvironment));

        // A root configuration key the module reads by a host-chosen name is never also a hierarchical key (IAP_GOOGLE_... → Iap:Google:...).
        if (module is IRootConfigurationKeysModule { RootConfigurationKeys: { Count: > 0 } rootKeys })
        {
            ExcludeFromEnvironmentVariableMapping([.. rootKeys]);
        }

        // Lease jobs and deletion steps are resolved per run in their own scope (JOB-01, FR-020); a module may register them itself first.
        foreach (var job in Registry.Modules[^1].Descriptor.Jobs)
        {
            Services.TryAddTransient(job.JobType);
        }

        foreach (var step in Registry.Modules[^1].Descriptor.DeletionSteps)
        {
            Services.TryAddTransient(step.StepType);
        }

        // Declared catalogs (FG-018, research R7): built by the config phase, never lazily; a registration of the host wins.
        var bindings = _catalogBindings;
        foreach (var catalog in Registry.Modules[^1].Descriptor.ConfigCatalogs)
        {
            var type = catalog.CatalogType;
            bindings.Register(type, sp => sp.GetRequiredService<ConfigCatalogStore>().Get(type));
        }

        return this;
    }

    /// <summary>
    /// Excludes the environment variables named <paramref name="names"/> from the mapping to hierarchical keys
    /// (<see cref="UppercaseEnvironmentVariablesExtensions.ExcludeFromEnvironmentVariableMapping"/>): for a root configuration key the
    /// host reads by a name that is upper case with single underscores (<c>MY_SECRET_JSON</c>), which would otherwise also set
    /// <c>My:Secret:Json</c>. Call it before anything reads or checks that hierarchical key.
    /// </summary>
    public GameServerBuilder ExcludeFromEnvironmentVariableMapping(params string[] names)
    {
        Host.Configuration.ExcludeFromEnvironmentVariableMapping(names);
        return this;
    }

    /// <summary>
    /// Routes the host maps itself outside any module (owner <c>host</c>, FG-026): every endpoint must be declared (BC-1). Public
    /// host routes still need <c>GameServer:PublicEndpointAllowlist</c> (SEC-09).
    /// </summary>
    public GameServerBuilder DeclareRoutes(params RouteDeclaration[] routes)
    {
        ArgumentNullException.ThrowIfNull(routes);
        _hostRoutes.Add(routes);
        return this;
    }

    /// <summary>Game overrides, applied in call order after the modules added so far (EXT-02).</summary>
    public GameServerBuilder ConfigureExtensions(Action<ExtensionRegistry> configure)
    {
        configure(new ExtensionRegistry(Services, Registry));
        return this;
    }

    /// <summary>Header-based test authentication (Development/test only; rejected in Production).</summary>
    public GameServerBuilder UseTestAuthentication()
    {
        Services.AddSingleton<TestAuthenticationMarker>();
        Services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>(TestAuthenticationHandler.SchemeName, null);
        Services.Configure<ActorSchemeOptions>(o =>
        {
            o.PlayerSchemes.Add(TestAuthenticationHandler.SchemeName);
            o.GmSchemes.Add(TestAuthenticationHandler.SchemeName);
        });
        return this;
    }
}

internal sealed class TestAuthenticationMarker;

public static class GameServerBuilderExtensions
{
    private const string UnknownGame = "unknown";

    /// <summary>Instance id key (section <c>Observability</c>), read here so every channel of the host shares one value.</summary>
    private const string InstanceIdKey = "Observability:InstanceId";

    /// <summary>Registers the framework services and binds <see cref="GameServerOptions"/> from <c>GameServer</c>.</summary>
    public static GameServerBuilder AddGameServer(this WebApplicationBuilder builder)
    {
        // First: the variables named by the rule (COUCHBASE_PASSWORD) join the configuration before anything is bound from it.
        var environment = builder.Configuration.AddUppercaseEnvironmentVariables();
        var options = builder.Configuration.GetSettings<GameServerOptions>(GameServerOptions.SectionName);

        // Resolved once and validated by DeploymentIdentityCheck (FR-003): an invalid value never reads as Development/Test,
        // so registration decisions taken before validation (test auth, cheats, OpenAPI) fail closed.
        var deployment = DeploymentEnvironmentResolution.Resolve(builder.Configuration, builder.Environment);
        options.DeploymentEnvironment = deployment.Effective;

        var registry = new ModuleRegistry();
        var services = builder.Services;
        var runtime = ResolveRuntime(builder, options);

        // First hosted service (FR-012, VERIFY V1): its StartingAsync validates the final endpoint set before any other start work.
        services.AddSingleton<EndpointValidationState>();
        services.AddHostedService<EndpointSetValidationService>();
        services.AddSingleton(options);
        services.AddSingleton(deployment);
        services.AddSingleton(runtime);
        // Computed when first read (startup), after the host and its modules excluded their root-key variables from the mapping.
        services.AddSingleton(_ => new OldEnvironmentVariableWarnings(environment?.OldNameWarnings() ?? []));
        // FG-023 (research R9): checks are created one by one from these registrations, each inside its own isolation.
        services.AddSingleton(new StartupCheckRegistrations(services));
        services.AddSingleton<IStartupCheck, DeploymentIdentityCheck>();
        services.AddSingleton<IStartupCheck, TestKitReferenceCheck>();
        services.AddSingleton(registry);
        services.TryAddSingleton<IClock, GameServer.Time.SystemClock>();
        services.AddSingleton<PlatformMetrics>();
        services.AddSingleton<AggregateReadFailures>();
        services.AddSingleton(sp => new AggregateDocumentSerializer(
            sp.GetRequiredService<PlatformMetrics>(),
            sp.GetRequiredService<AggregateReadFailures>()));
        services.AddSingleton<PerPlayerCommandLimiter>();
        services.AddSingleton<ICommandRunner, CommandRunner>();

        // Slice 020 (FG-048): read-only queries, limited per player apart from commands; the account module replaces the status source.
        services.AddSingleton<PerPlayerQueryLimiter>();
        services.AddSingleton<IQueryRunner, QueryRunner>();
        services.TryAddSingleton<IPlayerStatusSource, ProfileDocumentStatusSource>();
        services.TryAddSingleton<IHiddenStateMembers, WireMapperHiddenMembers>();
        services.AddSingleton<IOutboxRelay, OutboxRelay>();
        services.AddSingleton<AdapterOutbox>();
        AddAnalytics(services);
        services.AddSingleton<OutboxSweeper>();
        services.AddHostedService(sp => sp.GetRequiredService<OutboxSweeper>());
        services.AddSingleton<ReceiptFinisher>();
        services.AddHostedService(sp => sp.GetRequiredService<ReceiptFinisher>());
        services.AddSingleton<LeaseStore>();
        services.AddSingleton<LeaseJobRunner>();
        services.AddHostedService(sp => sp.GetRequiredService<LeaseJobRunner>());

        // PRIV-01 account purge (research R6/R7): the only purge writer and the step pipeline; module steps get erasers from it.
        services.AddSingleton<PurgeTargets>();
        services.AddSingleton<IAccountPurgeWriter, AccountPurgeWriter>();
        services.AddSingleton<AccountPurgeService>();

        // Read side of the purge records: GM view, GM target validator, purge job (core service, review minor 12a).
        services.TryAddSingleton<AccountDeletionRecords>();
        services.AddSingleton<PlayerSnapshotReader>();
        services.AddSingleton<IPlayerAggregateWriter, PlayerAggregateWriter>();
        // FG-013/FG-015: the login write of the profile, creation included (singleton on the root provider, like the runner).
        services.AddSingleton<IAccountWriter, AccountWriter>();
        services.AddSingleton<GameServer.Platform.Persistence.IAuditedStore, GameServer.Platform.Persistence.AuditedStore>();
        services.AddSingleton<ReceiptReader>();
        services.AddSingleton<GameServer.Platform.Persistence.ClaimStore>();
        services.TryAddSingleton<GameServer.Platform.Persistence.IStoreHealthProbe, GameServer.Platform.Persistence.DocumentStoreHealthProbe>();
        // One load per host (R8): a failed load is reported once and each resolve rethrows its violations, marked "game config".
        services.AddSingleton(sp =>
        {
            var environment = sp.GetRequiredService<IHostEnvironment>();
            var root = Path.IsPathRooted(options.ConfigPath) ? options.ConfigPath : Path.Combine(environment.ContentRootPath, options.ConfigPath);
            return new GameConfigLoad(root, options.DeploymentEnvironment);
        });
        services.AddSingleton<IGameConfig>(sp => sp.GetRequiredService<GameConfigLoad>().GetOrThrow());

        // One instance published once by the config phase (R8): a factory registration would cache an early NotLoaded.
        services.AddSingleton(new GameConfigStatus());
        var catalogBindings = new DeclaredCatalogBindings(services);
        services.AddSingleton(catalogBindings);
        services.AddSingleton<ConfigCatalogStore>();

        // The GetConfig bundle and the startup config line's counts, published by the config phase (R11, data-model §5.6).
        services.AddSingleton<GameServer.Platform.Web.Config.ConfigPhaseSummary>();
        // 027 review r1 M2: filters resolved on first use (they may take a declared catalog), shared by sections and queries.
        services.TryAddSingleton(sp => new ClientStateFilters(() => sp.GetServices<IClientStateFilter>()));
        services.AddSingleton(sp => new AggregateWireMapperRegistry(sp.GetServices<IAggregateWireMapper>(), sp.GetRequiredService<ClientStateFilters>()));
        services.AddSingleton<OtherPlayerStates>();
        services.AddSingleton<SectionWriter>();

        // FG-026: the route and section catalog, built on first use from registrations only (export mode, the endpoint check).
        var hostRoutes = new HostRouteDeclarations();
        services.AddSingleton(hostRoutes);
        services.AddSingleton<WireCatalog>(WireCatalogBuilder.Build);
        services.AddRouteCondition(RouteConditions.DevelopmentTools, _ => options.AllowsDevelopmentTools);
        services.AddSingleton<ErrorResponseWriter>();
        services.AddSingleton<ActorContextAccessor>();
        services.TryAddSingleton<IGateEvaluator, StoreGateEvaluator>();
        services.AddAuthentication();
        services.AddOptions<ActorSchemeOptions>();

        // OPS-04: one key ring per deployment, shared by every instance (GM cookies, antiforgery, OIDC correlation).
        SharedDataProtection.Add(services, builder.Configuration, options);
        services.AddAntiforgery(antiforgery => antiforgery.HeaderName = CsrfOptions.HeaderName);
        services.AddOptions<CsrfOptions>();
        services.AddCors();

        // GM document in every environment (slice 017, FR-030): generated lazily by the catalog (no cost at start, D12); the
        // Development/Test route of the same document is still mapped only with development tools.
        OpenApi.GmOpenApi.Add(services);
        services.AddSingleton<OpenApi.GmCatalogDocument>();

        // OPS-03: drain in-flight requests (commits complete, PERF-02) before the host stops.
        services.Configure<HostOptions>(host => host.ShutdownTimeout = TimeSpan.FromSeconds(options.Hosting.ShutdownTimeoutSeconds));
        services.AddSingleton<ShutdownSignal>();
        services.AddHostedService<DrainDelayService>();

        AddLimits(builder, options);
        return new GameServerBuilder(builder, options, registry, runtime, hostRoutes, catalogBindings);
    }

    /// <summary>
    /// FR-052 (research R14): the game is the entry point's assembly, named by <see cref="IHostEnvironment.ApplicationName"/> (also
    /// under <c>WebApplicationFactory&lt;TEntryPoint&gt;</c>, where the process entry assembly is the test runner).
    /// </summary>
    private static GameServerRuntimeInfo ResolveRuntime(WebApplicationBuilder builder, GameServerOptions options)
    {
        var game = GameAssembly(builder.Environment.ApplicationName);
        return new GameServerRuntimeInfo(
            options.GameId,
            options.EnvironmentId,
            options.DeploymentEnvironment,
            GameServerRuntimeInfo.ResolveInstanceId(builder.Configuration[InstanceIdKey]),
            game?.GetName().Name ?? UnknownGame,
            game is null ? UnknownGame : GameServerVersion.InformationalOf(game),
            GameServerVersion.FrameworkInformational);
    }

    /// <summary>The assembly named <paramref name="applicationName"/>, else the process entry assembly, else null.</summary>
    private static Assembly? GameAssembly(string? applicationName)
    {
        if (!string.IsNullOrEmpty(applicationName))
        {
            try
            {
                return Assembly.Load(new AssemblyName(applicationName));
            }
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException or ArgumentException)
            {
                // A custom ApplicationName that names no loadable assembly: fall back to the entry assembly.
            }
        }

        return Assembly.GetEntryAssembly();
    }

    /// <summary>
    /// Analytics core (R13): options validated on start (serve only, FR-030), pipeline registered before the outbox sweeper
    /// so it stops after it, and the consumer of the reserved outbox kind <c>analytics</c> (FR-040). Sinks are registered by
    /// the host (<c>AddAnalyticsFiles()</c>, tests); without one analytics is inactive.
    /// </summary>
    private static void AddAnalytics(IServiceCollection services)
    {
        services.AddOptions<AnalyticsOptions>().BindConfiguration(AnalyticsOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<AnalyticsOptions>, AnalyticsOptionsValidator>();

        // A Staging cheat switch needs active analytics: the dev_command record is the cheat's audit (021 review M1).
        services.AddSingleton<IValidateOptions<AnalyticsOptions>, DevAuditAnalyticsRequirement>();

        // Counted from the final registrations when first resolved (after Build), so sinks added later still count and
        // deciding "active" never constructs a sink.
        services.AddSingleton(_ => new AnalyticsActivation(services.Count(d => d.ServiceType == typeof(IAnalyticsSink))));
        services.AddSingleton(sp => new AnalyticsTimeZone(sp.GetRequiredService<IOptions<AnalyticsOptions>>().Value.TimeZone));
        services.AddSingleton<AnalyticsMetrics>();
        services.AddSingleton<AnalyticsRecordFormatter>();
        services.AddSingleton<AnalyticsPipeline>();
        services.AddSingleton<IAnalyticsEmitter>(sp => sp.GetRequiredService<AnalyticsPipeline>());
        services.AddHostedService(sp => sp.GetRequiredService<AnalyticsPipeline>());
        services.AddSingleton<IOutboxConsumer>(sp => new AnalyticsOutboxConsumer(
            new Lazy<AnalyticsPipeline>(sp.GetRequiredService<AnalyticsPipeline>),
            sp.GetRequiredService<AnalyticsMetrics>(),
            sp.GetRequiredService<ILogger<AnalyticsOutboxConsumer>>()));
    }

    private static void AddLimits(WebApplicationBuilder builder, GameServerOptions options)
    {
        var limits = options.Limits;
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = Math.Max(limits.GmBodyBytes, limits.PlayerBodyBytes));

        builder.Services.AddRequestTimeouts(timeouts =>
        {
            timeouts.AddPolicy(ApiRouteExtensions.PlayerTimeoutPolicy, TimeoutPolicy(limits.PlayerTimeoutSeconds));
            timeouts.AddPolicy(ApiRouteExtensions.GmTimeoutPolicy, TimeoutPolicy(limits.GmTimeoutSeconds));
        });

        builder.Services.AddRateLimiter(rate =>
        {
            rate.AddConcurrencyLimiter(ApiRouteExtensions.CommandLimiterPolicy, o =>
            {
                o.PermitLimit = limits.CommandConcurrency;
                o.QueueLimit = limits.CommandConcurrency * limits.QueueFactor;
                o.QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst;
            });
            rate.AddConcurrencyLimiter(ApiRouteExtensions.GmLimiterPolicy, o =>
            {
                o.PermitLimit = limits.GmConcurrency;
                o.QueueLimit = limits.GmConcurrency * limits.QueueFactor;
                o.QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst;
            });
            rate.OnRejected = (context, _) =>
                new ValueTask(context.HttpContext.RequestServices.GetRequiredService<ErrorResponseWriter>()
                    .WriteAsync(context.HttpContext, CoreErrorCodes.RateLimited, 1000));
        });
    }

    private static RequestTimeoutPolicy TimeoutPolicy(int seconds) => new()
    {
        Timeout = TimeSpan.FromSeconds(seconds),
        TimeoutStatusCode = StatusCodes.Status503ServiceUnavailable,
        WriteTimeoutResponse = context =>
            context.RequestServices.GetRequiredService<ErrorResponseWriter>().WriteAsync(context, CoreErrorCodes.RequestTimeout, 1000),
    };
}
