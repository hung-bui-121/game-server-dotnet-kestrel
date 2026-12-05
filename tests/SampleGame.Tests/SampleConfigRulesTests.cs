using GameServer.Modules.Economy;
using SampleGame.Adapters;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// FR-070, US1-3, US6-1 (slice 015 T024): rules <c>sample.battle</c> and <c>sample.shop</c> with the economy module; rule
/// <c>sample.account</c> of the optional <c>account.json</c> (slice 016 T063, errors-and-report-lines §4.3); rule
/// <c>sample.stage_packs</c> of the optional <c>stage_packs.json</c> (slice 024 T050, FR-060).
/// </summary>
public sealed class SampleConfigRulesTests
{
    private const string Resources = """
        {"resources": [
          {"id": "gold", "kind": "currency", "maxQuantity": 1000000000, "displayName": "Gold"},
          {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"}
        ]}
        """;

    private const string Shop = """{"items": {"potion_pack": {"price": {"resource": "gold", "amount": 60}, "grant": {"resource": "potion", "quantity": 1}}}}""";

    private const string Battle = "[module sample.game] config battle.json";
    private const string ShopLine = "[module sample.game] config shop.json";
    private const string AccountLine = "[module sample.game] config account.json";
    private const string StagePacksLine = "[module sample.game] config stage_packs.json";

    private const string WithGem = """
        {"resources": [
          {"id": "gold", "kind": "currency", "maxQuantity": 1000000000, "displayName": "Gold"},
          {"id": "gem", "kind": "currency", "maxQuantity": 1000, "displayName": "Gem"},
          {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"}
        ]}
        """;

    private const string WithFlags = """
        {"resources": [
          {"id": "gold", "kind": "currency", "maxQuantity": 1000000000, "displayName": "Gold"},
          {"id": "trophy", "kind": "currency", "maxQuantity": 100, "displayName": "Trophy"},
          {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"},
          {"id": "old_key", "kind": "item", "maxQuantity": 10, "displayName": "Old key", "retired": true}
        ]}
        """;

    private const string RetiredLine = "resource 'old_key' is retired in resources.json. Fix: grant a resource that is not retired, or set \"retired\": false (ECO-07, FG-056).";

    [Theory]
    [InlineData("""{"steam:pack": {"gemPerStage": 1}}""", "the key must be \"google:{productId}\" or \"apple:{productId}\" with a product id of 1 to 128 characters")]
    [InlineData("""{"google:pack": {"gemPerStage": 0}}""", "'gemPerStage' must be an integer from 1 to 1000, found 0")]
    [InlineData("""{"google:pack": {"gemPerStage": 1001}}""", "'gemPerStage' must be an integer from 1 to 1000, found 1001")]
    [InlineData("""{"google:pack": {}}""", "gemPerStage")]
    [InlineData("""{"google:pack": {"gemPerStage": 1, "potion": 1000}}""", "'potion' must be an integer from 0 to 999, found 1000")]
    [InlineData("""{"google:pack": 5}""", "write each pack as")]
    public void Stage_packs_are_checked_against_product_keys_and_the_resource_caps(string packs, string problem)
    {
        var line = Errors(resources: WithGem, stagePacks: $$"""{"packs": {{packs}}}""").ShouldHaveSingleItem();

        line.ShouldStartWith(StagePacksLine);
        line.ShouldContain(problem);
    }

    [Fact]
    public void A_stage_pack_that_could_never_be_granted_at_the_highest_stage_is_refused()
    {
        // 024 review N5: maxStage 3 and a gem cap of 1000 allow at most 333 gems per stage.
        const string battle = """
            {"maxStage": 3, "stages": [
              {"stage": 1, "xp": 0, "rewards": [], "drops": []},
              {"stage": 2, "xp": 0, "rewards": [], "drops": []},
              {"stage": 3, "xp": 0, "rewards": [], "drops": []}
            ]}
            """;

        Errors(battle: battle, resources: WithGem, stagePacks: """{"packs": {"google:pack": {"gemPerStage": 333}}}""").ShouldBeEmpty();
        var line = Errors(battle: battle, resources: WithGem, stagePacks: """{"packs": {"google:pack": {"gemPerStage": 334}}}""").ShouldHaveSingleItem();

        line.ShouldStartWith(StagePacksLine);
        line.ShouldContain(
            "gemPerStage 334 times maxStage 3 (battle.json) is over the gem maxQuantity 1000 of resources.json: a purchase at the highest stage " +
            "could never be granted. Fix: lower gemPerStage or raise the gem maxQuantity.");
    }

