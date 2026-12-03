using GameServer.Routing;

namespace GameServer.Modules.Iap;

/// <summary>
/// Routes of the IAP module (FG-026): the purchase command (receipt verified before the runner, IAP-01), the delivery of parked
/// purchases (Player) and their discard by support (GM) (slice 023 FR-006, FR-008).
/// </summary>
public static class IapRoutes
{
    public const string PurchaseTemplate = "/api/v1/iap/purchase";
    public const string DeliverParkedTemplate = "/api/v1/iap/parked/deliver";
    public const string DiscardParkedTemplate = "/gm/v1/players/{playerId}/iap/parked/discard";

    public static RouteDeclaration Purchase { get; } = RouteDeclaration.Command(IapPurchaseHandler.Descriptor, PurchaseTemplate);

    public static RouteDeclaration DeliverParked { get; } = RouteDeclaration.Command(IapDeliverParkedHandler.Descriptor, DeliverParkedTemplate);

    public static RouteDeclaration DiscardParked { get; } = RouteDeclaration.Command(IapDiscardParkedHandler.Descriptor, DiscardParkedTemplate);

    public static IReadOnlyList<RouteDeclaration> All { get; } = [Purchase, DeliverParked, DiscardParked];
}
