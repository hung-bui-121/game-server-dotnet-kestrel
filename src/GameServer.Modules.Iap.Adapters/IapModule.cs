using System.ComponentModel.DataAnnotations;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Modules.Economy;
using GameServer.Platform;
using GameServer.Platform.Web.Aggregates;
using GameServer.Platform.Web.Auth;
using GameServer.Platform.Web.Commands;
using GameServer.Platform.Web.Endpoints;
using GameServer.Platform.Web.Hosting;
using GameServer.Platform.Web.Routing;
using GameServer.Time;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wire = GameServer.Modules.Iap.Protocol.V1;

namespace GameServer.Modules.Iap;

/// <summary>
/// Framework IAP module (IAP-01, IAP-02, SMP-04): the endpoint verifies the receipt with the store <b>before</b> running
/// the command (no outbound call inside the transaction), then <c>iap.purchase</c> grants once per external reference. A paid
/// purchase whose goods do not fit is parked in the <c>iap</c> section (slice 023): <c>iap.deliver_parked</c> (Player) delivers it,
/// <c>iap.discard_parked</c> (GM) removes it after a refund.
/// </summary>
public sealed class IapModule : IGameModule, IPlayerApiModule, IGmApiModule, IRootConfigurationKeysModule
{
    public const string PurchaseRoute = IapRoutes.PurchaseTemplate;
    public const string DeliverParkedRoute = IapRoutes.DeliverParkedTemplate;
    public const string DiscardParkedRoute = IapRoutes.DiscardParkedTemplate;

    private readonly string[] _googleJsonKeyAliases;
    private readonly Type? _grantResolverType;
    private readonly string[] _purchaseReads;
    private readonly Type? _selfGrantingResolverType;
    private readonly string[] _selfGrantingMayTouch;
    private readonly string[] _selfGrantingMayRead;

    public IapModule()
        : this(_ => { })
    {
    }

    /// <summary>
    /// The module with host options (slice 023): the aliases of the Google service account JSON (FR-032), the game's grant resolver
    /// and what it reads (FR-041), the game's self-granting resolver and its bound (slice 024). The descriptor is built per instance.
    /// </summary>
    public IapModule(Action<IapModuleOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = new IapModuleOptions();
        configure(options);
        _googleJsonKeyAliases = [.. options.GoogleServiceAccountJsonKeyAliases];
        _grantResolverType = options.GrantResolverType;
        _purchaseReads = [.. options.GrantResolverReads];
        _selfGrantingResolverType = options.SelfGrantingResolverType;
        _selfGrantingMayTouch = [.. options.SelfGrantingMayTouch];
        _selfGrantingMayRead = [.. options.SelfGrantingMayRead];
    }

    /// <summary>
    /// The aliases of the Google service account JSON: the host excludes them from the environment-variable mapping, so an alias
    /// named like a variable of <c>Iap:Google:*</c> (<c>IAP_GOOGLE_SERVICEACCOUNTJSON</c>) is one way, not two.
    /// </summary>
    IReadOnlyCollection<string> IRootConfigurationKeysModule.RootConfigurationKeys => _googleJsonKeyAliases;

    /// <summary>
    /// The 023 descriptor without a self-granting resolver; with one, <c>iap.purchase</c> on its bound, scoped per request (slice 024
    /// FR-022: an unscoped registration stays exactly 023's).
    /// </summary>
    public ModuleDescriptor Describe() =>
        _selfGrantingResolverType is null
            ? IapModuleDefinition.Describe(_purchaseReads)
            : IapModuleDefinition.Describe(_purchaseReads, _selfGrantingMayTouch, _selfGrantingMayRead);

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        // Validated at startup (IapOptionsValidator): missing or unreadable verifier keys fail the start, not the first purchase.
        services.AddOptions<IapOptions>().BindConfiguration(IapOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<IapOptions>, IapOptionsValidator>();
        var aliases = _googleJsonKeyAliases;
        services.AddSingleton(sp => new GoogleServiceAccountSource(sp.GetRequiredService<IConfiguration>(), aliases));
        services.AddSingleton<IStartupCheck>(sp => new IapSecretSourcesCheck(
            sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<GameServerOptions>(),
            sp.GetRequiredService<GoogleServiceAccountSource>().JsonKeys));
        // IapCatalog is a declared catalog (IapModuleDefinition): the platform builds and registers it (FG-018).
        // No HttpClient logging: its handlers log the request URL at Information, and the Google purchase token is a path segment of it.
        services.AddHttpClient(GooglePlayReceiptVerifier.HttpClientName, (sp, client) =>
                client.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<IapOptions>>().Value.StoreTimeoutSeconds))
            .RemoveAllLoggers();
        services.AddSingleton<IStoreReceiptVerifiers, StoreVerifiers>();

