using System.Text.Json.Nodes;
using GameServer.Aggregates;
using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Platform.Aggregates;
using GameServer.Platform.Diagnostics;
using GameServer.Platform.Persistence;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.Platform.Web.Aggregates;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 027 T002 (SC-006, FR-018): the stored compact bytes of <c>wallet</c> / <c>inventory</c> states without hidden resources and
/// the bytes of their sections, pinned on <c>v0.8.0</c> (+ 025) before the hidden members exist. An account that holds no hidden
/// resource must keep storing and sending exactly these bytes. Section payloads are pinned as lowercase hex text (the golden harness
/// compares text). r3 close review M2: the envelope's <c>schemaVersion</c> is 2 since 027, so a stored document is identical to
/// <c>v0.8.0</c> except that number; a <c>v0.8.0</c> document reads through the identity upgrader 1 → 2.
/// </summary>
public sealed class EconomyStatePinTests
{
    private const string Fixtures = "tests/SampleGame.Tests/Fixtures/";
    private const string PlayerId = "p_pin";
    private const long StoredRev = 3;
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 0, 0, 0, TimeSpan.Zero);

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

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_v080_document_reads_through_the_upgrader_and_is_rewritten_identical_except_schemaVersion(string name)
    {
        var (descriptor, state) = Case(name);
        var stateJson = AggregateDocumentSerializer.SerializeState(state, descriptor);
        using var metrics = new PlatformMetrics();

        var loaded = new AggregateDocumentSerializer(metrics).Load(descriptor, PlayerId, Document(descriptor, version: 1, stateJson));
        var (rewritten, _) = AggregateDocumentSerializer.BuildDocument(loaded, loaded.StateJson, StoredRev + 1, Now);

        descriptor.SchemaVersion.ShouldBe(EconomyAggregates.SchemaVersion);
        EconomyAggregates.SchemaVersion.ShouldBe(2);
        (loaded.StoredSchemaVersion, loaded.Upgraded, loaded.Rev).ShouldBe((1, true, StoredRev));
        loaded.StateJson.ShouldBe(stateJson, "the upgrader 1 → 2 changes no member");
        rewritten["schemaVersion"]!.GetValue<int>().ShouldBe(2);
        rewritten["state"]!.ToJsonString().ShouldBe(System.Text.Encoding.UTF8.GetString(stateJson));
    }

    /// <summary>
    /// The reason for the bump: a <c>v0.8.0</c> server (its registration: version 1, no upgrader) refuses a version 2 document with
    /// <c>AGGREGATE_VERSION_AHEAD</c> instead of reading it and dropping the hidden member at its next write.
    /// </summary>
    [Theory]
    [MemberData(nameof(Cases))]
    public void A_v080_registration_refuses_a_version_2_document_as_version_ahead(string name)
    {
        var (descriptor, state) = Case(name);
        PlayerAggregateDescriptor v080 = descriptor.AggregateId == EconomyAggregates.Wallet
            ? new PlayerAggregateDescriptor<WalletState>(EconomyAggregates.Wallet, 1, true, () => new WalletState()) { StateFormat = StateFormat.Compact }
            : new PlayerAggregateDescriptor<InventoryState>(EconomyAggregates.Inventory, 1, true, () => new InventoryState()) { StateFormat = StateFormat.Compact };
        using var metrics = new PlatformMetrics();

        var read = new AggregateDocumentSerializer(metrics)
            .TryLoad(v080, PlayerId, Document(descriptor, version: 2, AggregateDocumentSerializer.SerializeState(state, descriptor)), out _, out var failure);

        read.ShouldBeFalse();
        (failure!.Reason, failure.StoredSchemaVersion).ShouldBe((AggregateReadFailureReason.VersionAhead, 2));
    }

    private static StoredDocument Document(PlayerAggregateDescriptor descriptor, int version, byte[] stateJson) =>
        new(
            AggregateDocumentSerializer.KeyFor(descriptor, PlayerId),
            new JsonObject
            {
                ["schemaVersion"] = version,
                ["rev"] = StoredRev,
                ["updatedAtUtc"] = AggregateDocumentSerializer.FormatTime(Now),
                ["state"] = JsonNode.Parse(stateJson),
            },
            handle: null);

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
