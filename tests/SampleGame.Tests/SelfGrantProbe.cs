using GameServer.Commands;
using GameServer.Config;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using SampleGame.Adapters;

namespace SampleGame.Tests;

/// <summary>
/// Plans, counters and an optional forced answer of <see cref="ProbeSelfGrantingResolver"/> (slice 024 tests). Default plans:
/// <c>google:cash_pack</c> (wallet; reads progression) and <c>google:item_pack</c> (wallet, inventory; reads progression).
/// </summary>
public sealed class SelfGrantProbe
{
    public const string CashPack = "cash_pack";
    public const string ItemPack = "item_pack";
    public const long GemsPerStage = 100;

    private int _planCalls;
    private int _grantCalls;

    public Dictionary<string, IapGrantPlan> Plans { get; } = new(StringComparer.Ordinal)
    {
        ["google:" + CashPack] = new([EconomyAggregates.Wallet], [SampleGameAggregates.Progression]),
        ["google:" + ItemPack] = new([EconomyAggregates.Wallet, EconomyAggregates.Inventory], [SampleGameAggregates.Progression]),
    };

    /// <summary>Products whose <c>Plan</c> throws the given exception (startup check, 024 review N1).</summary>
    public Dictionary<string, Exception> PlanThrows { get; } = new(StringComparer.Ordinal);

    /// <summary>
    /// Answers of the next <c>Plan</c> calls, in order, before <see cref="Plans"/> (a non-pure resolver, 024 review N4); empty = <see cref="Plans"/>.
    /// </summary>
    public Queue<IapGrantPlan?> NextPlans { get; } = new();

    /// <summary>What <c>Products</c> lists; null lists the keys of <see cref="Plans"/>.</summary>
    public IReadOnlyList<IapProductKey>? Products { get; set; }

    /// <summary>Thrown by <c>Products</c> when set.</summary>
    public Exception? ProductsThrows { get; set; }

    /// <summary>The resolver's answer when set (else: gems per stage, a sword for an item pack, a refusal as <c>Reject</c>).</summary>
    public Func<IapSelfGrantRequest, ICommandContext, ValueTask<IapSelfGrantOutcome>>? Grant { get; set; }

    public int PlanCalls => Volatile.Read(ref _planCalls);

    public int GrantCalls => Volatile.Read(ref _grantCalls);

    public List<IapSelfGrantRequest> Requests { get; } = [];

    public void Planned() => Interlocked.Increment(ref _planCalls);

    public void Granting(IapSelfGrantRequest request)
    {
        Interlocked.Increment(ref _grantCalls);
        lock (Requests)
        {
            Requests.Add(request);
        }
    }
}

/// <summary>A test-only self-granting resolver driven by <see cref="SelfGrantProbe"/>.</summary>
public sealed class ProbeSelfGrantingResolver(SelfGrantProbe probe, ResourceCatalog resources) : IIapSelfGrantingResolver
{
    public IapGrantPlan? Plan(string store, string productId, IGameConfig config)
    {
        probe.Planned();
        var key = store + ":" + productId;
        if (probe.PlanThrows.TryGetValue(key, out var ex))
        {
            throw ex;
        }

        lock (probe.NextPlans)
        {
            if (probe.NextPlans.TryDequeue(out var next))
            {
                return next;
            }
        }

        return probe.Plans.GetValueOrDefault(key);
    }

    public IEnumerable<IapProductKey> Products(IGameConfig config)
    {
        if (probe.ProductsThrows is { } ex)
        {
            throw ex;
        }

        return probe.Products ?? probe.Plans.Keys.Select(k => new IapProductKey(k[..k.IndexOf(':', StringComparison.Ordinal)], k[(k.IndexOf(':', StringComparison.Ordinal) + 1)..])).ToArray();
    }

    public async ValueTask<IapSelfGrantOutcome> GrantAsync(IapSelfGrantRequest request, ICommandContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        probe.Granting(request);
        if (probe.Grant is { } grant)
        {
            return await grant(request, context);
        }

        var stage = context.Get<ProgressionState>(SampleGameAggregates.Progression).Stage;
        List<IapGrant> granted = [new IapGrant("gem", SelfGrantProbe.GemsPerStage * stage)];
        if (request.Plan.Touches.Contains(EconomyAggregates.Inventory))
        {
            granted.Add(new IapGrant("sword", 1));
        }

        foreach (var line in granted)
        {
            if (EconomyOperations.Grant(context, resources, line.Resource, line.Quantity, request.Ledger) is { } refused)
            {
                return IapSelfGrantOutcome.Reject(refused);
            }
        }

        return IapSelfGrantOutcome.Ok(granted);
    }
}

/// <summary>A self-granting resolver whose constructor throws (startup check test).</summary>
public sealed class BrokenSelfGrantingResolver : IIapSelfGrantingResolver
{
    public BrokenSelfGrantingResolver() => throw new InvalidOperationException("broken constructor");

    public IapGrantPlan? Plan(string store, string productId, IGameConfig config) => null;

    public IEnumerable<IapProductKey> Products(IGameConfig config) => [];

    public ValueTask<IapSelfGrantOutcome> GrantAsync(IapSelfGrantRequest request, ICommandContext context) => ValueTask.FromResult(IapSelfGrantOutcome.Ok([]));
}

/// <summary>A self-granting resolver that takes the command runner (startup dependency rule, 024 review N2).</summary>
public sealed class RunnerTakingSelfGrantingResolver(GameServer.Platform.Commands.ICommandRunner runner) : IIapSelfGrantingResolver
{
    public GameServer.Platform.Commands.ICommandRunner Runner { get; } = runner;

    public IapGrantPlan? Plan(string store, string productId, IGameConfig config) => null;

    public IEnumerable<IapProductKey> Products(IGameConfig config) => [];

    public ValueTask<IapSelfGrantOutcome> GrantAsync(IapSelfGrantRequest request, ICommandContext context) => ValueTask.FromResult(IapSelfGrantOutcome.Ok([]));
}

/// <summary>An <see cref="IIapReporter"/> that records the self-grant rejections (and ignores the rest).</summary>
public sealed class RecordingIapReporter : IIapReporter
{
    public List<string> Rejections { get; } = [];

    public void ProductNotConfigured(string store, string productId)
    {
    }

    public void ParkingFull(string playerId, string store, string productId, string transactionId)
    {
    }

    public void ParkedResourceUnknown(string playerId, string parkedId, string resource)
    {
    }

    public void SelfGrantRejected(string playerId, string store, string productId, string transactionId, string code) =>
        Rejections.Add($"{playerId} {store}:{productId} {transactionId} {code}");
}
