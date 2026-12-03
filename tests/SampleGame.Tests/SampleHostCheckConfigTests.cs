using System.Diagnostics;
using GameServer.Platform.Web.Hosting;
using GameServer.Tests.Shared;
using Shouldly;

namespace SampleGame.Tests;

/// <summary>
/// Slice 021 US2 (FG-037, FR-012, SC-002) on the sample host binary: <c>--check-config</c> in the Beta and Live flavors (store
/// Couchbase) with no Couchbase setting, no secret and no reachable store exits 0 with the summary line, never listening; a faulty
/// config root given as the path exits 1 with the startup report. The process time is printed for the release note, not asserted
/// (machine load); the check itself is timed in-process by <c>ConfigCheckModeTests</c>.
/// </summary>
public sealed class SampleHostCheckConfigTests(ITestOutputHelper log)
{
    private static readonly TimeSpan ExitTimeout = TimeSpan.FromMinutes(1);

    [Theory]
    [InlineData("Beta")]
    [InlineData("Live")]
    public async Task A_couchbase_flavor_without_couchbase_settings_or_secrets_checks_its_config_and_exits_0(string flavor)
    {
        var (code, output, error, elapsed) = await RunAsync(flavor, "--check-config");

        log.WriteLine($"{flavor}: exit {code} in {elapsed.TotalMilliseconds:F0} ms");
        code.ShouldBe(HostExitCodes.Ok, output + error);
        output.ShouldContain("Config check: OK (");
        output.ShouldNotContain("Now listening on");
        error.ShouldBeEmpty();
    }

    /// <summary>Review M1: the Staging cheat switch with analytics off is reported by the config check too (exit 1, one line).</summary>
    [Fact]
    public async Task The_staging_cheat_switch_without_active_analytics_exits_1()
    {
        var environment = new Dictionary<string, string>
        {
            ["GameServer__Staging__AllowCheatModule"] = "true",
            ["GameServer__Analytics__Enabled"] = "false",
        };

        var (code, output, error, _) = await RunAsync("Beta", environment, "--check-config");

        code.ShouldBe(HostExitCodes.InvalidConfiguration, output + error);
        error.ShouldContain(" - [deployment] GameServer:Staging:AllowCheatModule is true in deployment environment 'Staging' (environment id 'beta') but analytics is not active");
        output.ShouldNotContain("Config check: OK");
    }

    [Fact]
    public async Task The_staging_cheat_switch_with_active_analytics_passes_the_check()
    {
        var (code, output, error, _) = await RunAsync("Beta", new Dictionary<string, string> { ["GameServer__Staging__AllowCheatModule"] = "true" }, "--check-config");

        code.ShouldBe(HostExitCodes.Ok, output + error);
        output.ShouldContain("Config check: OK (");
    }

    [Fact]
    public async Task A_faulty_config_root_given_as_the_path_exits_1_with_the_report()
    {
        using var seeded = new SeededConfig().With("shop.json", "{ not json");

        var (code, output, error, _) = await RunAsync("Beta", "--check-config", seeded.Path);

        code.ShouldBe(HostExitCodes.InvalidConfiguration, output + error);
        error.ShouldContain("Game server startup validation failed:");
        error.ShouldContain("shop.json");
        output.ShouldNotContain("Config check: OK");
        output.ShouldNotContain("Now listening on");
    }

    private static Task<(int Code, string Output, string Error, TimeSpan Elapsed)> RunAsync(string flavor, params string[] args) =>
        RunAsync(flavor, new Dictionary<string, string>(), args);

    private static async Task<(int Code, string Output, string Error, TimeSpan Elapsed)> RunAsync(
        string flavor,
        IReadOnlyDictionary<string, string> environment,
        params string[] args)
    {
        var start = new ProcessStartInfo(FileStoreProcessKillTests.DotnetHost())
        {
            WorkingDirectory = AppContext.BaseDirectory,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "SampleHost.dll"));
        foreach (var arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        start.Environment["ASPNETCORE_ENVIRONMENT"] = flavor;
        start.Environment.Remove("DOTNET_ENVIRONMENT");
        start.Environment["Observability__Logging__Console__Enabled"] = "false";
        foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("Couchbase__", StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            start.Environment.Remove(key);
        }

        foreach (var (key, value) in environment)
        {
            start.Environment[key] = value;
        }

        var watch = Stopwatch.StartNew();
        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var limit = new CancellationTokenSource(ExitTimeout);
        try
        {
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }

        return (process.ExitCode, await output, await error, watch.Elapsed);
    }
}
