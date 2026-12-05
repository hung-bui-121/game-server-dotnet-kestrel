using GameServer.Aggregates;
using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Platform.Web.Aggregates;
using Microsoft.Extensions.DependencyInjection;

namespace SampleGame.Tests;

/// <summary>
/// Slice 027 T002 (SC-006, FR-018): the stored compact bytes of <c>wallet</c> / <c>inventory</c> states without hidden resources and
/// the bytes of their sections, pinned on <c>v0.8.0</c> (+ 025) before the hidden members exist. An account that holds no hidden
/// resource must keep storing and sending exactly these bytes. Section payloads are pinned as lowercase hex text (the golden harness
/// compares text).
/// </summary>
public sealed class EconomyStatePinTests
{
    private const string Fixtures = "tests/SampleGame.Tests/Fixtures/";

    public static TheoryData<string> Cases => ["wallet", "wallet-empty", "inventory", "inventory-empty"];

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_stored_compact_state_is_byte_identical_to_v080(string name)
    {
        var (descriptor, state) = Case(name);

        var json = System.Text.Encoding.UTF8.GetString(AggregateDocumentSerializer.SerializeState(state, descriptor));

        GoldenFiles.Match($"{Fixtures}economy-state-v080.{name}.json", json);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void The_section_payload_is_byte_identical_to_v080(string name)
    {
        var (descriptor, state) = Case(name);

        var payload = Mappers().ToPayload(descriptor.AggregateId, state);

        GoldenFiles.Match($"{Fixtures}economy-section-v080.{name}.hex", Convert.ToHexStringLower(payload.Span));
    }

    private static (PlayerAggregateDescriptor Descriptor, object State) Case(string name) => name switch
    {
        "wallet" => (EconomyAggregates.WalletDescriptor, new WalletState { Balances = Ordinal(("gold", 5), ("gem", 2)) }),
        "wallet-empty" => (EconomyAggregates.WalletDescriptor, new WalletState()),
        "inventory" => (EconomyAggregates.InventoryDescriptor, new InventoryState { Items = Ordinal(("potion", 3)) }),
        "inventory-empty" => (EconomyAggregates.InventoryDescriptor, new InventoryState()),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "unknown pin case"),
    };

    private static Dictionary<string, long> Ordinal(params (string Key, long Value)[] entries)
    {
        var values = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var (key, value) in entries)
        {
            values[key] = value;
        }

        return values;
    }

    private static AggregateWireMapperRegistry Mappers()
    {
        var services = new ServiceCollection();
        new EconomyModule().ConfigureServices(services, new ModuleContext("sample", "dev", "Development"));
        using var provider = services.BuildServiceProvider();
        return new AggregateWireMapperRegistry(provider.GetServices<IAggregateWireMapper>());
    }
}
