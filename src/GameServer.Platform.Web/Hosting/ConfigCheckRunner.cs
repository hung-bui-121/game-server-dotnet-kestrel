using GameServer.Platform.Analytics;
using GameServer.Platform.Registry;
using GameServer.Platform.Web.Config;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace GameServer.Platform.Web.Hosting;

/// <summary>
/// Check-config mode of the host binary (slice 021 FR-010..FR-013, FG-037): the deployment identity and the config phase of
/// <c>UseGameServer</c> alone (<see cref="ConfigStartup"/>: manifest and files, registry rules, required files, declared rules,
/// catalogs, bundle size when the player API is mapped), plus the analytics requirement of the Staging cheat switch
/// (<see cref="DevAuditAnalyticsRequirement"/>). Resolves no store, validates no secret source and no module options,
/// runs no <see cref="IStartupCheck"/> (they may need the store or secrets), maps no endpoint, starts no hosted service and binds
/// no port. Exit 0 with one summary line on stdout, or 1 with the startup report on stderr.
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

            // The Staging cheat switch needs active analytics (its dev_command audit, review M1). This mode validates no options,
            // so the requirement reads the bound section and the registered sinks directly.
            var analytics = services.GetRequiredService<IConfiguration>().GetSection(AnalyticsOptions.SectionName).Get<AnalyticsOptions>() ?? new AnalyticsOptions();
            if (DevAuditAnalyticsRequirement.Problem(options, services.GetRequiredService<AnalyticsActivation>().IsActive(analytics)) is { } devAudit)
            {
                errors.Add(devAudit);
            }

            var warnings = ConfigStartup.Run(services, options, services.GetRequiredService<ModuleRegistry>(), errors);
            foreach (var warning in warnings)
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
}
