using GameServer.Platform;
using GameServer.Platform.Web.Hosting;
using Microsoft.Extensions.Configuration;

namespace GameServer.Modules.Iap;

/// <summary>
/// OPS-08 for the Google service account JSON (slice 023 FR-036): outside Development/Test, the JSON key and every host alias must not
/// come from a JSON settings file. The module checks them itself, so a game that replaced <see cref="GameServerOptions.SecretKeys"/>
/// keeps the check; keys already in that list are left to the deployment check (one line per file, not two). Same wording.
/// </summary>
internal sealed class IapSecretSourcesCheck(IConfiguration configuration, GameServerOptions options, IReadOnlyList<string> jsonKeys) : IStartupCheck
{
    public void Check(StartupCheckResult result)
    {
        ArgumentNullException.ThrowIfNull(result);

        // A configuration that is not a root is reported by the deployment check already.
        if (options.AllowsDevelopmentTools || configuration is not IConfigurationRoot root)
        {
            return;
        }

        var keys = jsonKeys.Where(key => !options.SecretKeys.Contains(key, StringComparer.OrdinalIgnoreCase));
        DeploymentChecks.AddSecretFileErrors(root, keys, result.Errors);
    }
}
