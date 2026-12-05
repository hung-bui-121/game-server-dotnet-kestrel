using System.Globalization;
using System.Text.Json;
using GameServer.Config;
using GameServer.Modules.Economy;
using GameServer.Modules.Iap;

namespace SampleGame;

/// <summary>
/// Content rules of <c>battle.json</c>, <c>shop.json</c> (FR-070, data-model §2.2), the optional <c>account.json</c> (slice 016
/// FR-050) and the optional <c>stage_packs.json</c> (slice 024 FR-060), checked at every start (FG-018).
/// </summary>
public static class SampleGameConfigRules
{
    /// <summary>Longest battle a stage may declare (one week).</summary>
    public const int MaxBattleHours = 168;

    /// <summary>Missing stages listed one per line up to this count; more give one summary line (a typo in maxStage).</summary>
    private const int MaxListedMissingStages = 10;

    private const string LineFix = "name a resource of resources.json with a quantity of at least 1";
    private const string UnknownFix = "add it to resources.json or correct the line (ECO-07)";
    private const string RetiredFix = "grant a resource that is not retired, or set \"retired\": false (ECO-07, FG-056)";

    /// <summary>
    /// Rule <c>sample.battle</c>: maxStage, battleHours, the optional trophies, one row per stage with xp, rewards and drops (no retired
    /// resource).
    /// </summary>
    public static ConfigRule Battle { get; } = new("sample.battle", CheckBattle);

    /// <summary>
    /// Rule <c>sample.shop</c>: every item has a price and a grant naming resources of <c>resources.json</c>; the grant names no retired
    /// resource (a price may: it is a debit).
    /// </summary>
    public static ConfigRule Shop { get; } = new("sample.shop", CheckShop);

    /// <summary>
    /// Rule <c>sample.account</c>: <c>startingGold</c> is an integer from 0 to the gold maxQuantity of <c>resources.json</c>, and gold is not
    /// retired (account creation would fail).
    /// </summary>
    public static ConfigRule Account { get; } = new("sample.account", CheckAccount);

    /// <summary>
    /// Rule <c>sample.stage_packs</c>: every key is an IAP product key; <c>gemPerStage</c> is an integer from 1 to the gem maxQuantity
    /// and the optional <c>potion</c> one from 0 to the potion maxQuantity of <c>resources.json</c>; <c>gemPerStage</c> × the
    /// <c>maxStage</c> of <c>battle.json</c> is at most the gem maxQuantity (024 review N5).
    /// </summary>
    public static ConfigRule StagePacks { get; } = new("sample.stage_packs", CheckStagePacks);

    private static void CheckBattle(ConfigContext context)
    {
        var problems = context.Problems;
        var root = context.Json(BattleCatalog.ConfigFile);
        var maxStage = ConfigJson.RequiredInteger(root, "maxStage", ConfigLocation.WholeFile, problems, 1, int.MaxValue, "set the highest stage, at least 1");
        ConfigJson.OptionalInteger(root, "battleHours", ConfigLocation.WholeFile, problems, 1, MaxBattleHours, $"set how long a battle may last, from 1 to {MaxBattleHours} hours");
        if (!ConfigJson.TryGetArray(root, "stages", ConfigLocation.WholeFile, problems, out var stages, "list the stages in a \"stages\" array"))
        {
            return;
        }

        var resources = ResourceReferences.Read(context);
        CheckTrophies(root, problems, resources);
        CheckGoldCounter(problems, resources);
        var firstRow = new Dictionary<long, int>();
        var number = 0;
        foreach (var row in stages.EnumerateArray())
        {
            var at = ConfigLocation.Row(++number);
            if (!ConfigJson.RequireObject(row, at, problems, "write each stage as an object"))
            {
                continue;
            }

            var stage = ConfigJson.RequiredInteger(row, "stage", at, problems, 1, maxStage ?? int.MaxValue, "number the stages from 1 to maxStage");
            if (stage is { } value && !firstRow.TryAdd(value, number))
            {
                problems.Error(at, $"stage {value} is already defined in row {firstRow[value]}", "give every stage one row");
            }

            ConfigJson.RequiredInteger(row, "xp", at, problems, min: 0, fix: "give every stage an integer xp of at least 0");
            CheckLines(row, "rewards", number - 1, problems, resources);
            CheckLines(row, "drops", number - 1, problems, resources);
        }

        if (maxStage is { } max)
        {
            CheckEveryStageHasARow(max, firstRow, problems);
        }
    }