        // The limiter reads the player of the current request: IapVerification.VerifyAsync takes no player id (IapVerifyLimiter).
        services.AddHttpContextAccessor();
        services.AddSingleton<IapVerifyLimiter>();
        if (_grantResolverType is not null)
        {
            // Created per attempt with the handler (FR-041); a game's own registration of the interface without the option would
            // run without its Reads, so the module owns the registration.
            services.AddTransient(typeof(IIapGrantResolver), _grantResolverType);
        }

        if (_selfGrantingResolverType is not null)
        {
            // Slice 024 FR-024: created for the request's scope (IapPurchaseScope), the handler and the startup check; the module owns the
            // registration, like the read-only resolver's.
            services.AddTransient(typeof(IIapSelfGrantingResolver), _selfGrantingResolverType);
            var reads = _purchaseReads;
            services.AddSingleton(new IapPurchaseScopeSettings(reads));
            var resolverType = _selfGrantingResolverType;
            services.AddSingleton<IStartupCheck>(sp => new IapSelfGrantingProductsCheck(sp, resolverType));
            services.AddSingleton<IStartupCheck>(_ => new IapSelfGrantingResolverDependenciesCheck(resolverType));
        }

        // The validator refused any other value at startup; Off is the default of a missing key.
        services.AddSingleton(sp => new IapPurchaseSettings(
            IapOptions.ParseAccountBinding(sp.GetRequiredService<IOptions<IapOptions>>().Value.AccountBinding) ?? IapAccountBinding.Off));
        services.TryAddSingleton<IapMetrics>();
        services.TryAddSingleton<IIapReporter, IapReporter>();
        services.AddAggregateWireMapper<IapState, Wire.IapState>(IapAggregates.Iap, IapWireMapping.State);

        // 027 review r1 M2: the parked entries of section iap never name a resource the catalog marks hidden (the stored entries do).
        services.AddClientStateFilter<IapState>(IapAggregates.Iap, sp =>
        {
            var resources = sp.GetRequiredService<ResourceCatalog>();
            return state => IapClientViews.State(state, resources);
        });
    }

    public void MapPlayerApi(IEndpointRouteBuilder routes)
    {
        routes.MapPlayerCommand<Wire.IapPurchaseRequest, IapPurchaseCommand, IapPurchaseResult>(IapRoutes.Purchase, VerifyAsync, IapWireMapping.Purchase);
        routes.MapPlayerCommand<Wire.IapDeliverParkedRequest, IapDeliverParkedCommand, IapDeliverParkedResult>(
            IapRoutes.DeliverParked,
            _ => new IapDeliverParkedCommand(),
            IapWireMapping.Delivery);
    }

    public void MapGmApi(IEndpointRouteBuilder routes) =>
        routes.MapGmCommand<DiscardParkedBody, IapDiscardParkedCommand, IapDiscardParkedResult>(
                IapRoutes.DiscardParked,
                body => string.IsNullOrWhiteSpace(body.ParkedId)
                    ? throw new GameServerException(CoreErrorCodes.BadRequest, "parkedId is required.")
                    : new IapDiscardParkedCommand(body.ParkedId, body.Reason!))
            .WithSummary("Discard a parked purchase of the player after refunding it in the store console (grants nothing).")
            .WithGmConfirm(GmConfirm.Typed);

    /// <summary>
    /// The <c>toDomainAsync</c> of the purchase route: verification before the runner (IAP-01, slice 022), after the replay check, so
    /// a request id whose purchase already committed neither calls the store nor counts against <see cref="IapVerifyLimiter"/> (a
    /// duplicate sent while the first is still in flight is not a replay yet: it is counted and verified). The limiter is passed as
    /// the gate, so this route is counted also on a host that replaced the <see cref="IStoreReceiptVerifiers"/> registration.
    /// </summary>
    private static async Task<IapPurchaseCommand> VerifyAsync(Wire.IapPurchaseRequest request, HttpContext http)
    {
        var services = http.RequestServices;
        return new(await IapVerification.VerifyAsync(
            services.GetRequiredService<IStoreReceiptVerifiers>(),
            services.GetRequiredService<IapVerifyLimiter>(),
            request.Store,
            request.ProductId,
            request.ReceiptPayload,
            http.RequestAborted));
    }
}

