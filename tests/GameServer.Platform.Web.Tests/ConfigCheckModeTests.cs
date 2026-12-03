using System.Diagnostics;
using GameServer.Platform.LocalStore;
using GameServer.Platform.Web.Hosting;
using GameServer.Tests.Shared;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace GameServer.Platform.Web.Tests;

/// <summary>
/// Slice 021 US2 (FG-037, FR-010..FR-013, SC-002): <c>--check-config [&lt;path&gt;]</c> parses like the other mode switches and its
/// runner loads the config, runs the registry and declared rules and the catalogs, prints one summary line or the startup report and
/// exits 0/1 without resolving a store, validating secrets or module options, or starting a hosted service.
/// </summary>
public sealed class ConfigCheckModeTests
{
    private static readonly TimeSpan CheckBudget = TimeSpan.FromSeconds(5);

    [Theory]
    [InlineData("--check-config")]
    [InlineData("--CHECK-CONFIG")]
    [InlineData("--Check-Config")]
    public void The_switch_selects_check_config_mode_in_any_letter_case(string spelled)
    {
        var parsed = GameServerCommandLine.Parse(["--urls", "x", spelled]);

        parsed.Mode.ShouldBe(HostMode.CheckConfig);
        parsed.CheckConfigPath.ShouldBeNull();
        parsed.HostArgs.ShouldBe(["--urls", "x"]);
    }

    [Fact]
    public void A_path_after_the_switch_replaces_the_config_path_as_a_full_path()
    {
        var parsed = GameServerCommandLine.Parse(["--GameServer:ConfigPath=other", "--check-config", "mounted/config", "--urls", "x"]);

        var full = Path.GetFullPath("mounted/config");
        parsed.Mode.ShouldBe(HostMode.CheckConfig);
        parsed.CheckConfigPath.ShouldBe(full);

        // Last, so it wins over the earlier command-line value.
        parsed.HostArgs.ShouldBe(["--GameServer:ConfigPath=other", "--urls", "x", "--GameServer:ConfigPath=" + full]);
    }

    [Fact]
    public void A_dash_argument_after_the_switch_is_not_a_path()
    {
        var parsed = GameServerCommandLine.Parse(["--check-config", "--environment", "Beta"]);

        parsed.CheckConfigPath.ShouldBeNull();
        parsed.HostArgs.ShouldBe(["--environment", "Beta"]);
    }

    /// <summary>Review m4: <c>key=value</c> after the switch is the command-line configuration form, not the config root.</summary>
    [Fact]
    public void A_key_value_argument_after_the_switch_is_configuration_not_a_path()
    {
        var parsed = GameServerCommandLine.Parse(["--check-config", "GameServer:EnvironmentId=beta"]);

        parsed.Mode.ShouldBe(HostMode.CheckConfig);
        parsed.CheckConfigPath.ShouldBeNull();
        parsed.HostArgs.ShouldBe(["GameServer:EnvironmentId=beta"]);
    }

    [Fact]
    public void Other_modes_have_no_check_config_path()
    {
        GameServerCommandLine.Parse(["--provision"]).CheckConfigPath.ShouldBeNull();
        GameServerCommandLine.Parse([]).CheckConfigPath.ShouldBeNull();
    }

    [Theory]
    [InlineData("--check-config=config", "[check-config] '--check-config=…' is not the config check switch.")]
    [InlineData("-check-config", "[check-config] '-check-config' is not the config check switch.")]
    [InlineData("/check-config", "[check-config] '/check-config' is not the config check switch.")]
    [InlineData("/Check-Config=x", "[check-config] '/Check-Config=…' is not the config check switch.")]
    public void A_misspelled_switch_is_refused_without_echoing_its_value(string spelled, string expected)
    {
        var ex = Should.Throw<GameServerStartupException>(() => GameServerCommandLine.Parse([spelled]));

        ex.Violations.ShouldHaveSingleItem().ShouldStartWith(expected);
        ex.Message.ShouldNotContain("=config");
    }

    [Theory]
    [InlineData("--provision", "--check-config", "[check-config] --check-config cannot be combined with --provision.")]
    [InlineData("--check-config", "--check-config", "[check-config] --check-config is given 2 times.")]
    public void The_switch_cannot_be_combined_with_provision_or_repeated(string first, string second, string expected)
    {
        var ex = Should.Throw<GameServerStartupException>(() => GameServerCommandLine.Parse([first, second]));

        ex.Violations.ShouldHaveSingleItem().ShouldStartWith(expected);
    }

    [Fact]
    public void The_switch_cannot_be_combined_with_the_export()
    {
        var ex = Should.Throw<GameServerStartupException>(() => GameServerCommandLine.Parse(["--export-wire-contract", "a.json", "--check-config"]));

        ex.Violations.ShouldHaveSingleItem().ShouldStartWith("[check-config] --check-config cannot be combined with --export-wire-contract.");
    }

    [Fact]
    public async Task A_clean_config_prints_one_summary_line_and_exits_0_without_store_secrets_or_hosted_services()
    {
        var probe = new Probe();
        var app = SampleTestHost.BuildApp(
            settings: s =>
            {
                // Production with no secret, no data protection key, no pepper: none of it is checked.
                s["GameServer:DeploymentEnvironment"] = "Production";
                s["GameServer:EnvironmentId"] = "live";
            },
            testAuthentication: false,
            services: probe.Register);
        var output = new StringWriter();
        var error = new StringWriter();

        var watch = Stopwatch.StartNew();
        var code = await ConfigCheckRunner.RunAsync(app, output, error);
        watch.Stop();

        code.ShouldBe(HostExitCodes.Ok, error.ToString());
        error.ToString().ShouldBeEmpty();
        output.ToString().ShouldMatch(@"^Config check: OK \(.+, \d+ files, \d+ rules, \d+ catalogs\)\r?\n$");
        probe.StoreResolved.ShouldBeFalse();
        probe.HostedServiceStarted.ShouldBeFalse();
        watch.Elapsed.ShouldBeLessThan(CheckBudget);
    }

