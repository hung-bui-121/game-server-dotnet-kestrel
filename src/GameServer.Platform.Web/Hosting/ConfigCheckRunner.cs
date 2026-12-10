using GameServer.Platform.Analytics;
using GameServer.Platform.Registry;
using GameServer.Platform.Web.Config;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace GameServer.Platform.Web.Hosting;

/// <summary>
/// Check-config mode of the host binary (slice 021 FR-010..FR-013, FG-037): the deployment identity and the config phase of
/// <c>UseGameServer</c> alone (<see cref="ConfigStartup"/>: manifest and files, registry rules, required files, declared rules,
/// catalogs, bundle size when the player API is mapped), plus the analytics requirement of the Staging cheat switch
/// (<see cref="DevAuditAnalyticsRequirement"/>, only when the switch is on). Resolves no store, validates no secret source and no module options,
/// runs no <see cref="IStartupCheck"/> (they may need the store or secrets), maps no endpoint, starts no hosted service and binds
/// no port. Exit 0 with one summary line on stdout, or 1 with the startup report on stderr; warnings (environment variables with
/// the old double-underscore names, the config phase) go to stderr either way.
/// </summary>
internal static class ConfigCheckRunner
{
    public static async Task<int> RunAsync(WebApplication app, TextWriter output, TextWriter error)
    {
        try
        {
            var services = app.Services;
            var options = services.GetRequiredService<GameServerOptions>();
            var errors = new List<string>();

            // The overlay folder is config/env/{DeploymentEnvironment}: an invalid deployment environment would check the wrong files.
            var identity = new StartupCheckResult();
            new DeploymentIdentityCheck(services.GetRequiredService<DeploymentEnvironmentResolution>(), options).Check(identity);
            errors.AddRange(identity.Errors);

            // The Staging cheat switch needs active analytics (its dev_command audit, review r1 M1). Read only when it matters (r2 m1).
            if (options.IsStaging && options.Staging.AllowCheatModule)
            {
                CheckDevAudit(services, options, errors);
            }

            var warnings = ConfigStartup.Run(services, options, services.GetRequiredService<ModuleRegistry>(), errors);
            foreach (var warning in services.GetRequiredService<OldEnvironmentVariableWarnings>().Lines.Concat(warnings))
            {
                await error.WriteLineAsync("warning: " + warning);
            }

            if (errors.Count > 0)
            {
                await error.WriteLineAsync(new GameServerStartupException(errors).Message);
                return HostExitCodes.InvalidConfiguration;
            }

            var summary = services.GetRequiredService<ConfigPhaseSummary>().Current;
            await output.WriteLineAsync(
                $"Config check: OK ({summary.Config.Label}, {summary.Config.FileNames.Count} files, {summary.RuleCount} rules, " +
                $"{summary.CatalogCount} catalogs)");
            return HostExitCodes.Ok;
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    /// <summary>
    /// <see cref="DevAuditAnalyticsRequirement"/> without options validation (this mode validates none, and resolving
    /// <c>IOptions</c> would run every analytics validator): the host's configure and post-configure steps are applied as the
    /// options factory does, so <c>Configure&lt;AnalyticsOptions&gt;</c> in code counts. A value that does not bind is one line.
    /// </summary>
    private static void CheckDevAudit(IServiceProvider services, GameServerOptions options, List<string> errors)
    {
        var analytics = new AnalyticsOptions();
        try
        {
            foreach (var configure in services.GetServices<IConfigureOptions<AnalyticsOptions>>())
            {
                if (configure is IConfigureNamedOptions<AnalyticsOptions> named)
                {
                    named.Configure(Options.DefaultName, analytics);
                }
                else
                {
                    configure.Configure(analytics);
                }
            }

            foreach (var postConfigure in services.GetServices<IPostConfigureOptions<AnalyticsOptions>>())
            {
                postConfigure.PostConfigure(Options.DefaultName, analytics);
            }
        }
        catch (InvalidOperationException ex)
        {
            errors.Add($"[analytics] {AnalyticsOptions.SectionName} does not bind: {ex.Message} Fix: correct the value.");
            return;
        }

        if (DevAuditAnalyticsRequirement.Problem(options, services.GetRequiredService<AnalyticsActivation>().IsActive(analytics)) is { } devAudit)
        {
            errors.Add(devAudit);
        }
    }
}
