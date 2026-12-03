using System.ComponentModel.DataAnnotations;
using GameServer.Config;
using GameServer.Errors;
using GameServer.Platform;
using GameServer.Platform.Web.Aggregates;
using GameServer.Platform.Web.Commands;
using GameServer.Platform.Web.Endpoints;
using GameServer.Platform.Web.Routing;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Wire = GameServer.Modules.Iap.Protocol.V1;

namespace GameServer.Modules.Iap;

/// <summary>
/// Framework IAP module (IAP-01, IAP-02, SMP-04): the endpoint verifies the receipt with the store <b>before</b> running
/// the command (no outbound call inside the transaction), then <c>iap.purchase</c> grants once per external reference. A paid
/// purchase whose goods do not fit is parked in the <c>iap</c> section (slice 023): <c>iap.deliver_parked</c> (Player) delivers it,
/// <c>iap.discard_parked</c> (GM) removes it after a refund.
/// </summary>
public sealed class IapModule : IGameModule, IPlayerApiModule, IGmApiModule
{
    public const string PurchaseRoute = IapRoutes.PurchaseTemplate;
    public const string DeliverParkedRoute = IapRoutes.DeliverParkedTemplate;
    public const string DiscardParkedRoute = IapRoutes.DiscardParkedTemplate;

    public ModuleDescriptor Describe() => IapModuleDefinition.Describe();

    public void ConfigureServices(IServiceCollection services, ModuleContext context)
    {
        // Validated at startup (IapOptionsValidator): missing or unreadable verifier keys fail the start, not the first purchase.
        services.AddOptions<IapOptions>().BindConfiguration(IapOptions.SectionName).ValidateOnStart();
        services.AddSingleton<IValidateOptions<IapOptions>, IapOptionsValidator>();
        // IapCatalog is a declared catalog (IapModuleDefinition): the platform builds and registers it (FG-018).
        services.AddHttpClient(GooglePlayReceiptVerifier.HttpClientName, (sp, client) =>
            client.Timeout = TimeSpan.FromSeconds(sp.GetRequiredService<IOptions<IapOptions>>().Value.StoreTimeoutSeconds));
        services.AddSingleton<IStoreReceiptVerifiers, StoreVerifiers>();
        services.TryAddSingleton<IapMetrics>();
        services.TryAddSingleton<IIapReporter, IapReporter>();
        services.AddAggregateWireMapper<IapState, Wire.IapState>(IapAggregates.Iap, IapWireMapping.State);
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

    /// <summary>The <c>toDomainAsync</c> of the purchase route: verification before the runner (IAP-01, slice 022).</summary>
    private static async Task<IapPurchaseCommand> VerifyAsync(Wire.IapPurchaseRequest request, HttpContext http) =>
        new(await IapVerification.VerifyAsync(
            http.RequestServices.GetRequiredService<IStoreReceiptVerifiers>(),
            request.Store,
            request.ProductId,
            request.ReceiptPayload,
            http.RequestAborted));
}

/// <summary>
/// Body of <c>POST /gm/v1/players/{playerId}/iap/parked/discard</c> (slice 023 FR-008): the parked entry id (from the player's
/// <c>iap</c> aggregate) and the support reason (audit, required).
/// </summary>
public sealed record DiscardParkedBody([property: Required] string? ParkedId, string? Reason) : IGmCommandBody;

/// <summary>
/// <see cref="IStoreReceiptVerifiers"/> of the module: fakes where <see cref="IapOptions.UsesFakeVerifier"/> is true (Development/Test,
/// the default there), the real adapters elsewhere. A fake outside <see cref="IapOptions.AllowsFakeVerifier"/> is refused here too,
/// besides the startup validator (FR-021).
/// </summary>
internal sealed class StoreVerifiers : IStoreReceiptVerifiers, IDisposable
{
    private readonly Dictionary<string, IStoreReceiptVerifier> _verifiers = new(StringComparer.Ordinal);

    public StoreVerifiers(IServiceProvider services, IOptions<IapOptions> options, GameServerOptions gameServer)
    {
        var useFake = options.Value.UsesFakeVerifier(gameServer);
        if (useFake && !IapOptions.AllowsFakeVerifier(gameServer))
        {
            throw new GameServerStartupException(
                $"[module iap] Iap:UseFakeVerifier is true in '{gameServer.DeploymentEnvironment}'. Fix: configure the Apple/Google verifiers (IAP-01).");
        }

        IStoreReceiptVerifier[] verifiers = useFake
            ? [new FakeStoreReceiptVerifier(GooglePlayReceiptVerifier.StoreName), new FakeStoreReceiptVerifier(AppleJwsReceiptVerifier.StoreName)]
            : [ActivatorUtilities.CreateInstance<GooglePlayReceiptVerifier>(services), ActivatorUtilities.CreateInstance<AppleJwsReceiptVerifier>(services)];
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

    public void Dispose()
    {
        foreach (var verifier in _verifiers.Values.OfType<IDisposable>())
        {
            verifier.Dispose();
        }
    }
}