    [Fact]
    public async Task Several_faults_are_reported_in_one_run_with_exit_1()
    {
        using var seeded = new SeededConfig().With("counter.json", "{ not json").Without("resources.json");
        var probe = new Probe();
        var app = SampleTestHost.BuildApp(
            settings: s =>
            {
                seeded.Apply(s);
                s["GameServer:DeploymentEnvironment"] = "Production";
                s["GameServer:EnvironmentId"] = "live";
                s["GameServer:Staging:AllowCheatModule"] = "true";
            },
            testAuthentication: false,
            services: probe.Register);
        var output = new StringWriter();
        var error = new StringWriter();

        var code = await ConfigCheckRunner.RunAsync(app, output, error);

        code.ShouldBe(HostExitCodes.InvalidConfiguration);
        output.ToString().ShouldBeEmpty();
        var report = error.ToString();
        report.ShouldStartWith("Game server startup validation failed:");
        report.ShouldContain("counter.json");
        report.ShouldContain("resources.json");
        report.ShouldContain("[deployment] GameServer:Staging:AllowCheatModule is true in deployment environment 'Production'");
        probe.StoreResolved.ShouldBeFalse();
    }

    /// <summary>
    /// Review r2 m1: with the Staging cheat switch on, an analytics value that does not bind is one report line (exit 1),
    /// not an unhandled exception.
    /// </summary>
    [Fact]
    public async Task An_analytics_value_that_does_not_bind_under_the_staging_cheat_switch_is_one_line_and_exit_1()
    {
        var app = SampleTestHost.BuildApp(
            settings: s =>
            {
                s["GameServer:DeploymentEnvironment"] = "Staging";
                s["GameServer:EnvironmentId"] = "beta";
                s["GameServer:Staging:AllowCheatModule"] = "true";
                s["GameServer:Analytics:Enabled"] = "maybe";
            },
            testAuthentication: false);
        var error = new StringWriter();

        var code = await ConfigCheckRunner.RunAsync(app, new StringWriter(), error);

        code.ShouldBe(HostExitCodes.InvalidConfiguration);
        error.ToString().ShouldContain("- [analytics] GameServer:Analytics does not bind: ");
        error.ToString().ShouldContain("Fix: correct the value.");
    }

    [Fact]
    public async Task A_missing_manifest_is_one_line_and_exit_1()
    {
        var empty = Path.Combine(Path.GetTempPath(), "gs-check-config-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(empty);
        try
        {
            var app = SampleTestHost.BuildApp(settings: s => s[SeededConfig.ConfigPathKey] = empty, testAuthentication: false);
            var error = new StringWriter();

            (await ConfigCheckRunner.RunAsync(app, new StringWriter(), error)).ShouldBe(HostExitCodes.InvalidConfiguration);

            var lines = error.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(l => l.StartsWith("- ", StringComparison.Ordinal));
            lines.ShouldHaveSingleItem().ShouldContain("manifest.json' not found");
        }
        finally
        {
            Directory.Delete(empty, recursive: true);
        }
    }

    [Fact]
    public async Task An_invalid_deployment_environment_is_reported()
    {
        var app = SampleTestHost.BuildApp(settings: s => s["GameServer:DeploymentEnvironment"] = "Qa", testAuthentication: false);
        var error = new StringWriter();

        (await ConfigCheckRunner.RunAsync(app, new StringWriter(), error)).ShouldBe(HostExitCodes.InvalidConfiguration);

        error.ToString().ShouldContain("[deployment] GameServer:DeploymentEnvironment 'Qa' is not a deployment environment");
    }

    [Fact]
    public async Task The_public_run_entry_point_dispatches_the_mode()
    {
        // RunGameServerAsync writes to the console; this host's config is clean, so only the summary line is written there.
        var app = SampleTestHost.BuildApp(testAuthentication: false);

        (await app.RunGameServerAsync(HostMode.CheckConfig)).ShouldBe(HostExitCodes.Ok);
    }

    /// <summary>Records whether the document store was resolved and whether any hosted service was started.</summary>
    private sealed class Probe
    {
        public bool StoreResolved { get; private set; }

        public bool HostedServiceStarted { get; private set; }

        public void Register(IServiceCollection services)
        {
            // Every store interface of the in-memory registration resolves this one instance (AddInMemoryDocumentStore).
            var store = services.Last(d => d.ServiceType == typeof(InMemoryDocumentStore));
            var instance = (InMemoryDocumentStore)store.ImplementationInstance!;
            services.Remove(store);
            services.AddSingleton(_ =>
            {
                StoreResolved = true;
                return instance;
            });
            services.AddSingleton<IHostedService>(new StartFlag(this));
        }

        private sealed class StartFlag(Probe probe) : IHostedService
        {
            public Task StartAsync(CancellationToken cancellationToken)
            {
                probe.HostedServiceStarted = true;
                return Task.CompletedTask;
            }

            public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