    [Fact]
    public void Stage_packs_may_be_absent_and_a_valid_file_builds_the_catalog()
    {
        Errors(resources: WithGem).ShouldBeEmpty();
        Errors(resources: WithGem, stagePacks: """{"packs": {"google:stage_pack": {"gemPerStage": 100}, "apple:stage_bundle": {"gemPerStage": 5, "potion": 0}}}""")
            .ShouldBeEmpty();
        Errors(resources: WithGem, stagePacks: """{"packs": []}""").ShouldHaveSingleItem().ShouldStartWith(StagePacksLine);
    }

    [Theory]
    [InlineData("\"maxStage\": 0,", ": 'maxStage' must be an integer from 1 to 2147483647, found 0. Fix: set the highest stage, at least 1.")]
    [InlineData("\"maxStage\": 1, \"battleHours\": 169,", ": 'battleHours' must be an integer from 1 to 168, found 169. Fix: set how long a battle may last, from 1 to 168 hours.")]
    public void Battle_settings_are_checked(string settings, string line)
    {
        Errors(battle: $$"""{{{settings}} "stages": [{"stage": 1, "xp": 0, "rewards": [], "drops": []}]}""").ShouldBe([Battle + line]);
    }

    [Fact]
    public void Battle_hours_may_be_absent()
    {
        Errors(battle: """{"maxStage": 1, "stages": [{"stage": 1, "xp": 0, "rewards": [], "drops": []}]}""").ShouldBeEmpty();
    }

    [Fact]
    public void A_stage_row_reports_duplicate_out_of_range_string_xp_and_missing_stages()
    {
        Errors(battle: """
            {"maxStage": 3, "stages": [
              {"stage": 1, "xp": 40, "rewards": [], "drops": []},
              {"stage": 2, "xp": "70", "rewards": [], "drops": []},
              {"stage": 1, "xp": 0, "rewards": [], "drops": []},
              {"stage": 4, "xp": 0, "rewards": [], "drops": []}
            ]}
            """).ShouldBe(
        [
            Battle + " row 2: 'xp' must be an integer of at least 0, found \"70\". Fix: give every stage an integer xp of at least 0.",
            Battle + " row 3: stage 1 is already defined in row 1. Fix: give every stage one row.",
            Battle + " row 4: 'stage' must be an integer from 1 to 3, found 4. Fix: number the stages from 1 to maxStage.",
            Battle + ": stage 3 has no row. Fix: add a row for every stage from 1 to maxStage.",
        ]);
    }

    [Fact]
    public void Rewards_and_drops_name_resources_with_a_positive_quantity()
    {
        Errors(battle: """
            {"maxStage": 1, "stages": [
              {"stage": 1, "xp": 0, "rewards": [{"resource": "shield", "quantity": 1}], "drops": [{"resource": "potion", "quantity": 0}]}
            ]}
            """).ShouldBe(
        [
            Battle + " at $.stages[0].rewards[0]: resource 'shield' is not defined in resources.json. Fix: add it to resources.json or correct the line (ECO-07).",
            Battle + " at $.stages[0].drops[0]: 'quantity' must be an integer of at least 1, found 0. Fix: name a resource of resources.json with a quantity of at least 1.",
        ]);
    }

    [Fact]
    public void A_mistyped_max_stage_gives_one_summary_line()
    {
        Errors(battle: """{"maxStage": 1000000, "stages": [{"stage": 1, "xp": 0, "rewards": [], "drops": []}]}""")
            .ShouldBe([Battle + ": 999999 stages from 1 to 1000000 have no row, the first is stage 2. Fix: add a row for every stage from 1 to maxStage."]);
    }

    [Theory]
    [InlineData("""{"items": []}""", ": 'items' must be an object, found array. Fix: map item ids to shop items in an \"items\" object.")]
    [InlineData("""{"items": {"p": {"price": {"resource": "gold", "amount": 0}, "grant": {"resource": "potion", "quantity": 1}}}}""",
        " at $.items.p.price: 'amount' must be an integer of at least 1, found 0. Fix: set the price to a resource of resources.json and an amount of at least 1.")]
    [InlineData("""{"items": {"broken": {"price": {"resource": "gold", "amount": 1}, "grant": {"resource": "unknown_item", "quantity": 1}}}}""",
        " at $.items.broken.grant: resource 'unknown_item' is not defined in resources.json. Fix: add it to resources.json or correct the line (ECO-07).")]
    [InlineData("""{"items": {"p": {"price": {"resource": "gold", "amount": 1}, "grant": {"resource": "potion", "quantity": 1000}}}}""",
        " at $.items.p.grant: 'quantity' must be an integer from 1 to 999 (maxQuantity of 'potion'), found 1000. Fix: correct the grant.")]
    [InlineData("""{"items": {"p": {"grant": {"resource": "potion", "quantity": 1}}}}""",
        " key 'p': 'price' is missing. Fix: give the item a price {\"resource\": …, \"amount\": …}.")]
    public void Shop_items_are_checked(string shop, string line)
    {
        Errors(shop: shop).ShouldBe([ShopLine + line]);
    }