    /// <summary>
    /// The optional <c>trophies</c> (slice 027): an object with integers <c>win</c> (0 to the trophy maxQuantity) and <c>loss</c> (at
    /// least 0). Without a <c>trophy</c> row in <c>resources.json</c> battles change no trophies.
    /// </summary>
    private static void CheckTrophies(JsonElement root, ConfigProblems problems, ResourceReferences resources)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("trophies", out _))
        {
            return;
        }

        if (!ConfigJson.TryGetObject(root, "trophies", ConfigLocation.WholeFile, problems, out var trophies, "write {\"win\": …, \"loss\": …} or remove trophies"))
        {
            return;
        }

        var at = ConfigLocation.Path(ConfigJson.PathOf("trophies"));
        var cap = resources.TryGetMaxQuantity(EndBattleHandler.Trophy, out var max) ? max : long.MaxValue;
        var win = ConfigJson.RequiredInteger(trophies, "win", at, problems, 0, cap, "set the trophies a win grants, from 0 to the trophy maxQuantity");
        ConfigJson.RequiredInteger(trophies, "loss", at, problems, min: 0, fix: "set the trophies a loss takes, at least 0");

        // 027 review r1 m1: a win grants trophies (GrantUpTo), which a retired trophy refuses: every won battle.end would be rejected.
        // A loss only debits, which a retired resource allows.
        if (win is > 0 && resources.IsRetired(EndBattleHandler.Trophy))
        {
            problems.Error(
                at,
                $"'win' grants '{EndBattleHandler.Trophy}', which is retired in resources.json: every won battle would be rejected",
                "set \"retired\": false on trophy, or set trophies.win to 0 (FG-056)");
        }
    }

    /// <summary>
    /// 027 review r1 m1: every won battle counts its gold into <c>gold_earned</c> when <c>resources.json</c> has the row (the lifetime
    /// counter recipe); a retired counter refuses the count, so every won battle with a gold reward would be rejected. A counter is
    /// retired by deleting its row once nothing counts into it (consumer guide §19.3), never by <c>"retired": true</c>.
    /// </summary>
    private static void CheckGoldCounter(ConfigProblems problems, ResourceReferences resources)
    {
        if (resources.IsRetired(EndBattleHandler.GoldEarned))
        {
            problems.Error(
                ConfigLocation.WholeFile,
                $"won battles count their gold into '{EndBattleHandler.GoldEarned}', which is retired in resources.json: every won battle with gold would be rejected",
                "set \"retired\": false on gold_earned, or delete its row to stop counting (FG-056)");
        }
    }

    /// <summary>One line per missing stage; a single line when more than <see cref="MaxListedMissingStages"/> are missing.</summary>
    private static void CheckEveryStageHasARow(long maxStage, Dictionary<long, int> rows, ConfigProblems problems)
    {
        const string fix = "add a row for every stage from 1 to maxStage";
        var missing = maxStage - rows.Count;
        if (missing <= 0)
        {
            return;
        }

        if (missing > MaxListedMissingStages)
        {
            var first = 1L;
            while (rows.ContainsKey(first))
            {
                first++;
            }

            problems.Error(ConfigLocation.WholeFile, $"{missing} stages from 1 to {maxStage} have no row, the first is stage {first}", fix);
            return;
        }

        for (var stage = 1L; stage <= maxStage; stage++)
        {
            if (!rows.ContainsKey(stage))
            {
                problems.Error(ConfigLocation.WholeFile, $"stage {stage} has no row", fix);
            }
        }
    }

    private static void CheckLines(JsonElement row, string property, int index, ConfigProblems problems, ResourceReferences resources)
    {
        if (!ConfigJson.TryGetArray(row, property, ConfigLocation.Row(index + 1), problems, out var lines, $"list the stage {property} in an array (may be empty)"))
        {
            return;
        }

        var position = 0;
        foreach (var line in lines.EnumerateArray())
        {
            var at = ConfigLocation.Path(ConfigJson.PathOf("stages", index, property, position++));
            if (ConfigJson.RequireObject(line, at, problems, "write each line as {\"resource\": …, \"quantity\": …}"))
            {
                resources.CheckLine(line, "quantity", at, problems, capAtMaxQuantity: false, LineFix, UnknownFix, RetiredFix);
            }
        }
    }

    /// <summary>
    /// The line of errors-and-report-lines §4.3. The cap is checked only against a well-formed gold row: a fault of
    /// <c>resources.json</c> itself is reported once, by the economy rule (as <see cref="ResourceReferences"/> reads it).
    /// </summary>
    private static void CheckAccount(ConfigContext context)
    {
        const string fix = "set the gold a new account starts with";
        var problems = context.Problems;
        var root = context.Json(SampleAccountInitializer.ConfigFile);
        if (root.ValueKind != JsonValueKind.Object)
        {
            problems.Error(ConfigLocation.WholeFile, $"the file must be an object, found {Quote(root)}", "write {\"startingGold\": …}");
            return;
        }

        var gold = GoldRow.Read(context);
        if (!gold.IsChecked)
        {
            return;
        }

        if (!gold.IsDefined)
        {
            problems.Error(
                ConfigLocation.WholeFile,
                $"startingGold grants '{SampleAccountInitializer.Resource}', which is not defined in resources.json",
                "add it to resources.json or remove account.json");
            return;
        }

        if (ResourceReferences.Read(context).IsRetired(SampleAccountInitializer.Resource))
        {
            problems.Error(
                ConfigLocation.WholeFile,
                $"startingGold grants '{SampleAccountInitializer.Resource}', which is retired in resources.json",
                "set \"retired\": false on gold or remove account.json (account creation would fail) (FG-056)");
            return;
        }

        if (gold.MaxQuantity is not { } max)
        {
            return;
        }

        var found = root.TryGetProperty("startingGold", out var value) ? value : default;
        if (!(found.ValueKind == JsonValueKind.Number && found.TryGetInt64(out var amount) && amount >= 0 && amount <= max))
        {
            problems.Error(
                ConfigLocation.WholeFile,
                $"startingGold must be an integer from 0 to {max.ToString(CultureInfo.InvariantCulture)} (the maxQuantity of gold in resources.json); found {Quote(found)}",
                fix);
        }
    }

    /// <summary><c>"abc"</c>, <c>-1</c>, <c>1.5</c>; objects and arrays by kind, an absent value as <c>nothing</c>.</summary>
    private static string Quote(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.Undefined => "nothing",
        JsonValueKind.Object or JsonValueKind.Array => value.ValueKind.ToString().ToLowerInvariant(),
        _ => value.GetRawText(),
    };

    private static void CheckStagePacks(ConfigContext context)
    {
        var problems = context.Problems;
        if (!ConfigJson.TryGetObject(
            context.Json(StagePackCatalog.ConfigFile), "packs", ConfigLocation.WholeFile, problems, out var packs, "map product keys to stage packs in a \"packs\" object"))
        {
            return;
        }

        var resources = ResourceReferences.Read(context);
        var gemCap = resources.TryGetMaxQuantity(StagePackResolver.Gem, out var gem) ? gem : long.MaxValue;
        var potionCap = resources.TryGetMaxQuantity(StagePackResolver.Potion, out var potion) ? potion : long.MaxValue;
        var maxStage = MaxStage(context);
        foreach (var pack in packs.EnumerateObject())
        {
            var at = ConfigLocation.Key(pack.Name);
            if (!IapConfigRules.IsValidKey(pack.Name))
            {
                problems.Error(
                    at,
                    $"the key must be \"google:{{productId}}\" or \"apple:{{productId}}\" with a product id of 1 to {IapConfigRules.MaxProductIdLength} characters",
                    "correct the key (keys as in iap.json)");
            }

            if (!ConfigJson.RequireObject(pack.Value, at, problems, "write each pack as {\"gemPerStage\": …, \"potion\": …}"))
            {
                continue;
            }

            var gemPerStage = ConfigJson.RequiredInteger(
                pack.Value, "gemPerStage", at, problems, 1, gemCap, "set the gems granted per unlocked stage, at least 1 and at most the gem maxQuantity");
            ConfigJson.OptionalInteger(pack.Value, "potion", at, problems, 0, potionCap, "set the potions of the pack, from 0 to the potion maxQuantity");

            // 024 review N5 (as 023 review r1 M1 for iap.json): a purchase at the highest stage that could not fit even from a zero gem
            // balance would be refused on every delivery. Division keeps the product from overflowing.
            if (gemPerStage is { } perStage && maxStage is { } stages && perStage > gemCap / stages)
            {
                problems.Error(
                    at,
                    $"gemPerStage {perStage.ToString(CultureInfo.InvariantCulture)} times maxStage {stages.ToString(CultureInfo.InvariantCulture)} " +
                    $"(battle.json) is over the gem maxQuantity {gemCap.ToString(CultureInfo.InvariantCulture)} of resources.json: a purchase at the " +
                    "highest stage could never be granted",
                    "lower gemPerStage or raise the gem maxQuantity");
            }
        }
    }

    /// <summary>The <c>maxStage</c> of <c>battle.json</c> when it is an integer of at least 1; else null (rule <c>sample.battle</c> reports it).</summary>
    private static long? MaxStage(ConfigContext context)
    {
        if (!context.Config.HasFile(BattleCatalog.ConfigFile))
        {
            return null;
        }

        var root = context.Json(BattleCatalog.ConfigFile);
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("maxStage", out var value)
            && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var maxStage) && maxStage >= 1
            ? maxStage
            : null;
    }

    private static void CheckShop(ConfigContext context)
    {
        var problems = context.Problems;
        if (!ConfigJson.TryGetObject(context.Json(ShopCatalog.ConfigFile), "items", ConfigLocation.WholeFile, problems, out var items, "map item ids to shop items in an \"items\" object"))
        {
            return;
        }

        var resources = ResourceReferences.Read(context);
        foreach (var item in items.EnumerateObject())
        {
            var at = ConfigLocation.Key(item.Name);
            if (item.Name.Length == 0)
            {
                problems.Error(at, "the item id is empty", "give every shop item an id");
            }

            if (!ConfigJson.RequireObject(item.Value, at, problems, "write each shop item as an object with \"price\" and \"grant\""))
            {
                continue;
            }

            if (ConfigJson.TryGetObject(item.Value, "price", at, problems, out var price, "give the item a price {\"resource\": …, \"amount\": …}"))
            {
                var priceAt = ConfigLocation.Path(ConfigJson.PathOf("items", item.Name, "price"));
                resources.CheckLine(price, "amount", priceAt, problems, capAtMaxQuantity: false, "set the price to a resource of resources.json and an amount of at least 1", UnknownFix);
            }

            if (ConfigJson.TryGetObject(item.Value, "grant", at, problems, out var grant, "give the item a grant {\"resource\": …, \"quantity\": …}"))
            {
                var grantAt = ConfigLocation.Path(ConfigJson.PathOf("items", item.Name, "grant"));
                resources.CheckLine(grant, "quantity", grantAt, problems, capAtMaxQuantity: true, "correct the grant", UnknownFix, RetiredFix);
            }
        }
    }
}

