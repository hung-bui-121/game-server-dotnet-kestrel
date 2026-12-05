using GameServer.Modules.Economy;
using GameServer.Modules.Iap;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>FR-016, FR-017, US1-2, BC-1 (slice 015 T023): rule <c>iap.products</c> with the economy module.</summary>
public sealed class IapConfigRulesTests
{
    private const string Resources = """
        {"resources": [
          {"id": "gem", "kind": "currency", "maxQuantity": 1000000, "displayName": "Gem"},
          {"id": "sword", "kind": "item", "maxQuantity": 10, "displayName": "Sword"}
        ]}
        """;

    private const string Prefix = "[module iap] config iap.json";
    private const string KeyLine = ": the key must be \"google:{productId}\" or \"apple:{productId}\" with a product id of 1 to 128 characters. Fix: correct the key (IAP-01).";

    [Theory]
    [InlineData("gems_100")]
    [InlineData("steam:gems_100")]
    [InlineData("google:")]
    [InlineData("Google:gems_100")]
    public void A_key_without_a_known_store_or_product_id_is_one_line(string key)
    {
        Errors(Products(key, Grant("gem", 1))).ShouldBe([$"{Prefix} key '{key}'{KeyLine}"]);
    }

    [Fact]
    public void A_product_id_of_128_characters_passes_and_129_does_not()
    {
        var at = "google:" + new string('x', 128);
        var over = "google:" + new string('x', 129);

        Errors(Products(at, Grant("gem", 1))).ShouldBeEmpty();
        Errors(Products(over, Grant("gem", 1))).ShouldBe([$"{Prefix} key '{over}'{KeyLine}"]);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"grants": []}""")]
    [InlineData("""{"grants": {}}""")]
    public void Grants_must_be_a_non_empty_array(string product)
    {
        Errors("{\"products\": {\"google:p\": " + product + "}}")
            .ShouldBe([$"{Prefix} key 'google:p': 'grants' must be a non-empty array. Fix: list what the product grants (IAP-01)."]);
    }

    [Fact]
    public void An_unknown_resource_is_a_path_line()
    {
        Errors(Products("google:starter_pack", Grant("gem", 1), Grant("shield", 1))).ShouldBe(
            [$"{Prefix} at $.products['google:starter_pack'].grants[1]: resource 'shield' is not defined in resources.json. Fix: add it to resources.json or correct the grant (ECO-07, IAP-01)."]);
    }

    [Theory]
    [InlineData("0", "found 0")]
    [InlineData("1.0", "found 1.0")]
    [InlineData("1000001", "found 1000001")]
    [InlineData("\"5\"", "found \"5\"")]
    public void A_quantity_outside_1_to_max_quantity_is_one_line(string quantity, string found)
    {
        Errors("{\"products\": {\"google:gems_100\": {\"grants\": [{\"resource\": \"gem\", \"quantity\": " + quantity + "}]}}}").ShouldBe(
            [$"{Prefix} at $.products['google:gems_100'].grants[0]: 'quantity' must be an integer from 1 to 1000000 (maxQuantity of 'gem'), {found}. Fix: correct the grant (IAP-01)."]);
    }

    [Fact]
    public void Grants_of_one_resource_adding_up_past_its_max_quantity_are_one_line_on_the_product()
    {
        // Slice 023 review r1 M1: each line fits, the total cannot, so the purchase could never be delivered (not even parked).
        Errors(Products("google:swords", Grant("sword", 6), Grant("gem", 1), Grant("sword", 5))).ShouldBe(
            [$"{Prefix} key 'google:swords': the grants of 'sword' add up to 11, more than its maxQuantity 10: the purchase could never be delivered. " +
             "Fix: merge or lower the grants of that resource, or raise its maxQuantity (IAP-01)."]);
        Errors(Products("google:swords", Grant("sword", 6), Grant("sword", 4))).ShouldBeEmpty("a total at the cap fits from zero");
        Errors(Products("google:swords", Grant("sword", 11), Grant("sword", 5))).ShouldBe(
            [$"{Prefix} at $.products['google:swords'].grants[0]: 'quantity' must be an integer from 1 to 10 (maxQuantity of 'sword'), found 11. Fix: correct the grant (IAP-01)."],
            "a line over the cap is its own line and is left out of the total");
    }

    [Fact]
    public void A_total_past_long_max_value_is_over_a_max_quantity_of_long_max_value()
    {
        // Review r2 n1: the total is exact, not saturated, so it is still over the largest cap.
        const string big = """{"resources": [{"id": "big", "kind": "currency", "maxQuantity": 9223372036854775807, "displayName": "Big"}]}""";

        Check(big, Products("google:big", Grant("big", long.MaxValue), Grant("big", 1))).Errors.ShouldBe(
            [$"{Prefix} key 'google:big': the grants of 'big' add up to 9223372036854775808, more than its maxQuantity 9223372036854775807: " +
             "the purchase could never be delivered. Fix: merge or lower the grants of that resource, or raise its maxQuantity (IAP-01)."]);
        Check(big, Products("google:big", Grant("big", long.MaxValue))).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void A_missing_quantity_and_an_empty_product_id_use_the_shared_wording()
    {
        Errors("""{"products": {"apple:p": {"grants": [{"resource": "gem"}]}}}""")
            .ShouldBe([$"{Prefix} at $.products['apple:p'].grants[0]: 'quantity' is missing. Fix: correct the grant (IAP-01)."]);
        Errors(Products("apple:", Grant("gem", 1))).ShouldBe([$"{Prefix} key 'apple:'{KeyLine}"]);
    }

    [Fact]
    public void A_malformed_resources_row_gives_no_reference_line_for_that_resource()
    {
        var malformed = """{"resources": [{"id": "gem", "kind": "currency", "maxQuantity": "lots", "displayName": "Gem"}]}""";

        var report = Check(malformed, Products("google:p", Grant("gem", 5)));

        report.Errors.ShouldBe(["[module economy] config resources.json row 1: 'maxQuantity' must be an integer of at least 1, found \"lots\". Fix: set the largest quantity a player may hold (ECO-07)."]);
    }

    [Fact]
    public void An_empty_products_object_passes_and_builds_the_catalog()
    {
        var report = Check(Resources, """{"products": {}}""");

        report.Errors.ShouldBeEmpty();
        report.Catalog<IapCatalog>().Products.ShouldBeEmpty();
    }

    /// <summary>Slice 027 T013 (FR-040, US4-3): the host does not start; the line names the product, the grant and the resource.</summary>
    [Fact]
    public void A_grant_of_a_retired_resource_is_one_line_naming_product_grant_and_resource()
    {
        const string resources = """
            {"resources": [
              {"id": "gem", "kind": "currency", "maxQuantity": 1000000, "displayName": "Gem"},
              {"id": "voucher", "kind": "item", "maxQuantity": 10, "displayName": "Voucher", "retired": true}
            ]}
            """;

        Check(resources, Products("google:voucher_pack", Grant("gem", 1), Grant("voucher", 1))).Errors.ShouldBe(
        [
            $"{Prefix} at $.products['google:voucher_pack'].grants[1]: resource 'voucher' is retired in resources.json. " +
            "Fix: grant a resource that is not retired, or set \"retired\": false (ECO-07, IAP-01, FG-056).",
        ]);
    }

    /// <summary>
    /// 027 review r1 M1: <c>"Retired": true</c> retires the resource for the case-insensitive catalog while the grant rule reads the exact
    /// name; the economy rule refuses the spelling, so the host does not start (before: the purchase parked forever).
    /// </summary>
    [Theory]
    [InlineData("true")]
    [InlineData("\"yes\"")]
    public void A_grant_of_a_resource_whose_retired_flag_is_written_in_another_case_fails_the_start(string value)
    {
        var resources = $$"""
            {"resources": [
              {"id": "gem", "kind": "currency", "maxQuantity": 1000000, "displayName": "Gem"},
              {"id": "voucher", "kind": "item", "maxQuantity": 10, "displayName": "Voucher", "Retired": {{value}}}
            ]}
            """;

        Check(resources, Products("google:voucher_pack", Grant("voucher", 1))).Errors.ShouldBe(
        [
            "[module economy] config resources.json row 2: 'Retired' must be written 'retired'. Fix: rename it 'retired' (FG-056).",
        ]);
    }

    /// <summary>027 review r1 m2: paid currency keeps its ledger; a grant of a <c>"ledger": false</c> resource fails the start.</summary>
    [Fact]
    public void A_grant_of_an_unledgered_resource_is_one_line()
    {
        const string resources = """
            {"resources": [
              {"id": "gem", "kind": "currency", "maxQuantity": 1000000, "displayName": "Gem", "ledger": true},
              {"id": "earned", "kind": "currency", "maxQuantity": 1000, "displayName": "Earned", "ledger": false}
            ]}
            """;

        Check(resources, Products("google:pack", Grant("gem", 1), Grant("earned", 1))).Errors.ShouldBe(
        [
            $"{Prefix} at $.products['google:pack'].grants[1]: resource 'earned' has \"ledger\": false in resources.json, and a paid grant keeps its " +
            "ledger record. Fix: grant a resource that keeps its ledger, or remove \"ledger\": false (ECO-06, IAP-01, FG-049).",
        ]);
    }

    [Fact]
    public void Without_resources_json_no_reference_is_checked()
    {
        var report = ConfigDeclarationCheck.Check(
            TestGameConfig.FromJson(new Dictionary<string, string> { [IapCatalog.ConfigFile] = Products("google:p", Grant("anything", 5)) }), new IapModule());

        report.Errors.ShouldBeEmpty();
    }

    private static string Grant(string resource, long quantity) => $$"""{"resource": "{{resource}}", "quantity": {{quantity}}}""";

    private static string Products(string key, params string[] grants) => "{\"products\": {\"" + key + "\": {\"grants\": [" + string.Join(", ", grants) + "]}}}";

    private static IReadOnlyList<string> Errors(string iap) => Check(Resources, iap).Errors;

    private static ConfigDeclarationReport Check(string resources, string iap) =>
        ConfigDeclarationCheck.Check(
            TestGameConfig.FromJson(new Dictionary<string, string> { [ResourceCatalog.ConfigFile] = resources, [IapCatalog.ConfigFile] = iap }),
            new EconomyModule(),
            new IapModule());
}