    [Theory]
    [InlineData("""{"startingGold": -1}""", "-1")]
    [InlineData("""{"startingGold": "100"}""", "\"100\"")]
    [InlineData("""{"startingGold": 1000000001}""", "1000000001")]
    [InlineData("""{"startingGold": 1.5}""", "1.5")]
    [InlineData("""{"startingGold": null}""", "null")]
    [InlineData("""{"gold": 100}""", "nothing")]
    public void Starting_gold_is_an_integer_from_0_to_the_gold_max_quantity(string account, string found)
    {
        Errors(account: account).ShouldBe(
        [
            AccountLine + $": startingGold must be an integer from 0 to 1000000000 (the maxQuantity of gold in resources.json); found {found}. " +
            "Fix: set the gold a new account starts with.",
        ]);
    }

    [Theory]
    [InlineData("""{"startingGold": 0}""")]
    [InlineData("""{"startingGold": 1000000000}""")]
    public void Starting_gold_at_both_ends_of_the_range_passes(string account)
    {
        Errors(account: account).ShouldBeEmpty();
    }

    [Fact]
    public void An_account_file_that_is_not_an_object_or_grants_an_undefined_gold_is_reported()
    {
        Errors(account: "[100]").ShouldBe([AccountLine + ": the file must be an object, found array. Fix: write {\"startingGold\": …}."]);
        Errors(account: """{"startingGold": 100}""", resources: """{"resources": [{"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"}]}""")
            .ShouldContain(AccountLine + ": startingGold grants 'gold', which is not defined in resources.json. Fix: add it to resources.json or remove account.json.");
    }

    [Fact]
    public void A_gold_row_without_a_valid_max_quantity_is_reported_once_by_the_economy_rule()
    {
        var errors = Errors(
            account: """{"startingGold": -5}""",
            resources: """{"resources": [{"id": "gold", "kind": "currency", "maxQuantity": 0, "displayName": "Gold"}, {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"}]}""");

        errors.ShouldNotContain(e => e.StartsWith(AccountLine, StringComparison.Ordinal));
        errors.ShouldContain(e => e.StartsWith("[module economy] config resources.json row 1:", StringComparison.Ordinal));
    }

    // ---- Slice 027 T050 (ECO-07, FG-056): trophies and retired resources ----

    [Theory]
    [InlineData("""{"win": 30, "loss": 20}""")]
    [InlineData("""{"win": 0, "loss": 0}""")]
    [InlineData("""{"win": 100, "loss": 1000}""")]
    public void Trophies_within_the_trophy_cap_pass(string trophies)
    {
        Errors(battle: BattleWith($"\"trophies\": {trophies},"), resources: WithFlags).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("""{"win": 101, "loss": 20}""", "'win' must be an integer from 0 to 100, found 101")]
    [InlineData("""{"win": 30, "loss": -1}""", "'loss' must be an integer of at least 0, found -1")]
    [InlineData("""{"win": 30}""", "'loss'")]
    [InlineData("""[30, 20]""", "'trophies' must be an object, found array")]
    public void Trophies_are_checked(string trophies, string problem)
    {
        var line = Errors(battle: BattleWith($"\"trophies\": {trophies},"), resources: WithFlags).ShouldHaveSingleItem();

        line.ShouldStartWith(Battle);
        line.ShouldContain(problem);
    }

    [Fact]
    public void Trophies_without_a_trophy_resource_have_no_cap()
    {
        Errors(battle: BattleWith("\"trophies\": {\"win\": 5000, \"loss\": 20},")).ShouldBeEmpty();
    }

    /// <summary>027 review r1 m1: a won battle grants trophies, so a retired trophy with win ≥ 1 would reject every won battle.end.</summary>
    [Fact]
    public void A_retired_trophy_is_reported_when_a_win_grants_it_not_when_only_a_loss_takes_it()
    {
        var retiredTrophy = WithFlags.Replace(
            "\"displayName\": \"Trophy\"}", "\"displayName\": \"Trophy\", \"retired\": true}", StringComparison.Ordinal);

        Errors(battle: BattleWith("\"trophies\": {\"win\": 30, \"loss\": 20},"), resources: retiredTrophy).ShouldBe(
        [
            Battle + " at $.trophies: 'win' grants 'trophy', which is retired in resources.json: every won battle would be rejected. " +
            "Fix: set \"retired\": false on trophy, or set trophies.win to 0 (FG-056).",
        ]);
        Errors(battle: BattleWith("\"trophies\": {\"win\": 0, \"loss\": 20},"), resources: retiredTrophy).ShouldBeEmpty();
    }