/// <summary>
/// The gold row of <c>resources.json</c>, read leniently: not checked when the file is absent or has no <c>resources</c> array, and
/// no cap when the first gold row has no valid maxQuantity (both are faults the economy rule reports).
/// </summary>
internal readonly record struct GoldRow(bool IsChecked, bool IsDefined, long? MaxQuantity)
{
    public static GoldRow Read(ConfigContext context)
    {
        if (!context.Config.HasFile(ResourceCatalog.ConfigFile))
        {
            return default;
        }

        var root = context.Json(ResourceCatalog.ConfigFile);
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("resources", out var rows) || rows.ValueKind != JsonValueKind.Array)
        {
            return default;
        }

        foreach (var row in rows.EnumerateArray())
        {
            if (row.ValueKind == JsonValueKind.Object
                && row.TryGetProperty("id", out var id)
                && id.ValueKind == JsonValueKind.String
                && id.GetString() == SampleAccountInitializer.Resource)
            {
                var hasMax = row.TryGetProperty("maxQuantity", out var max) && max.ValueKind == JsonValueKind.Number && max.TryGetInt64(out var value) && value >= 1;
                return new GoldRow(true, true, hasMax ? max.GetInt64() : null);
            }
        }

        return new GoldRow(true, false, null);
    }
}
