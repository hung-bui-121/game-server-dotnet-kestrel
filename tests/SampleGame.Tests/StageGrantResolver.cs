using GameServer.Modules.Iap;

namespace SampleGame.Tests;

/// <summary>
/// Test-only <see cref="IIapGrantResolver"/> (slice 023 FR-048; the sample host registers none): <c>gems_100</c> grants 100 gems per
/// unlocked stage of the sample <c>progression</c> aggregate (a chapter-like value) plus 500 gold the first time the player buys the
/// product; other products keep their <c>iap.json</c> grants. <see cref="ResolverProbe"/> counts the calls and can force an answer.
/// </summary>
public sealed class StageGrantResolver(ResolverProbe probe) : IIapGrantResolver
{
    public const string Product = "gems_100";
    public const long GemsPerStage = 100;
    public const long FirstTimeGold = 500;

    public ValueTask<IReadOnlyList<IapGrant>?> ResolveAsync(IapGrantRequest request, IIapGrantContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        probe.Called(context.NewSeed("probe"));
        if (probe.Answer is { } answer)
        {
            return ValueTask.FromResult<IReadOnlyList<IapGrant>?>(answer);
        }

        if (request.Purchase.ProductId != Product)
        {
            return ValueTask.FromResult<IReadOnlyList<IapGrant>?>(null);
        }

        var stage = context.Get<ProgressionState>(SampleGameAggregates.Progression).Stage;
        List<IapGrant> grants = [new IapGrant("gem", GemsPerStage * stage)];
        if (context.PurchaseCount(request.Purchase.Store, request.Purchase.ProductId) == 0)
        {
            grants.Add(new IapGrant("gold", FirstTimeGold));
        }

        return ValueTask.FromResult<IReadOnlyList<IapGrant>?>(grants);
    }
}

/// <summary>Calls of <see cref="StageGrantResolver"/> and an optional forced answer (a broken resolver, then its fix).</summary>
public sealed class ResolverProbe
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    /// <summary>The seed the resolver got for purpose <c>probe</c> on its last call.</summary>
    public long LastSeed { get; private set; }

    /// <summary>When set, the resolver answers this for every product (null: its own rule).</summary>
    public IReadOnlyList<IapGrant>? Answer { get; set; }

    public void Called(long seed)
    {
        LastSeed = seed;
        Interlocked.Increment(ref _calls);
    }
}
