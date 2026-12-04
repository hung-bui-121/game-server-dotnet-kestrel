using GameServer.Commands;
using GameServer.Config;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;

namespace SampleGame;

/// <summary>
/// The sample's self-granting IAP resolver (slice 024 FR-060): a product of <c>stage_packs.json</c> grants
/// <c>gemPerStage × stage</c> gems (plus its potions) for the player's unlocked stage, written by game code inside <c>iap.purchase</c>.
/// The plan touches only what the pack grants (<see cref="EconomyAggregates.TouchesFor"/>) and reads <c>progression</c>; the host
/// declares that bound with <c>UseSelfGrantingResolver&lt;StagePackResolver&gt;(mayTouch: [wallet, inventory], mayRead: [progression])</c>.
/// </summary>
public sealed class StagePackResolver(StagePackCatalog packs, ResourceCatalog resources) : IIapSelfGrantingResolver
{
    public const string Gem = "gem";
    public const string Potion = "potion";

    public IapGrantPlan? Plan(string store, string productId, IGameConfig config) =>
        packs.Find(store, productId) is { } pack
            ? new IapGrantPlan(EconomyAggregates.TouchesFor(resources, Resources(pack)), [SampleGameAggregates.Progression])
            : null;

    public IEnumerable<IapProductKey> Products(IGameConfig config) =>
        packs.Packs.Keys.Select(key => new IapProductKey(key[..key.IndexOf(':', StringComparison.Ordinal)], key[(key.IndexOf(':', StringComparison.Ordinal) + 1)..]));

    public ValueTask<IapSelfGrantOutcome> GrantAsync(IapSelfGrantRequest request, ICommandContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        var pack = packs.Find(request.Purchase.Store, request.Purchase.ProductId)
            ?? throw new InvalidOperationException($"No stage pack '{request.Purchase.Store}:{request.Purchase.ProductId}' although Plan answered for it.");
        var stage = context.Get<ProgressionState>(SampleGameAggregates.Progression).Stage;
        List<IapGrant> granted = [new IapGrant(Gem, pack.GemPerStage * stage)];
        if (pack.Potion > 0)
        {
            granted.Add(new IapGrant(Potion, pack.Potion));
        }

        foreach (var line in granted)
        {
            if (EconomyOperations.Grant(context, resources, line.Resource, line.Quantity, request.Ledger) is { } refused)
            {
                // Nothing commits: the store keeps the purchase unacknowledged and presents it again once there is room.
                return ValueTask.FromResult(IapSelfGrantOutcome.Reject(refused));
            }
        }

        return ValueTask.FromResult(IapSelfGrantOutcome.Ok(granted));
    }

    private static string[] Resources(StagePack pack) => pack.Potion > 0 ? [Gem, Potion] : [Gem];
}
