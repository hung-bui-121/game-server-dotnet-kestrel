using GameServer.Actors;
using GameServer.Routing;

namespace GameServer.Modules.Economy;

/// <summary>
/// GM routes of the economy module (FG-026): resource adjustment (command) and resource options. The ledger is an analytics
/// stream since slice 019 (FR-011): no GM route reads it.
/// </summary>
public static class EconomyRoutes
{
    public const string AdjustTemplate = "/gm/v1/players/{playerId}/resources/adjust";
    public const string ResourceOptionsTemplate = "/gm/v1/economy/resources";

    public static RouteDeclaration Adjust { get; } = RouteDeclaration.Command(AdjustResourceHandler.Descriptor, AdjustTemplate);

    /// <summary>
    /// The resource catalog as GM options (slice 017): value = resource id, label = display name. Permission <c>gm.access</c>:
    /// an option route needs <c>gm.access</c> or the permission of the command it serves (startup check, review r1 m2).
    /// </summary>
    public static RouteDeclaration ResourceOptions { get; } =
        RouteDeclaration.Get("economy.resource_options", ResourceOptionsTemplate, SecurityProfile.Gm, RouteSurface.GmApi, EconomyPermissions.GmAccess);

    public static IReadOnlyList<RouteDeclaration> All { get; } = [Adjust, ResourceOptions];
}