    /// <summary>027 review r1 m1: won battles count gold into gold_earned while its row exists; a retired counter would reject them.</summary>
    [Fact]
    public void A_retired_gold_counter_is_reported()
    {
        var retiredCounter = WithFlags.Replace(
            "\"resources\": [",
            "\"resources\": [{\"id\": \"gold_earned\", \"kind\": \"currency\", \"maxQuantity\": 1000, \"displayName\": \"E\", \"ledger\": false, \"retired\": true},",
            StringComparison.Ordinal);

        Errors(battle: BattleWith(string.Empty), resources: retiredCounter).ShouldBe(
        [
            Battle + ": won battles count their gold into 'gold_earned', which is retired in resources.json: every won battle with gold would be " +
            "rejected. Fix: set \"retired\": false on gold_earned, or delete its row to stop counting (FG-056).",
        ]);
    }

    [Fact]
    public void A_battle_reward_or_drop_of_a_retired_resource_is_reported()
    {
        Errors(
            battle: """
                {"maxStage": 1, "stages": [
                  {"stage": 1, "xp": 0, "rewards": [{"resource": "old_key", "quantity": 1}], "drops": [{"resource": "old_key", "quantity": 1}]}
                ]}
                """,
            resources: WithFlags).ShouldBe(
        [
            Battle + " at $.stages[0].rewards[0]: " + RetiredLine,
            Battle + " at $.stages[0].drops[0]: " + RetiredLine,
        ]);
    }

    [Fact]
    public void A_shop_grant_of_a_retired_resource_is_reported_a_retired_price_is_not()
    {
        Errors(
            shop: """{"items": {"k": {"price": {"resource": "gold", "amount": 1}, "grant": {"resource": "old_key", "quantity": 1}}}}""",
            resources: WithFlags).ShouldBe([ShopLine + " at $.items.k.grant: " + RetiredLine]);
        Errors(
            shop: """{"items": {"k": {"price": {"resource": "old_key", "amount": 1}, "grant": {"resource": "potion", "quantity": 1}}}}""",
            resources: WithFlags).ShouldBeEmpty();
    }

    [Fact]
    public void Starting_gold_of_a_retired_gold_is_reported()
    {
        Errors(
            account: """{"startingGold": 100}""",
            resources: """{"resources": [{"id": "gold", "kind": "currency", "maxQuantity": 1000000000, "displayName": "Gold", "retired": true}, {"id": "potion", "kind": "item", "maxQuantity": 999, "displayName": "Potion"}]}""")
            .ShouldContain(
                AccountLine + ": startingGold grants 'gold', which is retired in resources.json. " +
                "Fix: set \"retired\": false on gold or remove account.json (account creation would fail) (FG-056).");
    }

    [Theory]
    [InlineData("samples/SampleHost/config")]
    [InlineData("tests/Shared/config")]
    public void The_committed_sample_and_test_configs_pass(string folder)
    {
        var report = ConfigDeclarationCheck.Check(
            TestGameConfig.FromDirectory(Path.Combine(RepositoryRoot(), folder)), new EconomyModule(), new GameServer.Modules.Iap.IapModule(), new SampleGameModule());

        report.Errors.ShouldBeEmpty();
        report.Catalog<BattleCatalog>().MaxStage.ShouldBe(3);
        report.Catalog<ShopCatalog>().Items.ShouldNotBeEmpty();
        report.Catalog<StagePackCatalog>().Packs.Keys.ShouldBe(
            folder.StartsWith("samples", StringComparison.Ordinal) ? ["google:stage_pack", "apple:stage_pack", "google:stage_bundle"] : [],
            ignoreOrder: true);
    }

    private static IReadOnlyList<string> Errors(
        string? battle = null, string? shop = null, string? account = null, string? resources = null, string? stagePacks = null)
    {
        var files = new Dictionary<string, string>
        {
            [ResourceCatalog.ConfigFile] = resources ?? Resources,
            [BattleCatalog.ConfigFile] = battle ?? """{"maxStage": 1, "stages": [{"stage": 1, "xp": 0, "rewards": [], "drops": []}]}""",
            [ShopCatalog.ConfigFile] = shop ?? Shop,
        };
        if (account is not null)
        {
            files[SampleAccountInitializer.ConfigFile] = account;
        }

        if (stagePacks is not null)
        {
            files[StagePackCatalog.ConfigFile] = stagePacks;
        }

        return ConfigDeclarationCheck.Check(TestGameConfig.FromJson(files), new EconomyModule(), new SampleGameModule()).Errors;
    }

    private static string BattleWith(string settings) =>
        $$"""{"maxStage": 1, {{settings}} "stages": [{"stage": 1, "xp": 0, "rewards": [], "drops": []}]}""";

    private static string RepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "GameServer.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new InvalidOperationException("GameServer.slnx not found above the test output.");
    }
}
