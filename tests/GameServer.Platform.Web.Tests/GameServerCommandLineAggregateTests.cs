using GameServer.Modules.Identity;
using GameServer.Platform.Web.Hosting;
using GameServer.TestKit;
using GameServer.Tests.Shared;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 026 T060 (FR-060): <c>--aggregate-census [ids]</c> and <c>--upgrade-aggregates &lt;ids&gt;</c> select their host modes, carry the ids
/// (split on <c>,</c>) to the run, and are refused like the other switches; an unknown id is one line and exit 1.
/// </summary>
public sealed partial class GameServerCommandLineTests
{
    private const string AggregatesContract = "(docs/guides/environments-and-local-run.md §6.2)";

    [Theory]
    [InlineData("--aggregate-census")]
    [InlineData("--AGGREGATE-CENSUS")]
    public void The_census_switch_without_ids_counts_every_aggregate(string spelled)
    {
        var parsed = GameServerCommandLine.Parse(["--urls", "x", spelled, "--GameServer:Store=File"]);

        parsed.Mode.ShouldBe(HostMode.AggregateCensus);
        parsed.AggregateIds.ShouldBeEmpty();
        parsed.HostArgs.ShouldBe(["--urls", "x", "--GameServer:Store=File"]);
    }

    [Fact]
    public void The_ids_are_the_next_argument_split_on_commas_without_duplicates()
    {
        var census = GameServerCommandLine.Parse(["--aggregate-census", "stats, badges,,stats", "--urls", "x"]);
        var upgrade = GameServerCommandLine.Parse(["--Upgrade-Aggregates", "stats"]);

        census.Mode.ShouldBe(HostMode.AggregateCensus);
        census.AggregateIds.ShouldBe(["stats", "badges"]);
        census.HostArgs.ShouldBe(["--urls", "x", $"--{GameServerCommandLine.AggregateIdsKey}=stats,badges"]);
        upgrade.Mode.ShouldBe(HostMode.UpgradeAggregates);
        upgrade.AggregateIds.ShouldBe(["stats"]);
        upgrade.HostArgs.ShouldBe([$"--{GameServerCommandLine.AggregateIdsKey}=stats"]);
    }

    [Fact]
    public void A_key_value_after_the_census_switch_stays_configuration()
    {
        var parsed = GameServerCommandLine.Parse(["--aggregate-census", "GameServer:Store=File"]);

        parsed.AggregateIds.ShouldBeEmpty();
        parsed.HostArgs.ShouldBe(["GameServer:Store=File"]);
    }

    [Theory]
    [InlineData("--upgrade-aggregates")]
    [InlineData("--upgrade-aggregates", "--urls", "x")]
    [InlineData("--upgrade-aggregates", "GameServer:Store=File")]
    [InlineData("--upgrade-aggregates", ",")]
    public void The_upgrade_switch_without_ids_is_refused(params string[] args)
    {
        var ex = Should.Throw<GameServerStartupException>(() => GameServerCommandLine.Parse(args));

        ex.Violations.ShouldHaveSingleItem().ShouldBe(
            $"[aggregates] --upgrade-aggregates needs the aggregate ids as the next argument. Fix: --upgrade-aggregates <id>[,<id>…] {AggregatesContract}.");
    }

    [Theory]
    [InlineData("--aggregate-census=stats", "'--aggregate-census=…' is not the census switch. Fix: write --aggregate-census, optionally followed by the aggregate ids as the next argument")]
    [InlineData("/aggregate-census", "'/aggregate-census' is not the census switch. Fix: write --aggregate-census, optionally followed by the aggregate ids as the next argument")]
    [InlineData("-upgrade-aggregates", "'-upgrade-aggregates' is not the bulk upgrade switch. Fix: write --upgrade-aggregates <id>[,<id>…], the ids as the next argument")]
    [InlineData("--Upgrade-Aggregates=stats", "'--Upgrade-Aggregates=…' is not the bulk upgrade switch. Fix: write --upgrade-aggregates <id>[,<id>…], the ids as the next argument")]
    public void A_misspelled_aggregate_switch_is_refused_without_echoing_its_value(string spelled, string expected)
    {
        var ex = Should.Throw<GameServerStartupException>(() => GameServerCommandLine.Parse(["--urls", "x", spelled]));

        ex.Violations.ShouldHaveSingleItem().ShouldBe($"[aggregates] {expected} {AggregatesContract}.");
    }

    [Theory]
    [InlineData("--aggregate-census", "--provision", "--aggregate-census", "--provision")]
    [InlineData("--aggregate-census", "--check-config", "--aggregate-census", "--check-config")]
    [InlineData("--upgrade-aggregates stats", "--export-wire-contract a.json", "--upgrade-aggregates", "--export-wire-contract")]
    [InlineData("--aggregate-census", "--upgrade-aggregates stats", "--aggregate-census", "--upgrade-aggregates")]
    public void An_aggregate_switch_cannot_be_combined_with_another_mode(string first, string second, string own, string other)
    {
        var ex = Should.Throw<GameServerStartupException>(() => GameServerCommandLine.Parse([.. first.Split(' '), .. second.Split(' ')]));

        ex.Violations.ShouldContain($"[aggregates] {own} cannot be combined with {other}. Fix: run the host once per mode {AggregatesContract}.");
    }

    [Fact]
    public void An_aggregate_switch_given_twice_is_refused()
    {
        var census = Should.Throw<GameServerStartupException>(() => GameServerCommandLine.Parse(["--aggregate-census", "--aggregate-census", "stats"]));
        var upgrade = Should.Throw<GameServerStartupException>(() => GameServerCommandLine.Parse(["--upgrade-aggregates", "a", "--upgrade-aggregates", "b"]));

        census.Violations.ShouldHaveSingleItem().ShouldBe($"[aggregates] --aggregate-census is given 2 times. Fix: give it once {AggregatesContract}.");
        upgrade.Violations.ShouldHaveSingleItem().ShouldBe($"[aggregates] --upgrade-aggregates is given 2 times. Fix: give it once {AggregatesContract}.");
    }

    [Theory]
    [InlineData(HostMode.AggregateCensus)]
    [InlineData(HostMode.UpgradeAggregates)]
    public async Task An_unknown_aggregate_id_is_one_line_and_exit_1(HostMode mode)
    {
        await using var app = TestHost.BuildApp(
            modules: b => b.AddModule<IdentityModule>().AddModule(new SplitHttpModule()),
            settings: s => s[GameServerCommandLine.AggregateIdsKey] = "stats,nope",
            testAuthentication: false);
        var error = new StringWriter();
        var output = new StringWriter();

        (await AggregateMaintenanceRunner.RunAsync(app, mode, output, error, CancellationToken.None)).ShouldBe(HostExitCodes.InvalidConfiguration);

        output.ToString().ShouldBeEmpty();
        var lines = error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        lines.Count(l => l.Contains("[aggregates]", StringComparison.Ordinal)).ShouldBe(1, error.ToString());
        error.ToString().ShouldContain("[aggregates] 'nope' is not a registered aggregate. Fix: use one of ");
    }
}