/// <summary>
/// Body of <c>POST /gm/v1/players/{playerId}/iap/parked/discard</c> (slice 023 FR-008): the parked entry id (from the player's
/// <c>iap</c> aggregate) and the support reason (audit, required).
/// </summary>
public sealed record DiscardParkedBody([property: Required] string? ParkedId, string? Reason) : IGmCommandBody;

/// <summary>
/// <see cref="IStoreReceiptVerifiers"/> of the module: fakes where <see cref="IapOptions.UsesFakeVerifier(GameServerOptions)"/> is true (Development/Test,
/// the default there), the real adapters elsewhere. A fake outside <see cref="IapOptions.AllowsFakeVerifier"/> is refused here too,
/// besides the startup validator (FR-021). It is also the <see cref="IStoreCallGate"/> of the module, so
/// <see cref="IapVerification"/> counts a game route that verifies with this registry against <see cref="IapVerifyLimiter"/>.
/// </summary>
internal sealed class StoreVerifiers : IStoreReceiptVerifiers, IStoreCallGate, IDisposable
{
    private readonly Dictionary<string, IStoreReceiptVerifier> _verifiers = new(StringComparer.Ordinal);
    private readonly IapVerifyLimiter _limiter;

    public StoreVerifiers(
        IServiceProvider services,
        IOptions<IapOptions> options,
        GameServerOptions gameServer,
        GoogleServiceAccountSource googleAccount,
        IapVerifyLimiter limiter)
    {
        _limiter = limiter;
        var useFake = options.Value.UsesFakeVerifier(gameServer);
        if (useFake && !IapOptions.AllowsFakeVerifier(gameServer))
        {
            throw new GameServerStartupException(
                $"[module iap] Iap:UseFakeVerifier is true in '{gameServer.DeploymentEnvironment}'. Fix: configure the Apple/Google verifiers (IAP-01).");
        }

        IStoreReceiptVerifier[] verifiers = useFake
            ? [new FakeStoreReceiptVerifier(GooglePlayReceiptVerifier.StoreName), new FakeStoreReceiptVerifier(AppleJwsReceiptVerifier.StoreName)]
            : [Google(services, options, gameServer, googleAccount), ActivatorUtilities.CreateInstance<AppleJwsReceiptVerifier>(services)];
        foreach (var verifier in verifiers)
        {
            _verifiers[verifier.Store] = verifier;
        }

        UsesFakeVerifiers = useFake;
        Stores = [.. _verifiers.Keys.Order(StringComparer.Ordinal)];
    }

    public IReadOnlyCollection<string> Stores { get; }

    public bool UsesFakeVerifiers { get; }

    public IStoreReceiptVerifier? Find(string store) => _verifiers.GetValueOrDefault(store);

    void IStoreCallGate.Enter() => _limiter.Enter();

    /// <summary>The service account the startup validation resolved; the validator already failed the start when there is none.</summary>
    private static GooglePlayReceiptVerifier Google(
        IServiceProvider services,
        IOptions<IapOptions> options,
        GameServerOptions gameServer,
        GoogleServiceAccountSource googleAccount)
    {
        var resolution = googleAccount.Resolve(options.Value.Google);
        var account = resolution.Account ?? throw new GameServerStartupException("[module iap] " + resolution.Problem);
        return new GooglePlayReceiptVerifier(
            services.GetRequiredService<IHttpClientFactory>(),
            options,
            gameServer,
            services.GetRequiredService<IClock>(),
            services.GetRequiredService<ILogger<GooglePlayReceiptVerifier>>(),
            account);
    }

    public void Dispose()
    {
        foreach (var verifier in _verifiers.Values.OfType<IDisposable>())
        {
            verifier.Dispose();
        }
    }
}
