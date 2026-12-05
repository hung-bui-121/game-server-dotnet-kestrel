using GameServer.Modules.Economy;
using GameServer.Modules.Identity;
using GameServer.TestKit;
using SampleGame;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>A state fit for compact storage: every member's default is its type's default.</summary>
public sealed record FitState
{
    public string? Note { get; init; }

    public int Count { get; init; }

    public bool Done { get; init; }

    public DateTimeOffset StartedAtUtc { get; init; }

    public DateTimeOffset? EndedAtUtc { get; init; }

    /// <summary>Non-nullable with an initializer: never null, so never left out.</summary>
    public IReadOnlyList<FitSlot> Slots { get; init; } = [];

    public IReadOnlyDictionary<string, long> Totals { get; init; } = new Dictionary<string, long>();

    public FitMode Mode { get; init; }
}

public sealed record FitSlot(string Item, DateTimeOffset UnlockEndUtc, int? Charges);

public enum FitMode
{
    None,
    Fast,
}

/// <summary>FR-032 acceptance 3: a stored 0 would read back as 1.</summary>
public sealed record LevelState
{
    public int Level { get; init; } = 1;

    public long Xp { get; init; }
}

/// <summary>The other initializer traps: a nullable member with a value, a constructor default in a list element, a required member.</summary>
public sealed record TrappedState
{
    public string? Title { get; init; } = "untitled";

    public IReadOnlyList<TrappedSlot> Slots { get; init; } = [];

    public required string Id { get; init; }
}

public sealed record TrappedSlot(string Item, int Count = 1);

/// <summary>A value-type member the kit has no sample value for (review r2 m2 gave <c>DateOnly</c> one, so this uses <see cref="Half"/>).</summary>
public sealed record DatedOnlyState
{
    public Half Ratio { get; init; }
}

/// <summary>Test kit <see cref="StorageConformance"/> (slice 019 FR-032, T035) and the framework aggregates' verdicts (T036).</summary>
public sealed class StorageConformanceTests
{
    [Fact]
    public void A_state_whose_defaults_are_the_type_defaults_passes()
    {
        var report = StorageConformance.Check<FitState>();

        report.Findings.ShouldBeEmpty(report.ToString());
        report.ToString().ShouldBe("Compact storage conformance passed for FitState.");
        report.ThrowIfFailed();
    }

    [Fact]
    public void A_member_initializer_other_than_the_default_fails_naming_the_member()
    {
        var report = StorageConformance.Check<LevelState>();

        var finding = report.Findings.ShouldHaveSingleItem();
        finding.Problem.ShouldBe(StorageConformanceProblem.DefaultNotPreserved);
        finding.Path.ShouldBe("Level");
        finding.Message.ShouldStartWith("set to its default (0), the member is left out of the compact document and reads back as 1.");
        Should.Throw<StorageConformanceException>(report.ThrowIfFailed).Message.ShouldContain("DefaultNotPreserved: Level");
    }

    [Fact]
    public void Nullable_initializers_constructor_defaults_and_required_members_are_reported()
    {
        var report = StorageConformance.Check<TrappedState>();

        report.Findings.Select(f => (f.Problem, f.Path)).ShouldBe(
        [
            (StorageConformanceProblem.RequiredMember, "Id"),
            (StorageConformanceProblem.DefaultNotPreserved, "Title"),
            (StorageConformanceProblem.DefaultNotPreserved, "Slots.Count"),
        ]);
        report.Findings[1].Message.ShouldContain("(null)");
        report.Findings[1].Message.ShouldContain("reads back as \"untitled\"");
    }

    [Fact]
    public void A_time_below_a_millisecond_in_the_given_sample_is_not_preserved()
    {
        var sample = new FitState { StartedAtUtc = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero).AddTicks(1), Slots = [new FitSlot("a", default, 1)] };

        var report = StorageConformance.Check(sample);

        report.Findings.ShouldContain(f => f.Problem == StorageConformanceProblem.SampleNotPreserved && f.Path.Length == 0);
    }

    [Fact]
    public void A_member_type_without_a_sample_value_asks_for_a_sample()
    {
        StorageConformance.Check<DatedOnlyState>().Findings.ShouldHaveSingleItem().Problem.ShouldBe(StorageConformanceProblem.SampleNotSerializable);
        StorageConformance.Check(new DatedOnlyState { Ratio = (Half)1.5 }).Passed.ShouldBeTrue();
    }

    /// <summary>T036: the framework aggregates that pass the kit check (wallet and inventory opt in; see the profile below).</summary>
    [Fact]
    public void The_framework_wallet_inventory_and_profile_states_pass()
    {
        StorageConformance.Check<WalletState>().ThrowIfFailed();
        StorageConformance.Check<InventoryState>().ThrowIfFailed();
        StorageConformance.Check<ProfileState>().ThrowIfFailed();
        EconomyAggregates.WalletDescriptor.StateFormat.ShouldBe(GameServer.Aggregates.StateFormat.Compact);
        EconomyAggregates.InventoryDescriptor.StateFormat.ShouldBe(GameServer.Aggregates.StateFormat.Compact);
    }

    /// <summary>Slice 027 T020 (FR-018): the hidden members, set, round-trip compact storage; null (the default) is not written.</summary>
    [Fact]
    public void The_wallet_and_inventory_pass_with_their_hidden_members_set()
    {
        StorageConformance.Check(new WalletState
        {
            Balances = new Dictionary<string, long>(StringComparer.Ordinal) { ["gold"] = 5 },
            HiddenBalances = new Dictionary<string, long>(StringComparer.Ordinal) { ["gold_earned"] = 9 },
        }).ThrowIfFailed();
        StorageConformance.Check(new InventoryState
        {
            Items = new Dictionary<string, long>(StringComparer.Ordinal) { ["potion"] = 1 },
            HiddenItems = new Dictionary<string, long>(StringComparer.Ordinal) { ["key"] = 2 },
        }).ThrowIfFailed();
    }

    /// <summary>
    /// T036: the profile passes the kit check but stays standard: the purge job's due query compares
    /// <c>state.deleted.purgeAfterUtc</c> as an ISO string (<c>DueTimeFormat.Json</c>, index <c>ix_profile_deletion_due</c>), which
    /// compact would write as a number.
    /// </summary>
    [Fact]
    public void The_profile_stays_standard()
    {
        IdentityAggregates.ProfileDescriptor.StateFormat.ShouldBe(GameServer.Aggregates.StateFormat.Standard);
    }

    /// <summary>T036: the SampleGame aggregates cannot be compact as they are written; they stay standard.</summary>
    [Fact]
    public void The_sample_game_states_fail_the_check_and_stay_standard()
    {
        StorageConformance.Check<ProgressionState>().Findings.Select(f => f.Path).ShouldBe(["Level", "Stage"]);
        StorageConformance.Check<BattleState>().Findings.Where(f => f.Problem == StorageConformanceProblem.RequiredMember).Select(f => f.Path).ShouldBe(
            ["ActiveBattle.BattleId", "ActiveBattle.Stage", "ActiveBattle.StartedAtUtc", "ActiveBattle.ExpiresAtUtc", "ActiveBattle.Seed", "ActiveBattle.ConfigVersion", "ActiveBattle.Xp"]);
        SampleGameAggregates.ProgressionDescriptor.StateFormat.ShouldBe(GameServer.Aggregates.StateFormat.Standard);
        SampleGameAggregates.BattleDescriptor.StateFormat.ShouldBe(GameServer.Aggregates.StateFormat.Standard);
    }
}
