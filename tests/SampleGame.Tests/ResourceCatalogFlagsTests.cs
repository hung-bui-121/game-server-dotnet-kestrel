using GameServer.Config;
using GameServer.Modules;
using GameServer.Modules.Economy;
using GameServer.Platform.Tests.Infrastructure;
using GameServer.TestKit;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 027 T010, T013 (FR-001, FR-004): the resource flags <c>clientVisible</c>, <c>ledger</c>, <c>retired</c> as the catalog loads them
/// and as the cross-file view <see cref="ResourceReferences"/> reads them.
/// </summary>
public sealed class ResourceCatalogFlagsTests
{
    private const string Rows = """
        {"resources": [
          {"id": "gold", "kind": "currency", "maxQuantity": 100, "displayName": "Gold"},
          {"id": "stat", "kind": "currency", "maxQuantity": 100, "displayName": "Stat", "clientVisible": false, "ledger": false},
          {"id": "old", "kind": "item", "maxQuantity": 10, "displayName": "Old", "retired": true}
        ]}
        """;

    /// <summary><see cref="Rows"/> plus a row whose flag is not a boolean: the rule fails the start, so only the rules read it.</summary>
    private const string RowsWithOdd = """
        {"resources": [
          {"id": "gold", "kind": "currency", "maxQuantity": 100, "displayName": "Gold"},
          {"id": "old", "kind": "item", "maxQuantity": 10, "displayName": "Old", "retired": true},
          {"id": "odd", "kind": "item", "maxQuantity": 10, "displayName": "Odd", "retired": "yes"}
        ]}
        """;

    [Fact]
    public void A_row_without_flags_loads_the_defaults()
    {
        var gold = Catalog().Find("gold")!;

        (gold.ClientVisible, gold.Ledger, gold.Retired).ShouldBe((true, true, false));
        gold.ShouldBe(new ResourceDefinition("gold", ResourceKind.Currency, 100, "Gold"));
    }

    [Fact]
    public void Flags_load_as_written()
    {
        var catalog = Catalog();

        var stat = catalog.Find("stat")!;
        (stat.ClientVisible, stat.Ledger, stat.Retired).ShouldBe((false, false, false));
        var old = catalog.Find("old")!;
        (old.ClientVisible, old.Ledger, old.Retired).ShouldBe((true, true, true));
    }

    /// <summary>
    /// 027 review r1 M1: the catalog would read <c>ClientVisible</c> / <c>Retired</c> case-insensitively while the cross-file rules read the
    /// exact names, so a flag in another case is a config error at startup and no catalog is built.
    /// </summary>
    [Fact]
    public void A_flag_in_another_case_is_a_config_error_at_startup()
    {
        const string upper = """
            {"resources": [{"id": "upper", "kind": "item", "maxQuantity": 10, "displayName": "Upper", "ClientVisible": false, "Retired": true}]}
            """;

        var report = ConfigDeclarationCheck.Check(TestGameConfig.FromJson(new Dictionary<string, string> { [ResourceCatalog.ConfigFile] = upper }), new EconomyModule());

        report.Errors.ShouldBe(
        [
            "[module economy] config resources.json row 1: 'ClientVisible' must be written 'clientVisible'. Fix: rename it 'clientVisible' (FG-017).",
            "[module economy] config resources.json row 1: 'Retired' must be written 'retired'. Fix: rename it 'retired' (FG-056).",
        ]);
        report.TryGetCatalog<ResourceCatalog>(out _).ShouldBeFalse();
    }

    [Fact]
    public void Is_retired_is_true_only_for_a_well_formed_row_saying_true()
    {
        Probe("""{"ask": ["old", "gold", "odd", "missing"], "grants": [], "prices": []}""")
            .ShouldBe([Line("$.ask[0]", "'old' is retired", "probe")], "a non-boolean flag is reported once, by the economy rule");
    }

    [Fact]
    public void A_grant_line_of_a_retired_resource_is_an_error_only_with_a_retired_fix()
    {
        Probe("""{"ask": [], "grants": [{"resource": "old", "quantity": 1}], "prices": [{"resource": "old", "quantity": 1}]}""")
            .ShouldBe([Line("$.grants[0]", "resource 'old' is retired in resources.json", "retired fix")], "a price or debit line names a retired resource freely");
    }

    [Fact]
    public void An_unknown_resource_gives_the_unknown_line_not_the_retired_one()
    {
        Probe("""{"ask": [], "grants": [{"resource": "missing", "quantity": 1}], "prices": []}""")
            .ShouldBe([Line("$.grants[0]", "resource 'missing' is not defined in resources.json", "unknown fix")]);
    }

    private static ResourceCatalog Catalog() =>
        ResourceCatalog.Load(TestGameConfig.FromJson(new Dictionary<string, string> { [ResourceCatalog.ConfigFile] = Rows }));

    private static string Line(string path, string problem, string fix) => $"[module probe] config probe.json at {path}: {problem}. Fix: {fix}.";

    /// <summary>Runs rule <c>probe.lines</c> on <c>probe.json</c> next to <see cref="RowsWithOdd"/>: grants pass a retired fix, prices do not.</summary>
    private static IReadOnlyList<string> Probe(string probe)
    {
        var config = TestGameConfig.FromJson(new Dictionary<string, string> { [ResourceCatalog.ConfigFile] = RowsWithOdd, ["probe.json"] = probe });
        var module = new DescriptorModule(new ModuleDescriptor
        {
            Name = "probe",
            ConfigFiles = [ConfigFileDeclaration.Required("probe.json", new ConfigRule("probe.lines", CheckProbe))],
        });
        return ConfigDeclarationCheck.Check(config, new EconomyModule(), module).Errors
            .Where(e => !e.StartsWith("[module economy]", StringComparison.Ordinal))
            .ToArray();
    }

    private static void CheckProbe(ConfigContext context)
    {
        var references = ResourceReferences.Read(context);
        var root = context.Json("probe.json");
        var index = 0;
        foreach (var ask in root.GetProperty("ask").EnumerateArray())
        {
            var at = ConfigLocation.Path(ConfigJson.PathOf("ask", index++));
            if (references.IsRetired(ask.GetString()!))
            {
                context.Problems.Error(at, $"'{ask.GetString()}' is retired", "probe");
            }
        }

        index = 0;
        foreach (var grant in root.GetProperty("grants").EnumerateArray())
        {
            references.CheckLine(
                grant, "quantity", ConfigLocation.Path(ConfigJson.PathOf("grants", index++)), context.Problems, capAtMaxQuantity: true, "fix", "unknown fix", "retired fix");
        }

        index = 0;
        foreach (var price in root.GetProperty("prices").EnumerateArray())
        {
            references.CheckLine(price, "quantity", ConfigLocation.Path(ConfigJson.PathOf("prices", index++)), context.Problems, capAtMaxQuantity: false, "fix", "unknown fix");
        }
    }
}
